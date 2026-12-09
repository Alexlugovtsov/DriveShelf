using System.Globalization;

namespace DriveShelf.Core;

/// What a file on a card is to the shoot.
public enum CardRole { Shot, Sidecar, Index }

public sealed record CardFile(CopyItem Item, CardRole Role, MediaKind Kind, string? Owner, DateTime? Time);

/// Which shots to copy.
public enum ShotFilter { All, Video, Photo }

public static class ShotFilters
{
    public static bool Accepts(this ShotFilter f, MediaKind k) => f switch
    {
        ShotFilter.Video => k is MediaKind.Video or MediaKind.Audio,   // sound recorded alongside the video
        ShotFilter.Photo => k == MediaKind.Photo,
        _ => true,
    };
}

/// All files of one shooting day on a card.
public sealed class ShootDay(string key, DateTime date)
{
    public string Key { get; } = key;          // yyyy-MM-dd in local time
    public DateTime Date { get; } = date;      // start of that day
    public List<CardFile> Files { get; } = [];

    public IEnumerable<CardFile> Shots(ShotFilter f = ShotFilter.All) => Files.Where(c => c.Role == CardRole.Shot && f.Accepts(c.Kind));
    public int Count(MediaKind k) => Files.Count(c => c.Role == CardRole.Shot && c.Kind == k);
    public int Videos => Count(MediaKind.Video);
    public int Photos => Count(MediaKind.Photo);
    public int Audio => Count(MediaKind.Audio);

    public (DateTime From, DateTime To)? Span(ShotFilter f = ShotFilter.All)
    {
        var t = Shots(f).Where(c => c.Time != null).Select(c => c.Time!.Value).ToList();
        return t.Count == 0 ? null : (t.Min(), t.Max());
    }

    /// Files to copy for this day.
    /// flat: shots and the sidecars next to them go straight into the day's folder; thumbnails, proxies and
    /// card indexes stay on the card. Otherwise the card's own folders are kept, with every sidecar and the card indexes.
    public List<CardFile> Selection(ShotFilter f, bool flat)
    {
        var shotRels = Shots(f).Select(c => c.Item.Rel).ToHashSet(StringComparer.Ordinal);
        if (shotRels.Count == 0) return [];
        return Files.Where(c => c.Role switch
        {
            CardRole.Shot => shotRels.Contains(c.Item.Rel),
            CardRole.Sidecar => c.Owner != null && shotRels.Contains(c.Owner) && (!flat || Dir(c.Item.Rel) == Dir(c.Owner)),
            _ => !flat,
        }).ToList();
    }

    public long Bytes(ShotFilter f, bool flat) => Selection(f, flat).Sum(c => c.Item.Size);

    static string Dir(string rel) { var i = rel.LastIndexOf('/'); return i < 0 ? "" : rel[..i]; }
}

/// Groups a card's files by the day they were shot. Same rules as the macOS app:
/// shooting time is the file's creation date (falling back to the modification date); only media outside the
/// camera's service folders count as shots; sidecars follow their clip by name; service files whose clip is gone
/// are left out; card indexes join the nearest shooting day.
public static class ShootDates
{
    public static readonly HashSet<string> ServiceFolders = new(StringComparer.OrdinalIgnoreCase)
        { "thmbnl", "sub", "avf_info", "database", "sony", "misc", "cache", "take", "general", "gps", "proxy", "thumbnails", "xdroot", "cliplist" };

    public static List<ShootDay> Scan(string root, bool skipHidden = true) => Group(CopyEngine.SourceFiles(root, skipHidden));

    public static List<ShootDay> Group(IReadOnlyList<CopyItem> items)
    {
        static bool InService(string rel)
        {
            var parts = rel.Split('/');
            for (int i = 0; i < parts.Length - 1; i++) if (ServiceFolders.Contains(parts[i])) return true;
            return false;
        }
        static string Stem(string rel)
        {
            var s = Path.GetFileNameWithoutExtension(rel[(rel.LastIndexOf('/') + 1)..]).ToUpperInvariant();
            // Sony thumbnails and some recorders prefix the date: 20261009_C0001T01
            if (s.Length > 9 && s[..8].All(char.IsAsciiDigit) && s[8] == '_') s = s[9..];
            return s;
        }

        // 1. Shots: media files outside service folders.
        var shot = new Dictionary<string, (DateTime t, MediaKind k)>(StringComparer.Ordinal);
        var byStem = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var it in items)
        {
            var kind = MediaKinds.FromPath(it.Rel);
            if (kind == MediaKind.Other || InService(it.Rel)) continue;
            var t = it.Created ?? it.Modified;
            if (t == null) continue;
            shot[it.Rel] = (t.Value, kind);
            byStem.TryAdd(Stem(it.Rel), it.Rel);
        }
        string? OwnerOf(string rel)
        {
            var st = Stem(rel);
            for (int n = st.Length; n >= 4; n--)   // longest shot stem that prefixes this file's stem
                if (byStem.TryGetValue(st[..n], out var r) && r != rel) return r;
            return null;
        }

