import Foundation
import DiskArbitration
import IOKit

/// A mounted external volume as seen right now.
public struct VolumeInfo: Sendable, Hashable, Identifiable {
    public var id: String            // volume UUID
    public var name: String
    public var url: URL
    public var bsdName: String?
    public var serial: String?
    public var model: String?
    public var medium: DriveMedium
    public var bus: String?
    public var enclosureID: String?  // drives behind the same USB bridge share this
    public var enclosureName: String?
    public var filesystem: String?
    public var capacity: Int64
    public var free: Int64
    /// Camera card: removable media with a DCIM or PRIVATE folder at its root. Cards are sources, not shelf drives.
    public var isCard: Bool = false

    public init(id: String, name: String, url: URL, bsdName: String? = nil, serial: String? = nil, model: String? = nil,
                medium: DriveMedium = .unknown, bus: String? = nil, enclosureID: String? = nil, enclosureName: String? = nil,
                filesystem: String? = nil, capacity: Int64 = 0, free: Int64 = 0) {
        self.id = id; self.name = name; self.url = url; self.bsdName = bsdName; self.serial = serial; self.model = model
        self.medium = medium; self.bus = bus; self.enclosureID = enclosureID; self.enclosureName = enclosureName
        self.filesystem = filesystem; self.capacity = capacity; self.free = free
    }
}

extension VolumeInfo {
    /// The Mac's own disk, shown as "This Mac". Only folders DriveShelf copied to (or the user added) are indexed.
    public var isThisMac: Bool { Volumes.isThisMac(id) }
}

public enum Volumes {
    public static let thisMacPrefix = "mac-"
    public static func isThisMac(_ driveID: String) -> Bool { driveID.hasPrefix(thisMacPrefix) }

    /// The internal disk as a shelf drive. Its root is the home folder, so paths read "Movies/2026-12-14".
    public static func thisMac(home: URL = FileManager.default.homeDirectoryForCurrentUser) -> VolumeInfo? {
        let keys: Set<URLResourceKey> = [.volumeUUIDStringKey, .volumeTotalCapacityKey,
                                         .volumeAvailableCapacityForImportantUsageKey, .volumeAvailableCapacityKey,
                                         .volumeLocalizedFormatDescriptionKey]
        guard let v = try? home.resourceValues(forKeys: keys), let uuid = v.volumeUUIDString else { return nil }
        let free = v.volumeAvailableCapacityForImportantUsage ?? Int64(v.volumeAvailableCapacity ?? 0)
        return VolumeInfo(id: thisMacPrefix + uuid, name: "This Mac", url: home,
                          model: Host.current().localizedName, medium: .ssd, bus: "Internal",
                          filesystem: v.volumeLocalizedFormatDescription,
                          capacity: Int64(v.volumeTotalCapacity ?? 0), free: free)
    }

    private static let keys: [URLResourceKey] = [
        .volumeUUIDStringKey, .volumeNameKey, .volumeTotalCapacityKey, .volumeAvailableCapacityKey,
        .volumeIsInternalKey, .volumeIsLocalKey, .volumeIsRootFileSystemKey, .volumeIsBrowsableKey,
        .volumeLocalizedFormatDescriptionKey, .volumeIsRemovableKey, .volumeIsEjectableKey,
    ]

    /// External, local, browsable volumes that are mounted now. Disk images are skipped.
    public static func mounted() -> [VolumeInfo] {
        let urls = FileManager.default.mountedVolumeURLs(includingResourceValuesForKeys: keys, options: [.skipHiddenVolumes]) ?? []
        let session = DASessionCreate(kCFAllocatorDefault)
        return urls.compactMap { info(for: $0, session: session) }
    }

