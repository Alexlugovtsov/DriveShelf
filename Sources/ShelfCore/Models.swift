import Foundation

public enum MediaKind: String, Sendable, CaseIterable {
    case video, photo, audio, other

    static let videoExt: Set<String> = ["mov", "mp4", "m4v", "mxf", "mts", "m2ts", "avi", "mkv", "insv", "braw", "r3d", "crm", "webm", "3gp"]
    static let photoExt: Set<String> = ["jpg", "jpeg", "heic", "heif", "hif", "png", "tif", "tiff", "dng", "arw", "cr2", "cr3", "nef", "raf", "orf", "rw2", "srw", "pef", "gpr", "psd", "webp"]
    static let audioExt: Set<String> = ["wav", "mp3", "aac", "m4a", "flac", "aif", "aiff", "caf", "ogg", "bwf"]

    public static func from(ext: String) -> MediaKind {
        let e = ext.lowercased()
        if videoExt.contains(e) { return .video }
        if photoExt.contains(e) { return .photo }
        if audioExt.contains(e) { return .audio }
        return .other
    }
}

public enum DriveMedium: String, Sendable { case ssd, hdd, unknown }

public enum DriveHealth: String, Sendable { case ok, warning, failing }

/// A drive as stored in the catalog. Identity is the volume UUID.
public struct Drive: Identifiable, Sendable, Hashable {
    public var id: String
    public var name: String
    public var serial: String?
    public var model: String?
    public var medium: DriveMedium
    public var bus: String?
    public var enclosure: String?       // stable id of the USB bridge the drive sits behind
    public var enclosureName: String?
    public var filesystem: String?
    public var capacity: Int64
    public var free: Int64
    public var fileCount: Int64
    public var group: String?
    public var color: String?
    public var notes: String?
    public var firstSeen: Date?
    public var lastSeen: Date?
    public var lastIndexed: Date?
    public var health: DriveHealth

    public var used: Int64 { max(0, capacity - free) }
    public var fill: Double { capacity > 0 ? Double(used) / Double(capacity) : 0 }

    public init(id: String, name: String, serial: String? = nil, model: String? = nil, medium: DriveMedium = .unknown,
                bus: String? = nil, enclosure: String? = nil, enclosureName: String? = nil, filesystem: String? = nil,
                capacity: Int64 = 0, free: Int64 = 0, fileCount: Int64 = 0, group: String? = nil, color: String? = nil,
                notes: String? = nil, firstSeen: Date? = nil, lastSeen: Date? = nil, lastIndexed: Date? = nil,
                health: DriveHealth = .ok) {
        self.id = id; self.name = name; self.serial = serial; self.model = model; self.medium = medium
        self.bus = bus; self.enclosure = enclosure; self.enclosureName = enclosureName; self.filesystem = filesystem
        self.capacity = capacity; self.free = free; self.fileCount = fileCount; self.group = group; self.color = color
        self.notes = notes; self.firstSeen = firstSeen; self.lastSeen = lastSeen; self.lastIndexed = lastIndexed
        self.health = health
    }
}

public struct FileRecord: Identifiable, Sendable, Hashable {
    public var id: Int64
    public var driveID: String
    public var path: String          // relative to the volume root
    public var name: String
    public var kind: MediaKind
    public var size: Int64
    public var modified: Date?
    public var hash: String?
}

public struct KindStat: Sendable, Hashable {
    public var kind: MediaKind
    public var count: Int64
    public var bytes: Int64
}

public struct OverlapStat: Sendable, Hashable {
    public var driveID: String
    public var driveName: String
    public var bytes: Int64
    public var files: Int64
}

enum ISO {
    nonisolated(unsafe) static let fmt: ISO8601DateFormatter = {
        let f = ISO8601DateFormatter(); f.formatOptions = [.withInternetDateTime]; return f
    }()
    static func string(_ d: Date?) -> String? { d.map { fmt.string(from: $0) } }
    static func date(_ s: String?) -> Date? { s.flatMap { fmt.date(from: $0) } }
}
