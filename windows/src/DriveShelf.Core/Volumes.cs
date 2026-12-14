using System.Management;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace DriveShelf.Core;

/// What counts as a card: a source, never a shelf drive.
public static class CardRules
{
    /// Folders that cameras and recorders create at the root of their media.
    public static readonly HashSet<string> Markers = new(StringComparer.OrdinalIgnoreCase)
        { "DCIM", "PRIVATE", "AVCHD", "MP_ROOT", "XDROOT", "M4ROOT", "FOLDER01", "STEREO", "MULTI", "4CH", "SOUND" };

    /// Anything on an SD/MMC bus, removable media up to 2 TB (card readers report removable media,
    /// external drives report fixed), or a small volume with camera folders.
    public static bool LooksLikeCard(IEnumerable<string> rootNames, string? bus, bool removable, long capacity)
    {
        if (bus is "SD" or "MMC") return true;
        if (removable && capacity <= 2_000_000_000_000) return true;
        return capacity < 600_000_000_000 && rootNames.Any(Markers.Contains);
    }
}

/// External volumes on Windows: drive letters, the disk behind them (WMI storage classes) and the USB bridge (cfgmgr32).
[SupportedOSPlatform("windows")]
public static class Volumes
{
    sealed record DiskInfo(int Number, string? Bus, string? Model, string? Serial, DriveMedium Medium, bool IsSystem,
                           string? EnclosureId, string? EnclosureName);

    static string BusName(ushort t) => t switch
    {
        1 => "SCSI", 3 => "ATA", 4 => "FireWire", 6 => "Fibre Channel", 7 => "USB", 8 => "RAID", 9 => "iSCSI",
        10 => "SAS", 11 => "SATA", 12 => "SD", 13 => "MMC", 15 => "File-backed virtual", 16 => "Storage Spaces", 17 => "NVMe",
        _ => "Unknown",
    };

    static bool IsExternalBus(string? bus) => bus is "USB" or "FireWire" or "SD" or "MMC";

    /// External, ready volumes with a drive letter. Internal disks, the system disk and virtual disks are skipped.
    public static List<VolumeInfo> Mounted()
    {
        var disks = Disks();
        var letterToDisk = PartitionLetters();
        var list = new List<VolumeInfo>();
        var systemRoot = Path.GetPathRoot(Environment.SystemDirectory);
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (!d.IsReady || d.DriveType is not (DriveType.Removable or DriveType.Fixed)) continue;
                if (string.Equals(d.Name, systemRoot, StringComparison.OrdinalIgnoreCase)) continue;
                DiskInfo? disk = letterToDisk.TryGetValue(char.ToUpperInvariant(d.Name[0]), out var n) && disks.TryGetValue(n, out var di) ? di : null;
                bool removable = d.DriveType == DriveType.Removable;
                if (disk is { IsSystem: true }) continue;
                if (!removable && !IsExternalBus(disk?.Bus)) continue;
                var guid = VolumeGuid(d.Name);
                if (guid == null) continue;
                string[] rootNames;
                try { rootNames = Directory.EnumerateFileSystemEntries(d.Name).Select(Path.GetFileName).OfType<string>().ToArray(); }
                catch { rootNames = []; }
                var label = d.VolumeLabel;
                list.Add(new VolumeInfo
                {
                    Id = guid,
                    Name = string.IsNullOrWhiteSpace(label) ? d.Name.TrimEnd('\\') : label,
                    Root = d.Name,
                    Serial = disk?.Serial,
                    Model = disk?.Model,
                    Medium = disk?.Medium ?? DriveMedium.Unknown,
                    Bus = disk?.Bus,
                    EnclosureId = disk?.EnclosureId,
                    EnclosureName = disk?.EnclosureName,
                    Filesystem = d.DriveFormat,
                    Capacity = d.TotalSize,
                    Free = d.AvailableFreeSpace,
                    DiskNumber = disk?.Number,
                    IsCard = CardRules.LooksLikeCard(rootNames, disk?.Bus, removable, d.TotalSize),
                });
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return list;
    }

