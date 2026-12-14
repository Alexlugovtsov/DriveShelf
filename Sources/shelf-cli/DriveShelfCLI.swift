import Foundation
import ShelfCore

// dshelf volumes | dshelf index <volume path> | dshelf search <text> | dshelf copy <source> <dest>...
let usage = """
usage:
  dshelf volumes               list connected external volumes
  dshelf index <volume>        add a mounted volume to the catalog
  dshelf search <text>         search the catalog (works with drives unplugged)
  dshelf dates <card>           shooting dates found on a card or folder
  dshelf copy <src> <dest>...    copy a folder to one or more folders and verify (XXH64)
"""

func bytes(_ b: Int64) -> String { ByteCountFormatter.string(fromByteCount: b, countStyle: .file) }

@main
struct DriveShelfCLI {
    static func main() async {
        let args = Array(CommandLine.arguments.dropFirst())
        do {
            switch args.first {
            case "volumes":
                for v in Volumes.mounted() {
                    print([v.name, v.isCard ? "card" : v.medium.rawValue, bytes(v.capacity), "\(bytes(v.free)) free",
                           v.bus ?? "-", v.filesystem ?? "-", v.enclosureID.map { "\($0) \(v.enclosureName ?? "")" } ?? "-",
                           v.serial ?? "-", v.id].joined(separator: " | "))
                }
            case "index" where args.count == 2:
                let url = URL(fileURLWithPath: args[1])
                guard let v = Volumes.info(for: url) else { print("Not an external volume: \(args[1])"); exit(1) }
                let r = try Indexer(catalog: try Catalog()).index(volume: v) { p in
                    FileHandle.standardError.write("\r\(p.files) files, \(bytes(p.bytes))".data(using: .utf8)!)
                }
                print("\n\(v.name): \(r.files) files, \(bytes(r.bytes))")
            case "search" where args.count >= 2:
                let cat = try Catalog()
                let names = Dictionary(uniqueKeysWithValues: try cat.drives().map { ($0.id, $0.name) })
                for f in try cat.search(args.dropFirst().joined(separator: " "), limit: 100) {
                    print("\(names[f.driveID] ?? "?")\t\(bytes(f.size))\t\(f.path)")
                }
            case "dates" where args.count == 2:
                for d in ShootDates.scan(URL(fileURLWithPath: args[1])) {
                    print("\(d.key)\t\(d.files.count) files\t\(bytes(d.bytes(.all, flat: true)))\tvideo \(d.videos)\tphoto \(d.photos)\taudio \(d.audio)")
                }
            case "copy" where args.count >= 3:
                let src = URL(fileURLWithPath: args[1])
                let dests = args.dropFirst(2).map { URL(fileURLWithPath: $0) }
                let r = try await CopyEngine().run(source: src, destinations: dests) { p in
                    var speed = p.bytesPerSecond > 0 ? " \(bytes(Int64(p.bytesPerSecond)))/s" : ""
                    if let left = p.secondsLeft { speed += ", \(Int(left / 60)) min \(Int(left) % 60) s left" }
                    FileHandle.standardError.write("\r\(p.phase.rawValue) \(Int(p.fraction * 100))% \(p.filesDone)/\(p.filesTotal)\(speed)   ".data(using: .utf8)!)
                }
                let avg = r.seconds > 0 ? Int64(Double(r.bytes) / r.seconds) : 0
                print("\n\(r.files.count) files, \(bytes(r.bytes)) in \(Int(r.seconds)) s (\(bytes(avg))/s), manifest \(r.manifestName)")
                for f in r.failures { print("FAILED \(f.relativePath) → \(f.destination): \(f.reason)") }
                exit(r.ok ? 0 : 2)
            default:
                print(usage)
            }
        } catch {
            print("error: \(error)")
            exit(1)
        }
    }
}
