import Foundation

public struct CopyProgress: Sendable {
    public enum Phase: String, Sendable { case preparing, copying, verifying, done }
    public var phase: Phase
    public var bytesDone: Int64
    public var bytesTotal: Int64
    public var filesDone: Int
    public var filesTotal: Int
    public var currentFile: String
    /// Bytes read or written per second over the last few seconds (0 until measured).
    public var bytesPerSecond: Double = 0
    /// Time left at the current speed; nil until the speed is known.
    public var secondsLeft: Double? {
        guard bytesPerSecond > 0, phase != .done else { return nil }
        return Double(max(0, bytesTotal - bytesDone)) / bytesPerSecond
    }
    public var fraction: Double { bytesTotal > 0 ? min(1, Double(bytesDone) / Double(bytesTotal)) : 0 }
}

/// Speed over a sliding window. Feed it the bytes that really went through the disks
/// (not files skipped as already copied), with the time they were counted.
public struct SpeedMeter: Sendable {
    public var window: Double
    private var samples: [(t: Double, bytes: Int64)] = []
    private var total: Int64 = 0
    public init(window: Double = 5) { self.window = window }

    public mutating func add(_ bytes: Int64, at t: Double) {
        total += bytes
        samples.append((t, total))
        while samples.count > 2, let first = samples.first, t - first.t > window { samples.removeFirst() }
    }

    /// Bytes per second; 0 until at least half a second has been measured.
    public var bytesPerSecond: Double {
        guard let a = samples.first, let b = samples.last, b.t - a.t >= 0.5 else { return 0 }
        return Double(b.bytes - a.bytes) / (b.t - a.t)
    }
}

public struct CopiedFile: Sendable, Hashable {
    /// Path relative to the destination root, folder included.
    public var relativePath: String
    /// The folder inside the destination root the file went to ("" for the root itself).
    public var folder: String = ""
    public var size: Int64
    public var hash: String
    public var skippedExisting: Bool
}

public struct CopyFailure: Sendable, Hashable, Error {
    public var relativePath: String
    public var destination: String
    public var reason: String
}

public struct CopyReport: Sendable {
    public var files: [CopiedFile]
    public var failures: [CopyFailure]
    public var destinations: [URL]
    public var bytes: Int64
    public var seconds: Double
    public var manifestName: String
    /// Folders (relative to each destination root) that received files; each holds its own manifest.
    public var folders: [String]
    public var ok: Bool { failures.isEmpty }
}

/// Copies a folder to several destinations with one read of the source.
/// Each file is hashed (XXH64) while it is read, then every copy is read back from disk and compared.
public struct CopyEngine: Sendable {
    public var chunkSize = 8 << 20
    public var verify = true
    public var skipHidden = true

    public init() {}

    public static func plannedBytes(source: URL, skipHidden: Bool = true) -> (files: Int, bytes: Int64) {
        let list = sourceFiles(source, skipHidden: skipHidden)
        return (list.count, list.reduce(0) { $0 + $1.size })
    }

    /// One file to copy: `rel` is its path inside the source, `folder` the folder it goes to in each destination.
    /// The top folders a copy creates under `base` (a path relative to the drive root), e.g. "Movies/2026-12-14".
    public static func topFolders(of items: [CopyItem], under base: String) -> [String] {
        let b = base.split(separator: "/").joined(separator: "/")
        let tops = Set(items.compactMap { $0.dest.split(separator: "/").dropLast().first.map(String.init) })
        let out = tops.map { b.isEmpty ? $0 : b + "/" + $0 }
        // A file straight in the base folder: index the base folder itself.
        if items.contains(where: { !$0.dest.contains("/") }) && !b.isEmpty { return [b] }
        return out.sorted()
    }

    public struct CopyItem: Sendable, Hashable {
        public var url: URL
        public var rel: String
        public var size: Int64
        public var modified: Date?
        public var created: Date?
        public var folder: String = ""
        public var dest: String { folder.isEmpty ? rel : folder + "/" + rel }

        public init(url: URL, rel: String, size: Int64, modified: Date? = nil, created: Date? = nil, folder: String = "") {
            self.url = url; self.rel = rel; self.size = size; self.modified = modified; self.created = created; self.folder = folder
        }
    }

