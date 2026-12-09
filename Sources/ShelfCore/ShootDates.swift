import Foundation
import ImageIO

/// What a file on a card is to the shoot.
public enum CardRole: String, Sendable, Hashable {
    case shot      // a clip, photo or recording
    case sidecar   // belongs to a shot (C0001M01.XML, proxy, thumbnail)
    case index     // card-level file (MEDIAPRO.XML, AVF_INFO)
}

public struct CardFile: Sendable, Hashable {
    public var item: CopyEngine.CopyItem
    public var role: CardRole
    public var kind: MediaKind          // the shot's kind, for a sidecar its owner's kind
    public var owner: String?           // rel of the shot a sidecar belongs to
    public var time: Date?              // shooting time of a shot
}

/// Which shots to copy.
public enum ShotFilter: String, Sendable, CaseIterable, Identifiable {
    case all, video, photo
    public var id: String { rawValue }
    public func accepts(_ k: MediaKind) -> Bool {
        switch self {
        case .all: return true
        case .video: return k == .video || k == .audio   // sound recorded alongside the video
        case .photo: return k == .photo
        }
    }
}

/// All files of one shooting day on a card.
public struct ShootDay: Sendable, Identifiable, Hashable {
    public var id: String { key }
    public var key: String            // yyyy-MM-dd in the Mac's time zone
    public var date: Date             // start of that day
    public var files: [CardFile] = []

    public func shots(_ f: ShotFilter = .all) -> [CardFile] { files.filter { $0.role == .shot && f.accepts($0.kind) } }
    public func count(_ k: MediaKind) -> Int { files.filter { $0.role == .shot && $0.kind == k }.count }
    public var videos: Int { count(.video) }
    public var photos: Int { count(.photo) }
    public var audio: Int { count(.audio) }

    /// Time span of the shots that pass the filter.
    public func span(_ f: ShotFilter = .all) -> (Date, Date)? {
        let t = shots(f).compactMap(\.time)
        guard let a = t.min(), let b = t.max() else { return nil }
        return (a, b)
    }

    /// Files to copy for this day.
    /// - flat: shots and the sidecars next to them go straight into the day's folder; thumbnails, proxies and
    ///   card indexes stay on the card.
    /// - otherwise: the card's own folders are kept, with every sidecar and the card indexes.
    public func selection(_ f: ShotFilter, flat: Bool) -> [CardFile] {
        let shotRels = Set(shots(f).map(\.item.rel))
        guard !shotRels.isEmpty else { return [] }
        return files.filter { c in
            switch c.role {
            case .shot: return shotRels.contains(c.item.rel)
            case .sidecar:
                guard let o = c.owner, shotRels.contains(o) else { return false }
                return !flat || (c.item.rel as NSString).deletingLastPathComponent == (o as NSString).deletingLastPathComponent
            case .index: return !flat
            }
        }
    }

    public func bytes(_ f: ShotFilter, flat: Bool) -> Int64 { selection(f, flat: flat).reduce(0) { $0 + $1.item.size } }
}

/// Groups a card's files by the day they were shot.
///
/// Shooting time is the file's creation date (cameras stamp it when recording starts), falling back
/// to the modification date. Reading EXIF from thousands of files on a card is far slower and rarely differs.
/// Only media outside the camera's service folders count as shots. Sidecars (C0001M01.XML, proxies,
/// thumbnails such as 20261009_C0001T01.JPG) follow their clip anywhere on the card; service files whose
/// clip is gone are left out; card indexes join the nearest shooting day.
public enum ShootDates {
    /// Camera folders that hold thumbnails, proxies and indexes rather than shots.
    public static let serviceFolders: Set<String> = ["thmbnl", "sub", "avf_info", "database", "sony", "misc", "cache",
                                                     "take", "general", "gps", "proxy", "thumbnails", "xdroot", "cliplist"]

