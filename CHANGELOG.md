# Changelog

## 1.1.0 — 2026-12-10

- **All Folders**: every drive's folders in one list, as if they were on one drive. Grouped by year (from the folder name, or the oldest file inside), sorted by name, so the same folder on two drives sits on neighbouring rows, marked "2 copies" or "2 copies, differ" when size or file count don't match. Backup containers like `_from-Archive/` show the dated folders inside them. Filter, "Duplicates only", newest or oldest first
- **Browse by Drive**: one tree of all drives, connected or not, down to folders and files; filter folders across all drives
- Windows (experimental): the same two views; the app now writes startup errors to `%LOCALAPPDATA%\DriveShelf\crash.log` and shows them, and no longer closes silently (a missing resource file in 1.0.0); `dshelf.exe` explains itself when double-clicked
- `scripts/demo-catalog.py` makes a demo catalog for screenshots and testing

## 1.0.0 — 2026-12-09

First public release.

- Shelf of every drive ever connected: list (default) or grid, sorting, optional columns, status dot, folder tree and details for offline drives
- Offline search across all drives; duplicates view sorted by wasted space
- Card copy by shooting date: a folder per date with an optional project name, photos in `photo/` on mixed days, optional `video/`, All / Video / Photos filter, option to keep the card's folders
- Copy or move folders from any connected drive to other drives
- One read, many destinations, every copy read back and verified with XXH64; `.shelf/*.xxh64` checksum lists in each destination
- Drives behind one USB bridge are processed one at a time
- Card detection: SD slot, removable media up to 2 TB, camera and recorder folders (DCIM, PRIVATE, AVCHD, XDROOT, Zoom FOLDER01 and more)
- Eject and Unmount; menu bar with jobs, card copy, Eject All / Unmount All
- Universal app (Apple silicon + Intel), macOS 14+
- `dshelf` command-line tool