    public static func sourceFiles(_ root: URL, skipHidden: Bool = true) -> [CopyItem] {
        let keys: [URLResourceKey] = [.isRegularFileKey, .fileSizeKey, .contentModificationDateKey, .creationDateKey]
        let rootPath = root.standardizedFileURL.path
        var opts: FileManager.DirectoryEnumerationOptions = [.skipsPackageDescendants]
        if skipHidden { opts.insert(.skipsHiddenFiles) }
        guard let e = FileManager.default.enumerator(at: root, includingPropertiesForKeys: keys, options: opts) else { return [] }
        var out: [CopyItem] = []
        for case let u as URL in e {
            guard let v = try? u.resourceValues(forKeys: Set(keys)), v.isRegularFile == true else { continue }
            var rel = String(u.standardizedFileURL.path.dropFirst(rootPath.count))
            if rel.hasPrefix("/") { rel.removeFirst() }
            out.append(CopyItem(url: u, rel: rel, size: Int64(v.fileSize ?? 0), modified: v.contentModificationDate, created: v.creationDate))
        }
        return out.sorted { $0.rel < $1.rel }
    }

    /// Reads a file with the cache bypassed and returns its XXH64.
    public static func hashFile(_ url: URL, chunk: Int = 8 << 20, onBytes: ((Int) -> Void)? = nil) throws -> String {
        let fd = open(url.path, O_RDONLY)
        guard fd >= 0 else { throw posixError("open", url) }
        defer { close(fd) }
        _ = fcntl(fd, F_NOCACHE, 1)
        var h = XXHash64()
        let buf = UnsafeMutableRawBufferPointer.allocate(byteCount: chunk, alignment: 16384)
        defer { buf.deallocate() }
        while true {
            let n = read(fd, buf.baseAddress, chunk)
            if n < 0 { throw posixError("read", url) }
            if n == 0 { break }
            h.update(UnsafeRawBufferPointer(rebasing: buf[0..<n]))
            onBytes?(n)
        }
        return h.hexDigest
    }

    static func posixError(_ op: String, _ url: URL) -> CopyFailure {
        CopyFailure(relativePath: url.lastPathComponent, destination: url.deletingLastPathComponent().path,
                    reason: "\(op): \(String(cString: strerror(errno)))")
    }

    /// Copies a whole folder. `destinations` are the final folders, one per drive.
    public func run(source: URL, destinations: [URL],
                    progress: (@Sendable (CopyProgress) -> Void)? = nil) async throws -> CopyReport {
        try await run(items: Self.sourceFiles(source, skipHidden: skipHidden), roots: destinations, progress: progress)
    }