    public static func scan(_ root: URL, skipHidden: Bool = true, readEXIF: Bool = false, calendar: Calendar = .current) -> [ShootDay] {
        let items = CopyEngine.sourceFiles(root, skipHidden: skipHidden)
        func inService(_ rel: String) -> Bool {
            (rel as NSString).pathComponents.dropLast().contains { serviceFolders.contains($0.lowercased()) }
        }
        func stem(_ rel: String) -> String {
            var s = (((rel as NSString).lastPathComponent) as NSString).deletingPathExtension.uppercased()
            // Sony thumbnails and some recorders prefix the date: 20261009_C0001T01
            if s.count > 9, s.prefix(8).allSatisfy(\.isNumber), s.dropFirst(8).first == "_" { s = String(s.dropFirst(9)) }
            return s
        }

        // 1. Shots: media files outside service folders.
        var shot: [String: (Date, MediaKind)] = [:]
        var byStem: [String: String] = [:]
        for it in items {
            let kind = MediaKind.from(ext: (it.rel as NSString).pathExtension)
            guard kind != .other, !inService(it.rel) else { continue }
            guard let t = (readEXIF && kind == .photo ? exifDate(it.url) : nil) ?? it.created ?? it.modified else { continue }
            shot[it.rel] = (t, kind)
            let st = stem(it.rel)
            if byStem[st] == nil { byStem[st] = it.rel }
        }
        func owner(of rel: String) -> String? {
            let st = stem(rel)
            var n = st.count
            while n >= 4 {                                   // longest shot stem that prefixes this file's stem
                if let r = byStem[String(st.prefix(n))], r != rel { return r }
                n -= 1
            }
            return nil
        }

        let keyFmt = DateFormatter()
        keyFmt.calendar = calendar; keyFmt.timeZone = calendar.timeZone
        keyFmt.locale = Locale(identifier: "en_US_POSIX"); keyFmt.dateFormat = "yyyy-MM-dd"

        // 2. Place every file on a day.
        var days: [String: ShootDay] = [:]
        var loose: [CopyEngine.CopyItem] = []
        func add(_ f: CardFile, at time: Date) {
            let key = keyFmt.string(from: time)
            days[key, default: ShootDay(key: key, date: calendar.startOfDay(for: time))].files.append(f)
        }
        for it in items {
            if let (t, k) = shot[it.rel] {
                add(CardFile(item: it, role: .shot, kind: k, owner: nil, time: t), at: t)
            } else if let o = owner(of: it.rel), let (t, k) = shot[o] {
                add(CardFile(item: it, role: .sidecar, kind: k, owner: o, time: nil), at: t)
            } else if !inService(it.rel) {
                loose.append(it)                             // a leftover of a deleted clip in a service folder is dropped
            }
        }

        // 3. Card indexes join the shooting day nearest to their own date; a plain folder without media keeps file dates.
        let hasShots = !days.isEmpty
        for it in loose {
            let t = it.modified ?? it.created ?? Date()
            if !hasShots {
                add(CardFile(item: it, role: .shot, kind: .other, owner: nil, time: t), at: t)
            } else {
                let key = days.values.min { abs($0.date.timeIntervalSince(t)) < abs($1.date.timeIntervalSince(t)) }!.key
                days[key]!.files.append(CardFile(item: it, role: .index, kind: .other, owner: nil, time: nil))
            }
        }
        return days.values.sorted { $0.key > $1.key }        // newest first
    }

    static func exifDate(_ url: URL) -> Date? {
        let opts = [kCGImageSourceShouldCache: false] as CFDictionary
        guard let src = CGImageSourceCreateWithURL(url as CFURL, opts),
              let props = CGImageSourceCopyPropertiesAtIndex(src, 0, opts) as? [CFString: Any] else { return nil }
        let exif = props[kCGImagePropertyExifDictionary] as? [CFString: Any]
        let tiff = props[kCGImagePropertyTIFFDictionary] as? [CFString: Any]
        guard let s = (exif?[kCGImagePropertyExifDateTimeOriginal] as? String) ?? (tiff?[kCGImagePropertyTIFFDateTime] as? String)
        else { return nil }
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX"); f.dateFormat = "yyyy:MM:dd HH:mm:ss"
        return f.date(from: s)
    }

    /// Folder name: the date part, then "-project" when a project name is given.
    public static func folderName(dateTemplate: String, project: String, source: String, date: Date) -> String {
        let d = FolderTemplate.render(dateTemplate, source: source, date: date)
        let p = FolderTemplate.render(project, source: source, date: date).trimmingCharacters(in: .whitespaces)
        if p.isEmpty { return d }
        if d.isEmpty { return p }
        return d + "-" + p
    }

    /// Items of the chosen days, placed in their folders.
    /// - perDay: a folder per shooting date; otherwise one folder dated `today`.
    /// - flat: files go straight into that folder (same-name files get -2, -3…); otherwise the card's folders are kept.
    ///   When a day holds both photos and video, photos go into `photo/` and video stays in the folder,
    ///   or goes into `video/` with `videoSubfolder`.
    public static func plan(_ days: [ShootDay], filter: ShotFilter = .all, flat: Bool = true, perDay: Bool = true,
                            videoSubfolder: Bool = false,
                            dateTemplate: String = "{date}", project: String = "", source: String = "",
                            today: Date = Date()) -> [CopyEngine.CopyItem] {
        var used: [String: Set<String>] = [:]   // folder -> names taken (flat mode)
        var out: [CopyEngine.CopyItem] = []
        for d in days.sorted(by: { $0.key < $1.key }) {
            let base = folderName(dateTemplate: dateTemplate, project: project, source: source, date: perDay ? d.date : today)
            let sel = d.selection(filter, flat: flat)
            let hasPhoto = sel.contains { $0.role == .shot && $0.kind == .photo }
            let hasVideo = sel.contains { $0.role == .shot && ($0.kind == .video || $0.kind == .audio) }
            let split = flat && hasPhoto && hasVideo
            for c in sel.sorted(by: { $0.item.rel < $1.item.rel }) {
                var it = c.item
                var folder = base
                if split {
                    if c.kind == .photo { folder += "/photo" }
                    else if videoSubfolder { folder += "/video" }
                }
                it.folder = folder
                if flat {
                    let name = (it.rel as NSString).lastPathComponent
                    var candidate = name
                    var n = 2
                    while used[folder, default: []].contains(candidate.lowercased()) {
                        let ext = (name as NSString).pathExtension
                        let stem = (name as NSString).deletingPathExtension
                        candidate = ext.isEmpty ? "\(stem)-\(n)" : "\(stem)-\(n).\(ext)"
                        n += 1
                    }
                    used[folder, default: []].insert(candidate.lowercased())
                    it.rel = candidate
                }
                out.append(it)
            }
        }
        return out
    }
}
