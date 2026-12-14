import Foundation

public struct IndexProgress: Sendable {
    public var files: Int64
    public var bytes: Int64
    public var currentPath: String
}

/// Walks a mounted volume and records every file in the catalog.
public struct Indexer: Sendable {
    /// Folders that hold caches or system data, not the user's material.
    public static let skippedFolders: Set<String> = [
        ".Spotlight-V100", ".Trashes", ".fseventsd", ".TemporaryItems", ".DocumentRevisions-V100",
        "System Volume Information", "$RECYCLE.BIN", "CacheClip", "OptimizedMedia", ".shelf",
    ]

    public let catalog: Catalog
    public var batchSize = 500

    public init(catalog: Catalog) { self.catalog = catalog }

    @discardableResult
    public func index(volume: VolumeInfo, progress: (@Sendable (IndexProgress) -> Void)? = nil) throws -> IndexProgress {
        try catalog.driveSeen(volume)
        if volume.isThisMac {
            // Only the folders DriveShelf copied to; folders that are gone are dropped from the list.
            let fm = FileManager.default
            var only: [String] = []
            for f in try catalog.localFolders(driveID: volume.id) {
                var dir: ObjCBool = false
                if fm.fileExists(atPath: volume.url.appendingPathComponent(f).path, isDirectory: &dir), dir.boolValue { only.append(f) }
                else { try catalog.removeLocalFolder(driveID: volume.id, f) }
            }
            return try index(driveID: volume.id, root: volume.url, only: only, progress: progress)
        }
        return try index(driveID: volume.id, root: volume.url, progress: progress)
    }

    /// Indexes the drive at `root`; with `only`, just those folders (relative to `root`), and the rest is dropped.
    @discardableResult
    public func index(driveID: String, root: URL, only: [String]? = nil,
                      progress: (@Sendable (IndexProgress) -> Void)? = nil) throws -> IndexProgress {
        let scan = catalog.nextScanNumber()
        let keys: [URLResourceKey] = [.isRegularFileKey, .isDirectoryKey, .fileSizeKey, .contentModificationDateKey, .nameKey]
        let rootPath = root.standardizedFileURL.path
        let fm = FileManager.default
        let starts = only.map { $0.map { root.appendingPathComponent($0) } } ?? [root]
        var batch: [Catalog.ScannedFile] = []
        var state = IndexProgress(files: 0, bytes: 0, currentPath: "")
        var lastReport = Date.distantPast

        for start in starts {
        guard let walker = fm.enumerator(at: start, includingPropertiesForKeys: keys,
                                         options: [.skipsHiddenFiles, .skipsPackageDescendants],
                                         errorHandler: { _, _ in true }) else {
            if only != nil { continue }
            throw DatabaseError(description: "Cannot read \(rootPath)")
        }
        for case let url as URL in walker {
            try Task.checkCancellation()
            guard let v = try? url.resourceValues(forKeys: Set(keys)) else { continue }
            if v.isDirectory == true {
                if Self.skippedFolders.contains(v.name ?? "") { walker.skipDescendants() }
                continue
            }
            guard v.isRegularFile == true else { continue }
            let full = url.standardizedFileURL.path
            guard full.hasPrefix(rootPath) else { continue }
            var rel = String(full.dropFirst(rootPath.count))
            if rel.hasPrefix("/") { rel.removeFirst() }
            let size = Int64(v.fileSize ?? 0)
            batch.append(.init(path: rel, size: size, modified: v.contentModificationDate))
            state.files += 1; state.bytes += size; state.currentPath = rel
            if batch.count >= batchSize {
                try catalog.upsertFiles(driveID: driveID, scan: scan, batch)
                batch.removeAll(keepingCapacity: true)
            }
            if let progress, Date().timeIntervalSince(lastReport) > 0.25 {
                progress(state); lastReport = Date()
            }
        }
        }
        if !batch.isEmpty { try catalog.upsertFiles(driveID: driveID, scan: scan, batch) }
        try catalog.finishScan(driveID: driveID, scan: scan)
        progress?(state)
        return state
    }
}
