# DriveShelf for Windows

> **Status: experimental, not built or run on Windows yet.** The core library and its tests pass on macOS, and the app's C# code compiles against the Windows App SDK, but the XAML has not been compiled and the app has not been started on a Windows machine. Reports and fixes are welcome.

The Windows version of DriveShelf: the same catalog, copy engine and checksum lists as the macOS app, with a WinUI 3 interface. Windows 10 1809 or later, x64 and ARM64.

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

GitHub Actions builds both architectures on every push (`.github/workflows/windows.yml`); tags `windows-v*` attach the zips to the release.

## Differences from the macOS app

- Volumes are identified by their volume GUID, so the Windows catalog (`%LOCALAPPDATA%\DriveShelf\catalog.sqlite`) is separate from a Mac's.
- External drives are USB, FireWire, SD and MMC disks, plus anything Windows reports as removable. Thunderbolt NVMe enclosures look like internal NVMe disks and are not shown yet.
- Unmount removes the drive letter after dismounting; the volume then shows as "attached but not mounted" with a Mount action.
- No menu bar extra; everything is in the main window.
