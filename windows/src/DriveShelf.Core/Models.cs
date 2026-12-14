using System.Globalization;

namespace DriveShelf.Core;

public enum MediaKind { Video, Photo, Audio, Other }

public static class MediaKinds
{
    static readonly HashSet<string> VideoExt = new(StringComparer.OrdinalIgnoreCase)
        { "mov", "mp4", "m4v", "mxf", "mts", "m2ts", "avi", "mkv", "insv", "braw", "r3d", "crm", "webm", "3gp" };
    static readonly HashSet<string> PhotoExt = new(StringComparer.OrdinalIgnoreCase)
        { "jpg", "jpeg", "heic", "heif", "hif", "png", "tif", "tiff", "dng", "arw", "cr2", "cr3", "nef", "raf", "orf", "rw2", "srw", "pef", "gpr", "psd", "webp" };
    static readonly HashSet<string> AudioExt = new(StringComparer.OrdinalIgnoreCase)
        { "wav", "mp3", "aac", "m4a", "flac", "aif", "aiff", "caf", "ogg", "bwf" };

    public static MediaKind FromExtension(string ext)
    {
        ext = ext.TrimStart('.');
        if (VideoExt.Contains(ext)) return MediaKind.Video;
        if (PhotoExt.Contains(ext)) return MediaKind.Photo;
        if (AudioExt.Contains(ext)) return MediaKind.Audio;
        return MediaKind.Other;
    }

    public static MediaKind FromPath(string path) => FromExtension(Path.GetExtension(path));
    public static string Key(this MediaKind k) => k.ToString().ToLowerInvariant();
    public static MediaKind Parse(string? s) => Enum.TryParse<MediaKind>(s, true, out var k) ? k : MediaKind.Other;
}

public enum DriveMedium { Unknown, Ssd, Hdd }
public enum DriveHealth { Ok, Warning, Failing }

/// A drive as stored in the catalog. Identity is the volume GUID (Windows) or volume UUID (macOS).
public sealed class Drive
{
    public required string Id { get; init; }
    public string Name { get; set; } = "";
    public string? Serial { get; set; }
    public string? Model { get; set; }
    public DriveMedium Medium { get; set; }
    public string? Bus { get; set; }
    public string? Enclosure { get; set; }
    public string? EnclosureName { get; set; }
    public string? Filesystem { get; set; }
    public long Capacity { get; set; }
    public long Free { get; set; }
    public long FileCount { get; set; }
    public string? Group { get; set; }
    public string? Color { get; set; }
    public string? Notes { get; set; }
    public DateTimeOffset? FirstSeen { get; set; }
    public DateTimeOffset? LastSeen { get; set; }
    public DateTimeOffset? LastIndexed { get; set; }
    public DriveHealth Health { get; set; }

    public long Used => Math.Max(0, Capacity - Free);
    public double Fill => Capacity > 0 ? (double)Used / Capacity : 0;
}

public sealed record FileRecord(long Id, string DriveId, string Path, string Name, MediaKind Kind, long Size,
                                DateTimeOffset? Modified, string? Hash);

/// A mounted external volume as seen right now.
public sealed record VolumeInfo
{
    public required string Id { get; init; }          // volume GUID
    public required string Name { get; init; }
    public required string Root { get; init; }        // "E:\"
    public string? Serial { get; init; }
    public string? Model { get; init; }
    public DriveMedium Medium { get; init; }
    public string? Bus { get; init; }
    public string? EnclosureId { get; init; }        // drives behind the same USB bridge share this
    public string? EnclosureName { get; init; }
    public string? Filesystem { get; init; }
    public long Capacity { get; init; }
    public long Free { get; init; }
    public int? DiskNumber { get; init; }
    /// Camera card: a source, never a shelf drive.
    public bool IsCard { get; init; }
    /// The computer's own disk ("This PC"): only folders DriveShelf copied to are indexed.
    public bool IsThisComputer => Volumes.IsThisComputer(Id);
}

/// A volume without a drive letter (unmounted by DriveShelf or by hand) that can be mounted again.
public sealed record UnmountedVolume(string Id, string GuidPath, string? Label);

static class Iso
{
    public static string? Format(DateTimeOffset? d) =>
        d?.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    public static DateTimeOffset? Parse(string? s) =>
        s != null && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;
}

public static class Fmt
{
    /// Decimal units, like Finder and the macOS app.
    public static string Bytes(long b)
    {
        string[] units = ["bytes", "KB", "MB", "GB", "TB", "PB"];
        double v = b;
        int i = 0;
        while (Math.Abs(v) >= 1000 && i < units.Length - 1) { v /= 1000; i++; }
        if (i == 0) return $"{b:N0} bytes";
        return v >= 100 ? $"{v:0} {units[i]}" : v >= 10 ? $"{v:0.#} {units[i]}" : $"{v:0.##} {units[i]}";
    }

    /// "182 MB/s · 4 min left"; null while the speed is unknown.
    public static string? Speed(double bytesPerSecond, double? secondsLeft)
    {
        if (bytesPerSecond <= 0) return null;
        var s = $"{Bytes((long)bytesPerSecond)}/s";
        if (secondsLeft is double left) s += $" · {Duration(left)} left";
        return s;
    }

    public static string Duration(double seconds)
    {
        if (seconds < 60) return "<1 min";
        var t = TimeSpan.FromSeconds(seconds);
        return seconds < 3600 ? $"{(int)t.TotalMinutes} min" : $"{(int)t.TotalHours} h {t.Minutes} min";
    }

    public static string Ago(DateTimeOffset? d, DateTimeOffset? now = null)
    {
        if (d == null) return "never";
        var s = ((now ?? DateTimeOffset.Now) - d.Value).TotalSeconds;
        if (s < 60) return "just now";
        if (s < 3600) return Plural((int)(s / 60), "minute");
        if (s < 86400) return Plural((int)(s / 3600), "hour");
        if (s < 86400 * 30) return Plural((int)(s / 86400), "day");
        if (s < 86400 * 365) return Plural((int)(s / (86400 * 30)), "month");
        return Plural((int)(s / (86400 * 365)), "year");
    }

    static string Plural(int n, string unit) => $"{n} {unit}{(n == 1 ? "" : "s")} ago";
}
