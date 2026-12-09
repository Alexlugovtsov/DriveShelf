# DriveShelf for Windows

> **Status: experimental.** The app and `dshelf` are built and tested on Windows by CI (core tests and a CLI smoke test pass on `windows-latest`), but the app has not yet been tried by hand on a Windows machine with real drives. Reports and fixes are welcome.

The Windows version of DriveShelf: the same catalog, copy engine and checksum lists as the macOS app, with a WinUI 3 interface. Windows 10 1809 or later, x64 and ARM64.

## Install

From the [releases](https://github.com/Alexlugovtsov/DriveShelf/releases) page:

- **The app:** `DriveShelf-<version>-windows-x64.zip` (or `-arm64`). Unzip the whole folder and run `DriveShelf.exe` inside it. No .NET install needed. The build is unsigned, so SmartScreen asks first: **More info → Run anyway**.
- **The command-line tool:** `dshelf-<version>-windows-*.zip` holds only `dshelf.exe`, which has no window. Double-clicking it just flashes a console. Run it from Command Prompt or PowerShell instead, e.g. `.\dshelf.exe volumes`.

## Layout

- `src/DriveShelf.Core`: catalog (SQLite, same schema as macOS), XXH64, copy engine (one read, many destinations, uncached read-back verification, `.shelf/*.xxh64` manifests), shooting dates, indexer, USB-bridge-aware job lock, volume detection (WMI storage classes, cfgmgr32), eject / unmount / mount
- `src/DriveShelf.App`: WinUI 3 app (unpackaged, self-contained)
- `src/dshelf`: command-line tool
- `tests/DriveShelf.Core.Tests`: xUnit tests; they also run on macOS and Linux

## Build

Requires the .NET 10 SDK. The app builds on Windows only (the XAML compiler is a Windows tool); the core, the tests and `dshelf` build anywhere.

```powershell
dotnet test --project tests/DriveShelf.Core.Tests
dotnet publish src/DriveShelf.App -c Release -r win-x64 -p:Platform=x64 -o out/DriveShelf-win-x64
dotnet publish src/dshelf -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o out/dshelf
```

For the other architecture use `-r win-arm64 -p:Platform=ARM64`.

## Differences from the macOS app

- Volumes are identified by their volume GUID, so the Windows catalog (`%LOCALAPPDATA%\DriveShelf\catalog.sqlite`) is separate from a Mac's.
- External drives are USB, FireWire, SD and MMC disks, plus anything Windows reports as removable. Thunderbolt NVMe enclosures look like internal NVMe disks and are not shown yet.
- Unmount removes the drive letter after dismounting; the volume then shows as "attached but not mounted" with a Mount action.
- No menu bar extra; everything is in the main window.