        // 2. Place every file on a day.
        var days = new Dictionary<string, ShootDay>(StringComparer.Ordinal);
        var loose = new List<CopyItem>();
        void Add(CardFile f, DateTime time)
        {
            var key = time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (!days.TryGetValue(key, out var d)) days[key] = d = new ShootDay(key, time.Date);
            d.Files.Add(f);
        }
        foreach (var it in items)
        {
            if (shot.TryGetValue(it.Rel, out var s)) Add(new CardFile(it, CardRole.Shot, s.k, null, s.t), s.t);
            else if (OwnerOf(it.Rel) is { } o && shot.TryGetValue(o, out var os)) Add(new CardFile(it, CardRole.Sidecar, os.k, o, null), os.t);
            else if (!InService(it.Rel)) loose.Add(it);   // a leftover of a deleted clip in a service folder is dropped
        }

        // 3. Card indexes join the shooting day nearest to their own date; a plain folder without media keeps file dates.
        bool hasShots = days.Count > 0;
        foreach (var it in loose)
        {
            var t = it.Modified ?? it.Created ?? DateTime.Now;
            if (!hasShots) Add(new CardFile(it, CardRole.Shot, MediaKind.Other, null, t), t);
            else days.Values.MinBy(d => Math.Abs((d.Date - t).TotalSeconds))!.Files.Add(new CardFile(it, CardRole.Index, MediaKind.Other, null, null));
        }
        return days.Values.OrderByDescending(d => d.Key, StringComparer.Ordinal).ToList();   // newest first
    }

    /// Folder name: the date part, then "-project" when a project name is given.
    public static string FolderName(string dateTemplate, string project, string source, DateTime date)
    {
        var d = FolderTemplate.Render(dateTemplate, source, date);
        var p = FolderTemplate.Render(project, source, date).Trim();
        if (p.Length == 0) return d;
        if (d.Length == 0) return p;
        return d + "-" + p;
    }

    /// Items of the chosen days, placed in their folders.
    /// perDay: a folder per shooting date, otherwise one folder dated `today`.
    /// flat: files go straight into that folder (same-name files get -2, -3…); otherwise the card's folders are kept.
    /// When a day holds both photos and video, photos go into photo/ and video stays in the folder, or goes into video/.
    public static List<CopyItem> Plan(IEnumerable<ShootDay> days, ShotFilter filter = ShotFilter.All, bool flat = true, bool perDay = true,
                                      bool videoSubfolder = false, string dateTemplate = "{date}", string project = "",
                                      string source = "", DateTime? today = null)
    {
        var used = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var outList = new List<CopyItem>();
        foreach (var d in days.OrderBy(d => d.Key, StringComparer.Ordinal))
        {
            var baseFolder = FolderName(dateTemplate, project, source, perDay ? d.Date : today ?? DateTime.Now);
            var sel = d.Selection(filter, flat);
            bool hasPhoto = sel.Any(c => c.Role == CardRole.Shot && c.Kind == MediaKind.Photo);
            bool hasVideo = sel.Any(c => c.Role == CardRole.Shot && c.Kind is MediaKind.Video or MediaKind.Audio);
            bool split = flat && hasPhoto && hasVideo;
            foreach (var c in sel.OrderBy(c => c.Item.Rel, StringComparer.Ordinal))
            {
                var folder = baseFolder;
                if (split)
                {
                    if (c.Kind == MediaKind.Photo) folder += "/photo";
                    else if (videoSubfolder) folder += "/video";
                }
                var rel = c.Item.Rel;
                if (flat)
                {
                    var name = rel[(rel.LastIndexOf('/') + 1)..];
                    if (!used.TryGetValue(folder, out var taken)) used[folder] = taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var candidate = name;
                    for (int n = 2; taken.Contains(candidate); n++)
                    {
                        var ext = Path.GetExtension(name);
                        candidate = Path.GetFileNameWithoutExtension(name) + "-" + n + ext;
                    }
                    taken.Add(candidate);
                    rel = candidate;
                }
                outList.Add(c.Item with { Rel = rel, Folder = folder });
            }
        }
        return outList;
    }
}