    /// Copies the given items to every root; each item lands at `root/item.folder/item.rel`.
    public func run(items files: [CopyItem], roots destinations: [URL],
                    progress: (@Sendable (CopyProgress) -> Void)? = nil) async throws -> CopyReport {
        let start = Date()
        let fm = FileManager.default
        let total = files.reduce(Int64(0)) { $0 + $1.size }
        let passes = verify ? Int64(1 + destinations.count) : 1   // one read + one read-back per destination
        var p = CopyProgress(phase: .copying, bytesDone: 0, bytesTotal: total * passes, filesDone: 0, filesTotal: files.count, currentFile: "")
        var lastReport = Date.distantPast
        var meter = SpeedMeter()
        meter.add(0, at: 0)
        func moved(_ n: Int) { p.bytesDone += Int64(n); meter.add(Int64(n), at: Date().timeIntervalSince(start)) }
        func report(force: Bool = false) {
            if force || Date().timeIntervalSince(lastReport) > 0.2 {
                p.bytesPerSecond = meter.bytesPerSecond
                progress?(p); lastReport = Date()
            }
        }

        for d in destinations { try fm.createDirectory(at: d, withIntermediateDirectories: true) }

        var copied: [CopiedFile] = []
        var failures: [CopyFailure] = []
        var failedDest: [String: Set<String>] = [:]   // rel -> destination paths that failed

        let buf = UnsafeMutableRawBufferPointer.allocate(byteCount: chunkSize, alignment: 16384)
        defer { buf.deallocate() }

        for f in files {
            try Task.checkCancellation()
            p.currentFile = f.dest; report()
            let targets = destinations.map { $0.appendingPathComponent(f.dest) }

            // Skip when every destination already holds an identical file.
            if targets.allSatisfy({ (try? $0.resourceValues(forKeys: [.fileSizeKey]).fileSize).map { Int64($0) == f.size } ?? false }) {
                let src = try Self.hashFile(f.url, chunk: chunkSize)
                let same = targets.allSatisfy { (try? Self.hashFile($0, chunk: chunkSize)) == src }
                if same {
                    copied.append(CopiedFile(relativePath: f.dest, folder: f.folder, size: f.size, hash: src, skippedExisting: true))
                    p.bytesDone += f.size * passes; p.filesDone += 1; report()
                    continue
                }
            }

            let inFD = open(f.url.path, O_RDONLY)
            guard inFD >= 0 else { failures.append(Self.posixError("open", f.url)); continue }
            _ = fcntl(inFD, F_NOCACHE, 1)

            var outs: [(fd: Int32, tmp: URL, final: URL)] = []
            for t in targets {
                try? fm.createDirectory(at: t.deletingLastPathComponent(), withIntermediateDirectories: true)
                let tmp = t.deletingLastPathComponent().appendingPathComponent("." + t.lastPathComponent + ".shelfpart")
                let fd = open(tmp.path, O_WRONLY | O_CREAT | O_TRUNC, 0o644)
                if fd < 0 {
                    let e = Self.posixError("create", tmp)
                    failures.append(CopyFailure(relativePath: f.dest, destination: t.path, reason: e.reason))
                    failedDest[f.dest, default: []].insert(t.path)
                    continue
                }
                _ = fcntl(fd, F_NOCACHE, 1)
                outs.append((fd, tmp, t))
            }

            var h = XXHash64()
            var readError: String?
            while true {
                let n = read(inFD, buf.baseAddress, chunkSize)
                if n < 0 { readError = String(cString: strerror(errno)); break }
                if n == 0 { break }
                let chunk = UnsafeRawBufferPointer(rebasing: buf[0..<n])
                h.update(chunk)
                // Write the same chunk to every destination in parallel.
                let results = UnsafeMutableBufferPointer<Int32>.allocate(capacity: outs.count)
                results.initialize(repeating: 0)
                let fds = outs.map(\.fd)
                // Raw addresses: the buffers outlive concurrentPerform, which returns only when every write is done.
                let src = UInt(bitPattern: chunk.baseAddress), res = UInt(bitPattern: results.baseAddress)
                DispatchQueue.concurrentPerform(iterations: fds.count) { i in
                    let from = UnsafeRawPointer(bitPattern: src)!
                    let status = UnsafeMutablePointer<Int32>(bitPattern: res)!
                    var off = 0
                    while off < n {
                        let w = write(fds[i], from + off, n - off)
                        if w <= 0 { status[i] = errno == 0 ? EIO : errno; return }
                        off += w
                    }
                }
                for (i, o) in outs.enumerated() where results[i] != 0 && !(failedDest[f.dest]?.contains(o.final.path) ?? false) {
                    failures.append(CopyFailure(relativePath: f.dest, destination: o.final.path, reason: "write: \(String(cString: strerror(results[i])))"))
                    failedDest[f.dest, default: []].insert(o.final.path)
                }
                results.deallocate()
                moved(n); report()
                if Task.isCancelled { break }
            }
            close(inFD)
            let hash = h.hexDigest

            for o in outs {
                let bad = failedDest[f.dest]?.contains(o.final.path) ?? false
                if fsync(o.fd) != 0 && !bad {
                    failures.append(CopyFailure(relativePath: f.dest, destination: o.final.path, reason: "fsync: \(String(cString: strerror(errno)))"))
                    failedDest[f.dest, default: []].insert(o.final.path)
                }
                close(o.fd)
                if readError != nil || Task.isCancelled || (failedDest[f.dest]?.contains(o.final.path) ?? false) {
                    try? fm.removeItem(at: o.tmp)
                    continue
                }
                try? fm.removeItem(at: o.final)
                do {
                    try fm.moveItem(at: o.tmp, to: o.final)
                    var attrs: [FileAttributeKey: Any] = [:]
                    if let m = f.modified { attrs[.modificationDate] = m }
                    if let c = f.created { attrs[.creationDate] = c }
                    if !attrs.isEmpty { try? fm.setAttributes(attrs, ofItemAtPath: o.final.path) }
                } catch {
                    failures.append(CopyFailure(relativePath: f.dest, destination: o.final.path, reason: "rename: \(error.localizedDescription)"))
                    failedDest[f.dest, default: []].insert(o.final.path)
                }
            }
            try Task.checkCancellation()
            if let readError {
                failures.append(CopyFailure(relativePath: f.dest, destination: f.url.path, reason: "read: \(readError)"))
                continue
            }
            copied.append(CopiedFile(relativePath: f.dest, folder: f.folder, size: f.size, hash: hash, skippedExisting: false))
            p.filesDone += 1
        }

        if verify {
            p.phase = .verifying; report(force: true)
            for c in copied where !c.skippedExisting {
                for d in destinations {
                    try Task.checkCancellation()
                    let t = d.appendingPathComponent(c.relativePath)
                    if failedDest[c.relativePath]?.contains(t.path) ?? false { continue }
                    p.currentFile = c.relativePath; report()
                    do {
                        let got = try Self.hashFile(t, chunk: chunkSize) { n in moved(n); report() }
                        if got != c.hash {
                            failures.append(CopyFailure(relativePath: c.relativePath, destination: t.path, reason: "checksum mismatch: \(got) ≠ \(c.hash)"))
                        }
                    } catch let e as CopyFailure {
                        failures.append(CopyFailure(relativePath: c.relativePath, destination: t.path, reason: e.reason))
                    }
                    report()
                }
            }
        }

        // xxhsum-compatible manifest in every destination: `xxhsum -c` checks it.
        let stamp = Self.stampFormatter.string(from: start)
        let manifestName = ".shelf/\(stamp).xxh64"
        let byFolder = Dictionary(grouping: copied, by: \.folder)
        for (folder, list) in byFolder {
            let cut = folder.isEmpty ? 0 : folder.count + 1
            let body = list.map { "\($0.hash)  \(String($0.relativePath.dropFirst(cut)))" }.joined(separator: "\n") + "\n"
            for d in destinations {
                let m = (folder.isEmpty ? d : d.appendingPathComponent(folder)).appendingPathComponent(manifestName)
                try? fm.createDirectory(at: m.deletingLastPathComponent(), withIntermediateDirectories: true)
                try? body.write(to: m, atomically: true, encoding: .utf8)
            }
        }

        p.phase = .done; p.bytesDone = p.bytesTotal; report(force: true)
        return CopyReport(files: copied, failures: failures, destinations: destinations, bytes: total,
                          seconds: Date().timeIntervalSince(start), manifestName: manifestName,
                          folders: byFolder.keys.sorted())
    }

    static let stampFormatter: DateFormatter = {
        let f = DateFormatter(); f.locale = Locale(identifier: "en_US_POSIX"); f.dateFormat = "yyyy-MM-dd_HHmmss"; return f
    }()
}

/// Folder name template: {date} {time} {source} {year} {month} {day}.
public enum FolderTemplate {
    public static func render(_ template: String, source: String, date: Date = Date()) -> String {
        let f = DateFormatter(); f.locale = Locale(identifier: "en_US_POSIX")
        func fmt(_ s: String) -> String { f.dateFormat = s; return f.string(from: date) }
        var out = template
        let map = ["{date}": fmt("yyyy-MM-dd"), "{time}": fmt("HHmm"), "{year}": fmt("yyyy"), "{month}": fmt("MM"),
                   "{day}": fmt("dd"), "{source}": source]
        for (k, v) in map { out = out.replacingOccurrences(of: k, with: v) }
        let bad = CharacterSet(charactersIn: ":\\").union(.controlCharacters)
        return out.components(separatedBy: bad).joined(separator: "-").trimmingCharacters(in: .whitespaces)
    }
}
