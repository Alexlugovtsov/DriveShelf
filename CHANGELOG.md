# Changelog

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
