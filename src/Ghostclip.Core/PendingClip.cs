using System.Globalization;

namespace Ghostclip.Core;

/// <summary>
/// A clip or session an earlier run left in the Pending folder before it became an MP4: its segments, the list that
/// joins them and its details.
/// </summary>
/// <param name="Bookmarks">Seconds into a session that it marked; null when it has none.</param>
public sealed record PendingClip(string Dir, string Game, DateTime Time, int Segments, int AudioLeadMs, string[]? AudioTitles,
    IReadOnlyList<double>? Bookmarks)
{
    public const string ListFile = "list.ffconcat";
    public const string MetaFile = "clip.txt";
    public const string BookmarksFile = "bookmarks.txt";

    /// <summary>
    /// What <paramref name="dir"/> holds, ready to be joined. Null when there is nothing to save: no details, so it was
    /// interrupted as it was taken or is saved already, or no segments. A session rewrites its list and details every two
    /// seconds, so Windows crashing or the power going can leave them empty, cut short or full of zeros. The segments are
    /// the recording: a list that doesn't name them all is made again, or FFmpeg would refuse it on every start.
    /// </summary>
    public static PendingClip? Read(string dir)
    {
        var meta = Path.Combine(dir, MetaFile);
        if (!File.Exists(meta)) return null;
        var segments = SegmentRing.Scan(dir);
        if (segments.Count == 0) return null;
        var list = Path.Combine(dir, ListFile);
        var whole = FfmpegArgs.ConcatList(segments.Select(s => Path.GetFileName(s.Path)));
        if (!File.Exists(list) || File.ReadAllText(list) != whole) File.WriteAllText(list, whole);

        var lines = File.ReadAllLines(meta).Select(l => l.Trim('\0')).ToArray();
        var time = lines.Length > 1 && DateTime.TryParse(lines[1], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t : Directory.GetCreationTime(dir);
        var lead = lines.Length > 2 && int.TryParse(lines[2], CultureInfo.InvariantCulture, out var l) ? l : 0;
        var titles = lines.Length > 3 && lines[3].Length > 0 ? lines[3].Split('|') : null;
        return new PendingClip(dir, lines.Length > 0 && lines[0].Length > 0 ? lines[0] : ClipNaming.FallbackGame, time, segments.Count, lead, titles, ReadBookmarks(dir));
    }

    // One offset in seconds per line; a crash mid-session keeps them.
    private static IReadOnlyList<double>? ReadBookmarks(string dir)
    {
        var file = Path.Combine(dir, BookmarksFile);
        if (!File.Exists(file)) return null;
        return File.ReadAllLines(file)
            .Select(l => double.TryParse(l, NumberStyles.Float, CultureInfo.InvariantCulture, out var s) ? s : -1)
            .Where(s => s >= 0).ToList();
    }
}
