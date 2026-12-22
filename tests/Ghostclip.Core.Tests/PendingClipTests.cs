using Ghostclip.Core;

namespace Ghostclip.Core.Tests;

// A clip or session left in Pending by a run that ended first, as when Windows crashes mid-game. The list and details
// are rewritten every two seconds, so a crash can leave either empty or full of zeros; the segments are the recording.
public sealed class PendingClipTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ghostclip-pending-").FullName;

    public PendingClipTests()
    {
        foreach (var n in new[] { 101, 99, 100 }) File.WriteAllBytes(Path.Combine(_dir, SegmentRing.FileName(n)), [0x47]);
        WriteList([99, 100, 101]);
        File.WriteAllLines(Path.Combine(_dir, PendingClip.MetaFile), ["Elden Ring", "2026-12-22T13:00:00.0000000", "180", "Game|Microphone"]);
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string ListPath => Path.Combine(_dir, PendingClip.ListFile);

    private static string ListOf(params long[] segments) => FfmpegArgs.ConcatList(segments.Select(SegmentRing.FileName));

    private void WriteList(long[] segments) => File.WriteAllText(ListPath, ListOf(segments));

    private void Zero(string file) => File.WriteAllBytes(Path.Combine(_dir, file), new byte[new FileInfo(Path.Combine(_dir, file)).Length]);

    [Fact]
    public void It_is_read_with_its_game_time_audio_and_bookmarks()
    {
        File.WriteAllLines(Path.Combine(_dir, PendingClip.BookmarksFile), ["2.5", "not a number", "4"]);
        var clip = PendingClip.Read(_dir)!;

        Assert.Equal(("Elden Ring", new DateTime(2026, 12, 22, 13, 0, 0), 3, 180), (clip.Game, clip.Time, clip.Segments, clip.AudioLeadMs));
        Assert.Equal(["Game", "Microphone"], clip.AudioTitles!);
        Assert.Equal([2.5, 4], clip.Bookmarks!);
    }

    [Theory]
    [InlineData("zeros")]
    [InlineData("empty")]
    [InlineData("cut short")]
    [InlineData("gone")]
    public void A_damaged_list_is_made_again_from_the_segments_in_order(string damage)
    {
        switch (damage)
        {
            case "zeros": Zero(PendingClip.ListFile); break;
            case "empty": File.WriteAllText(ListPath, ""); break;
            case "cut short": WriteList([99]); break;
            case "gone": File.Delete(ListPath); break;
        }

        Assert.Equal(3, PendingClip.Read(_dir)?.Segments);
        Assert.Equal(ListOf(99, 100, 101), File.ReadAllText(ListPath));
    }

    [Fact]
    public void A_good_list_is_left_as_it_is()
    {
        var written = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(ListPath, written);
        Assert.NotNull(PendingClip.Read(_dir));
        // A full disk could refuse a write that isn't needed.
        Assert.Equal(written, File.GetLastWriteTimeUtc(ListPath));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void With_its_details_lost_it_is_still_saved_under_the_fallback_name(bool zeros)
    {
        if (zeros) Zero(PendingClip.MetaFile);
        else File.WriteAllText(Path.Combine(_dir, PendingClip.MetaFile), "");
        var clip = PendingClip.Read(_dir)!;

        Assert.Equal((ClipNaming.FallbackGame, 0), (clip.Game, clip.AudioLeadMs));
        Assert.Null(clip.AudioTitles);
        Assert.Equal(Directory.GetCreationTime(_dir), clip.Time);
    }

    [Fact]
    public void Without_details_or_without_segments_there_is_nothing_to_save()
    {
        // The details go first once a clip is saved: what's left is a leftover, not a clip to save again.
        var meta = Path.Combine(_dir, PendingClip.MetaFile);
        var details = File.ReadAllText(meta);
        File.Delete(meta);
        Assert.Null(PendingClip.Read(_dir));

        File.WriteAllText(meta, details);
        foreach (var segment in Directory.GetFiles(_dir, "*.ts")) File.Delete(segment);
        Assert.Null(PendingClip.Read(_dir));
    }
}
