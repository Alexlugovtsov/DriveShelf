# DriveShelf

A catalog of every external drive you own, and a safe way to copy cards and projects onto them. macOS 14+ (Apple silicon and Intel) and Windows 10/11 (x64 and ARM64, experimental and not yet built on Windows, see [windows/](windows/)).

![DriveShelf icon](Resources/AppIcon-1024.png)

## What it does

- **The shelf.** Every drive you have ever connected, plugged in or not: how full it is, how much is free, how many files it holds. A coloured dot shows whether it is connected, offline, or needs attention. List or grid, sorted by name, free space, fullness, capacity or last seen. Extra columns (Indexed, Last Seen, Connection) can be switched on from the Columns menu.
- **Browse offline.** The folder tree of every indexed drive stays in the catalog, so you can look inside a drive that is sitting in a drawer.
- **Search offline.** Find a file by name across all drives (`*` and `?` work). DriveShelf tells you which drive to plug in.
- **Copy a card by shooting date.** Insert a card and DriveShelf lists every day something was shot on it. Nothing is selected until you tick a date. Each date gets its own folder (`2026-12-09`, or `2026-12-09-Project` if you type a project name). Files go straight into that folder; on a day with both photos and video, photos go into `photo/` (and video into `video/` if you want). Thumbnails and the camera's index files stay on the card; sidecars (such as Sony XML) travel with their clips. Filter by All, Video or Photos, or keep the card's own folder structure.
- **Copy or move projects between drives.** Pick any connected drive, tick the folders you want, choose the destination drives and, optionally, a folder to put them in.
- **One read, many copies, every copy verified.** The source is read once and written to every destination at the same time. Each file is hashed with XXH64 while it is read, then every copy is read back from the destination disk and compared. A checksum list (`.shelf/<date>.xxh64`, checkable with `xxhsum -c`) is saved in each destination folder.
- **Enclosure-aware.** Drives behind one USB bridge (multi-bay enclosures) are read one at a time; separate drives work in parallel.
- **Duplicates.** Files that exist on more than one drive, sorted by wasted space, with every place each copy lives.
- **Eject or unmount.** Eject powers the disk down, ready to unplug. Unmount releases only that volume.
- **Menu bar.** See connected drives and running jobs, copy an inserted card, and eject or unmount everything.

Drives are identified by volume UUID, so renaming a drive does not break the catalog. Cards (anything in an SD slot, removable media up to 2 TB, or small volumes with camera folders such as DCIM, PRIVATE or Zoom's FOLDER01) are treated as sources and never added to the shelf.

## Install

1. Download `DriveShelf-<version>-macOS.zip` from [Releases](../../releases) and unzip it.
2. Move `DriveShelf.app` to Applications.
3. The app is not notarized by Apple yet, so the first launch is blocked. Open it once, then go to **System Settings → Privacy & Security** and click **Open Anyway**. Or run:

   ```sh
   xattr -dr com.apple.quarantine /Applications/DriveShelf.app
   ```

## Build from source

Requires Swift 6 (Xcode 16+ or the Command Line Tools).

```sh
./scripts/build-app.sh             # release, universal → dist/DriveShelf.app and dist/dshelf
./scripts/build-app.sh debug       # quicker debug build
./scripts/build-app.sh release zip # also packs the release zips
./scripts/test.sh                  # core tests
```

With only the Command Line Tools selected, SwiftUI's macros and Swift Testing are not found by default;
both scripts add the plugin folders (SwiftUI's comes from an installed Xcode.app).

## Command line

```sh
dshelf volumes                 # connected external volumes
dshelf index /Volumes/Archive  # add a volume to the catalog
dshelf search C0142            # search all drives, * and ? work
dshelf dates /Volumes/CARD     # shooting dates on a card or folder
dshelf copy /Volumes/CARD /Volumes/A/2026-12-09 /Volumes/B/2026-12-09
```

Development switches: `DRIVESHELF_CATALOG=/path/to/catalog.sqlite` uses another catalog; `DRIVESHELF_INCLUDE_DISK_IMAGES=1` treats mounted disk images as drives (handy for testing).

## Where things are

The catalog is a single SQLite file: `~/Library/Application Support/DriveShelf/catalog.sqlite`. DriveShelf writes nothing to your drives except the files you copy and the `.shelf/` checksum lists next to them.

## Source layout

- `Sources/ShelfCore`: catalog (SQLite), volume detection (DiskArbitration, IOKit), indexer, shooting dates, copy engine, XXH64, resource lock
- `Sources/ShelfApp`: the SwiftUI app
- `Sources/shelf-cli`: the `dshelf` tool
- `Tests/ShelfCoreTests`

## Roadmap

- Media metadata and thumbnails, MHL reports, MD5/SHA-1 checksums
- Drive health (SMART where the bridge passes it through, I/O error watch)
- Notarized builds

## License

MIT