    /// Volumes that have a file system but no drive letter: candidates for "Mount".
    public static List<UnmountedVolume> Unmounted()
    {
        var list = new List<UnmountedVolume>();
        var sb = new StringBuilder(64);
        var h = Native.FindFirstVolumeW(sb, sb.Capacity);
        if (h == Native.Invalid) return list;
        try
        {
            do
            {
                var guidPath = sb.ToString();
                if (Native.MountPoints(guidPath).Count == 0)
                {
                    var label = new StringBuilder(261);
                    var fs = new StringBuilder(261);
                    if (Native.GetVolumeInformationW(guidPath, label, label.Capacity, out _, out _, out _, fs, fs.Capacity))
                        list.Add(new UnmountedVolume(GuidOf(guidPath), guidPath, label.ToString()));
                }
                sb.Clear();
            } while (Native.FindNextVolumeW(h, sb, sb.Capacity));
        }
        finally { Native.FindVolumeClose(h); }
        return list;
    }

    public const string ThisComputerPrefix = "pc-";
    public static bool IsThisComputer(string driveId) => driveId.StartsWith(ThisComputerPrefix, StringComparison.Ordinal);

    /// The computer's own disk as a shelf drive. Its root is the user's profile folder, so paths read "Videos/2026-12-14".
    public static VolumeInfo? ThisComputer(string? home = null)
    {
        home ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(home) || !Directory.Exists(home)) return null;
        var drive = Path.GetPathRoot(home);
        string? guid = null;
        if (OperatingSystem.IsWindows() && drive != null) { try { guid = VolumeGuid(drive); } catch { } }
        long cap = 0, free = 0; string? fs = null;
        try { var d = new DriveInfo(drive ?? home); cap = d.TotalSize; free = d.AvailableFreeSpace; fs = d.DriveFormat; } catch { }
        return new VolumeInfo
        {
            Id = ThisComputerPrefix + (guid ?? "local"), Name = "This PC", Root = home,
            Model = Environment.MachineName, Medium = DriveMedium.Ssd, Bus = "Internal",
            Filesystem = fs, Capacity = cap, Free = free,
        };
    }

    public static string? VolumeGuid(string root)
    {
        var sb = new StringBuilder(64);
        return Native.GetVolumeNameForVolumeMountPointW(root.EndsWith('\\') ? root : root + "\\", sb, sb.Capacity) ? GuidOf(sb.ToString()) : null;
    }

    static string GuidOf(string guidPath)
    {
        int a = guidPath.IndexOf('{'), b = guidPath.IndexOf('}');
        return a >= 0 && b > a ? guidPath[(a + 1)..b].ToUpperInvariant() : guidPath;
    }

    static Dictionary<char, int> PartitionLetters()
    {
        var map = new Dictionary<char, int>();
        try
        {
            using var s = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", "SELECT DriveLetter, DiskNumber FROM MSFT_Partition");
            foreach (ManagementObject p in s.Get())
            {
                var letter = Convert.ToChar(p["DriveLetter"] ?? '\0');
                if (letter != '\0') map[char.ToUpperInvariant(letter)] = Convert.ToInt32(p["DiskNumber"]);
            }
        }
        catch (ManagementException) { }
        return map;
    }

    static Dictionary<int, DiskInfo> Disks()
    {
        var media = new Dictionary<int, DriveMedium>();
        try
        {
            using var s = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", "SELECT DeviceId, MediaType FROM MSFT_PhysicalDisk");
            foreach (ManagementObject p in s.Get())
                if (int.TryParse(p["DeviceId"]?.ToString(), out var id))
                    media[id] = Convert.ToUInt16(p["MediaType"] ?? 0) switch { 3 => DriveMedium.Hdd, 4 => DriveMedium.Ssd, _ => DriveMedium.Unknown };
        }
        catch (ManagementException) { }

        var map = new Dictionary<int, DiskInfo>();
        try
        {
            using var s = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage",
                "SELECT Number, BusType, FriendlyName, Model, SerialNumber, IsSystem, IsBoot, Path FROM MSFT_Disk");
            foreach (ManagementObject d in s.Get())
            {
                int n = Convert.ToInt32(d["Number"]);
                var bus = BusName(Convert.ToUInt16(d["BusType"] ?? 0));
                var (encId, encName) = Enclosure(d["Path"]?.ToString());
                map[n] = new DiskInfo(n, bus, (d["FriendlyName"] ?? d["Model"])?.ToString()?.Trim(), CleanSerial(d["SerialNumber"]?.ToString()),
                    media.GetValueOrDefault(n), Convert.ToBoolean(d["IsSystem"] ?? false) || Convert.ToBoolean(d["IsBoot"] ?? false),
                    encId, encName);
            }
        }
        catch (ManagementException) { }
        return map;
    }

    /// USB bridges often report placeholder serials such as 000000000000; those identify nothing.
    public static string? CleanSerial(string? s)
    {
        s = s?.Trim();
        if (string.IsNullOrEmpty(s)) return null;
        return s.Any(c => !"0 -_.F".Contains(c)) ? s : null;
    }

    /// The USB device a disk sits behind: drives in one multi-bay enclosure share it.
    static (string? id, string? name) Enclosure(string? diskPath)
    {
        if (string.IsNullOrEmpty(diskPath)) return (null, null);
        // \\?\usbstor#disk&ven_x&prod_y#serial&0#{guid} → USBSTOR\DISK&VEN_X&PROD_Y\SERIAL&0
        var p = diskPath.StartsWith(@"\\?\") ? diskPath[4..] : diskPath;
        var hash = p.LastIndexOf("#{", StringComparison.Ordinal);
        if (hash > 0) p = p[..hash];
        var instance = p.Replace('#', '\\');
        if (Native.CM_Locate_DevNodeW(out var node, instance, 0) != 0) return (null, null);
        for (int depth = 0; depth < 6; depth++)
        {
            if (Native.CM_Get_Parent(out var parent, node, 0) != 0) break;
            var id = Native.DeviceId(parent);
            if (id == null) break;
            if (id.StartsWith(@"USB\VID_", StringComparison.OrdinalIgnoreCase))
                return ("usb:" + id.ToUpperInvariant(), Native.Description(parent));
            node = parent;
        }
        return (null, null);
    }

    // MARK: eject, unmount, mount

    /// Safely removes the disk behind a volume (like "Eject" in Explorer). Returns null on success, else the reason.
    public static string? Eject(VolumeInfo v)
    {
        Native.FlushVolume(v.Root);
        var diskInstance = DiskInstance(v.DiskNumber);
        if (diskInstance == null || Native.CM_Locate_DevNodeW(out var node, diskInstance, 0) != 0)
            return EjectViaShell(v.Root);
        var veto = new StringBuilder(260);
        var r = Native.CM_Request_Device_EjectW(node, out var vetoType, veto, veto.Capacity, 0);
        if (r == 0 && vetoType == 0) return null;
        // Some bridges refuse removal of the disk node; the USB device above it can be removed instead.
        if (Native.CM_Get_Parent(out var parent, node, 0) == 0 &&
            Native.CM_Request_Device_EjectW(parent, out vetoType, veto, veto.Capacity, 0) == 0 && vetoType == 0) return null;
        return vetoType != 0 ? $"in use ({VetoReason(vetoType)}{(veto.Length > 0 ? ": " + veto : "")})" : $"error 0x{r:x}";
    }

    static string? EjectViaShell(string root)
    {
        try
        {
            var shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType == null) return "Shell is not available";
            dynamic shell = Activator.CreateInstance(shellType)!;
            dynamic? item = shell.Namespace(17).ParseName(root.TrimEnd('\\'));
            if (item == null) return "volume not found";
            item.InvokeVerb("Eject");
            return null;
        }
        catch (Exception e) { return e.Message; }
    }

    static string VetoReason(int t) => t switch
    {
        1 => "a program or driver", 2 => "a program has files open", 3 => "a device", 4 => "a driver",
        5 => "illegal device request", 6 => "insufficient power", 7 => "not supported", 8 => "pending close",
        9 => "insufficient rights", 10 => "the system", 11 => "a window", 12 => "outstanding open handles", _ => "unknown",
    };

    static string? DiskInstance(int? number)
    {
        if (number == null) return null;
        try
        {
            using var s = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", $"SELECT Path FROM MSFT_Disk WHERE Number={number}");
            foreach (ManagementObject d in s.Get())
            {
                var p = d["Path"]?.ToString();
                if (p == null) continue;
                if (p.StartsWith(@"\\?\")) p = p[4..];
                var hash = p.LastIndexOf("#{", StringComparison.Ordinal);
                if (hash > 0) p = p[..hash];
                return p.Replace('#', '\\');
            }
        }
        catch (ManagementException) { }
        return null;
    }

    /// Dismounts the volume and removes its drive letter; the disk stays attached. Mount brings it back.
    public static string? Unmount(VolumeInfo v)
    {
        var err = Native.LockAndDismount(v.Root);
        if (err != null) return err;
        return Native.DeleteVolumeMountPointW(v.Root.EndsWith('\\') ? v.Root : v.Root + "\\") ? null : new System.ComponentModel.Win32Exception().Message;
    }

    /// Gives an unmounted volume the first free drive letter.
    public static string? Mount(UnmountedVolume v)
    {
        var used = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
        for (char c = 'D'; c <= 'Z'; c++)
        {
            if (used.Contains(c)) continue;
            return Native.SetVolumeMountPointW($"{c}:\\", v.GuidPath) ? null : new System.ComponentModel.Win32Exception().Message;
        }
        return "no free drive letter";
    }

    static class Native
    {
        public static readonly IntPtr Invalid = new(-1);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool GetVolumeNameForVolumeMountPointW(string mountPoint, StringBuilder name, int size);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr FindFirstVolumeW(StringBuilder name, int size);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool FindNextVolumeW(IntPtr h, StringBuilder name, int size);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool FindVolumeClose(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool GetVolumePathNamesForVolumeNameW(string volume, char[] names, int size, out int needed);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool GetVolumeInformationW(string root, StringBuilder label, int labelSize, out uint serial,
            out uint maxComponent, out uint flags, StringBuilder fs, int fsSize);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool DeleteVolumeMountPointW(string mountPoint);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool SetVolumeMountPointW(string mountPoint, string volumeName);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr sec, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool DeviceIoControl(IntPtr h, uint code, IntPtr inBuf, int inSize, IntPtr outBuf, int outSize, out int returned, IntPtr overlapped);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool FlushFileBuffers(IntPtr h);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr h);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        public static extern int CM_Locate_DevNodeW(out uint node, string id, int flags);
        [DllImport("cfgmgr32.dll")]
        public static extern int CM_Get_Parent(out uint parent, uint node, int flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern int CM_Get_Device_IDW(uint node, StringBuilder buffer, int size, int flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern int CM_Get_DevNode_Registry_PropertyW(uint node, int property, out int type, StringBuilder buffer, ref int size, int flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        public static extern int CM_Request_Device_EjectW(uint node, out int vetoType, StringBuilder vetoName, int size, int flags);

        public static List<string> MountPoints(string guidPath)
        {
            var buf = new char[1024];
            if (!GetVolumePathNamesForVolumeNameW(guidPath, buf, buf.Length, out _)) return [];
            return new string(buf).Split('\0', StringSplitOptions.RemoveEmptyEntries).ToList();
        }

        public static string? DeviceId(uint node)
        {
            var sb = new StringBuilder(512);
            return CM_Get_Device_IDW(node, sb, sb.Capacity, 0) == 0 ? sb.ToString() : null;
        }

        public static string? Description(uint node)
        {
            foreach (var prop in new[] { 0x0D /* FRIENDLYNAME */, 0x01 /* DEVICEDESC */ })
            {
                var sb = new StringBuilder(512);
                int size = sb.Capacity * 2;
                if (CM_Get_DevNode_Registry_PropertyW(node, prop, out _, sb, ref size, 0) == 0 && sb.Length > 0) return sb.ToString();
            }
            return null;
        }

        const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000, SHARE_RW = 3, OPEN_EXISTING = 3;
        const uint FSCTL_LOCK_VOLUME = 0x00090018, FSCTL_DISMOUNT_VOLUME = 0x00090020;

        static IntPtr OpenVolume(string root) =>
            CreateFileW(@"\\.\" + root.TrimEnd('\\'), GENERIC_READ | GENERIC_WRITE, SHARE_RW, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);

        public static void FlushVolume(string root)
        {
            var h = OpenVolume(root);
            if (h == Invalid) return;
            FlushFileBuffers(h);
            CloseHandle(h);
        }

        public static string? LockAndDismount(string root)
        {
            var h = OpenVolume(root);
            if (h == Invalid) return new System.ComponentModel.Win32Exception().Message;
            try
            {
                FlushFileBuffers(h);
                if (!DeviceIoControl(h, FSCTL_LOCK_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
                    return "the volume is in use";
                if (!DeviceIoControl(h, FSCTL_DISMOUNT_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
                    return new System.ComponentModel.Win32Exception().Message;
                return null;
            }
            finally { CloseHandle(h); }
        }
    }
}