    public static func info(for url: URL, session: DASession? = DASessionCreate(kCFAllocatorDefault)) -> VolumeInfo? {
        guard let v = try? url.resourceValues(forKeys: Set(keys)),
              v.volumeIsRootFileSystem != true, v.volumeIsLocal == true, v.volumeIsBrowsable != false,
              // Built-in card readers report "internal"; removable or ejectable media still count.
              v.volumeIsInternal != true || v.volumeIsRemovable == true || v.volumeIsEjectable == true,
              let uuid = v.volumeUUIDString else { return nil }

        var vol = VolumeInfo(id: uuid, name: v.volumeName ?? url.lastPathComponent, url: url,
                             filesystem: v.volumeLocalizedFormatDescription,
                             capacity: Int64(v.volumeTotalCapacity ?? 0), free: Int64(v.volumeAvailableCapacity ?? 0))

        let rootNames = (try? FileManager.default.contentsOfDirectory(atPath: url.path)) ?? []
        vol.isCard = looksLikeCard(rootNames: rootNames, protocol: nil, removable: v.volumeIsRemovable == true, capacity: vol.capacity)

        guard let session, let disk = DADiskCreateFromVolumePath(kCFAllocatorDefault, session, url as CFURL),
              let desc = DADiskCopyDescription(disk) as? [CFString: Any] else { return vol }

        let removable = (desc[kDADiskDescriptionMediaRemovableKey] as? Bool) == true
            || (desc[kDADiskDescriptionMediaEjectableKey] as? Bool) == true
        if (desc[kDADiskDescriptionDeviceInternalKey] as? Bool) == true && !removable { return nil }
        let model = (desc[kDADiskDescriptionDeviceModelKey] as? String)?.trimmingCharacters(in: .whitespaces)
        let proto = desc[kDADiskDescriptionDeviceProtocolKey] as? String
        let isImage = proto == "Virtual Interface" || model == "Disk Image"
        if isImage && ProcessInfo.processInfo.environment["DRIVESHELF_INCLUDE_DISK_IMAGES"] != "1" { return nil }   // mounted .dmg
        vol.model = model
        vol.bus = proto
        vol.bsdName = desc[kDADiskDescriptionMediaBSDNameKey] as? String
        vol.isCard = looksLikeCard(rootNames: rootNames, protocol: proto,
                                   removable: (desc[kDADiskDescriptionMediaRemovableKey] as? Bool) == true || v.volumeIsRemovable == true,
                                   capacity: vol.capacity)

        // URL resource values can describe a different volume than the one at this path (seen with two external
        // SSDs that came back as "Macintosh HD" with the Mac's own capacity). Trust the device itself:
        // the path must be the mount point of this BSD device, and name, UUID and sizes come from it.
        guard let bsd = vol.bsdName, let fs = statfsInfo(url.path), fs.device == "/dev/" + bsd,
              fs.mountPoint == url.standardizedFileURL.path else { return nil }
        vol.capacity = fs.capacity
        var fresh = URL(fileURLWithPath: fs.mountPoint, isDirectory: true)
        fresh.removeAllCachedResourceValues()
        if let f = try? fresh.resourceValues(forKeys: [.volumeLocalizedFormatDescriptionKey]).volumeLocalizedFormatDescription {
            vol.filesystem = f
        }
        vol.free = fs.free
        if let n = desc[kDADiskDescriptionVolumeNameKey] as? String, !n.isEmpty { vol.name = n }
        if let u = desc[kDADiskDescriptionVolumeUUIDKey], CFGetTypeID(u as CFTypeRef) == CFUUIDGetTypeID(),
           let str = CFUUIDCreateString(kCFAllocatorDefault, (u as! CFUUID)) as String? { vol.id = str }
        if let kind = desc[kDADiskDescriptionVolumeKindKey] as? String, vol.filesystem == nil { vol.filesystem = kind }

        let media = DADiskCopyIOMedia(disk)
        if media != 0 {
            defer { IOObjectRelease(media) }
            readRegistry(media, into: &vol)
        }
        return vol
    }

    /// Walks up the I/O Registry from the volume's media to find serial, medium type and the USB bridge.
    private static func readRegistry(_ entry: io_object_t, into vol: inout VolumeInfo) {
        let opts = IOOptionBits(kIORegistryIterateRecursively | kIORegistryIterateParents)
        func find(_ key: String) -> Any? {
            IORegistryEntrySearchCFProperty(entry, kIOServicePlane, key as CFString, kCFAllocatorDefault, opts)
        }
        if let ch = find("Device Characteristics") as? [String: Any] {
            if let s = cleanSerial(ch["Serial Number"]) { vol.serial = s }
            switch ch["Medium Type"] as? String {
            case "Solid State": vol.medium = .ssd
            case "Rotational": vol.medium = .hdd
            default: break
            }
            if vol.model == nil, let p = ch["Product Name"] as? String { vol.model = p.trimmingCharacters(in: .whitespaces) }
        }
        if let loc = find("locationID") as? NSNumber {
            vol.enclosureID = "usb:" + String(loc.uint32Value, radix: 16)
            vol.enclosureName = (find("USB Product Name") as? String) ?? (find("kUSBProductString") as? String)
            if vol.serial == nil {
                vol.serial = cleanSerial(find("USB Serial Number")) ?? cleanSerial(find("kUSBSerialNumberString"))
            }
        }
    }

    private static func statfsInfo(_ path: String) -> (device: String, mountPoint: String, capacity: Int64, free: Int64)? {
        var st = statfs()
        guard statfs(path, &st) == 0 else { return nil }
        func str<T>(_ t: T) -> String {
            withUnsafeBytes(of: t) { String(decoding: $0.prefix { $0 != 0 }, as: UTF8.self) }
        }
        let bs = Int64(st.f_bsize)
        return (str(st.f_mntfromname), str(st.f_mntonname), Int64(st.f_blocks) * bs, Int64(st.f_bavail) * bs)
    }

    /// Folders that cameras and recorders create at the root of their media.
    static let cardMarkers: Set<String> = ["DCIM", "PRIVATE", "AVCHD", "MP_ROOT", "XDROOT", "M4ROOT",
                                            "FOLDER01", "STEREO", "MULTI", "4CH", "SOUND"]

    /// A card is a source, not a shelf drive: anything in an SD slot, removable media up to 2 TB
    /// (card readers report removable media; external drives report fixed), or a small volume with camera folders.
    public static func looksLikeCard(rootNames: [String], protocol proto: String?, removable: Bool, capacity: Int64) -> Bool {
        if proto == "Secure Digital" { return true }
        if removable && capacity <= 2_000_000_000_000 { return true }
        let marked = rootNames.contains { cardMarkers.contains($0.uppercased()) }
        return marked && capacity < 600_000_000_000
    }

    /// USB bridges often report placeholder serials such as 000000000000; those identify nothing.
    static func cleanSerial(_ any: Any?) -> String? {
        guard let s = (any as? String)?.trimmingCharacters(in: .whitespacesAndNewlines), !s.isEmpty else { return nil }
        let meaningful = s.unicodeScalars.contains { !"0 -_.F".unicodeScalars.contains($0) }
        return meaningful ? s : nil
    }
}
