using Ghostclip.Core;

namespace Ghostclip.Integration.Tests;

// The keyframes the library reads from a clip's index against the ones FFmpeg finds going through the file: for every
// kind of clip the app writes without a GPU they must be the same, to the microsecond, as trims start on them.
public class IndexTests
{
    private static async Task<IReadOnlyList<double>> AskedAsync(string clip) =>
        ClipMedia.ParseKeyframes((await Ff.ToolAsync("ffprobe", FfmpegArgs.Keyframes(clip))).StdOut);

    private static async Task SameAsync(string clip, string what)
    {
        var read = Mp4Index.Keyframes(clip);
        Assert.True(read is not null, $"{what}: left to FFmpeg");
        Assert.True((await AskedAsync(clip)).SequenceEqual(read), $"{what}: read {string.Join(' ', read)}");
    }

    [Fact]
    public async Task Every_kind_of_clip_the_app_writes_reads_the_same_as_from_FFmpeg()
    {
        Ff.SkipWithout();
        var dir = Ff.Temp();
        try
        {
            string At(string name) => Path.Combine(dir, name);
            await SameAsync(Ff.Clip, "a clip");

            var segments = await Ff.SegmentsAsync(At("buffer"), 100);
            var list = Path.Combine(At("buffer"), "list.ffconcat");
            await File.WriteAllTextAsync(list, FfmpegArgs.ConcatList(segments.Select(s => Path.GetFileName(s))), TestContext.Current.CancellationToken);
            await Ff.RunAsync(FfmpegArgs.Remux(list, At("saved.mp4"), 0, ["Game", "Microphone"]));
            await SameAsync(At("saved.mp4"), "a save");
            await Ff.RunAsync(FfmpegArgs.Remux(list, At("led.mp4"), 180, ["Game", "Microphone"]));
            await SameAsync(At("led.mp4"), "a save with the sound moved earlier");

            await Ff.RunAsync(FfmpegArgs.Trim(Ff.Clip, At("trim.mp4"), 2, 4.5));
            await SameAsync(At("trim.mp4"), "a trim");
            await Ff.RunAsync(FfmpegArgs.Trim(At("saved.mp4"), At("trim2.mp4"), Mp4Index.Keyframes(At("saved.mp4"))![2], 5));
            await SameAsync(At("trim2.mp4"), "a trim of a save");
            await Ff.RunAsync(FfmpegArgs.MutePart(Ff.Clip, At("muted.mp4"), 1, 2));
            await SameAsync(At("muted.mp4"), "a clip with a part muted");

            await File.WriteAllTextAsync(At("cut.ffconcat"), FfmpegArgs.CutOutList(Ff.Clip, CutOut.Kept(1, 3, Ff.ClipSeconds, Ff.ClipKeyframes)), TestContext.Current.CancellationToken);
            await Ff.RunAsync(FfmpegArgs.Join(At("cut.ffconcat"), At("cut.mp4")));
            await SameAsync(At("cut.mp4"), "a clip with a part cut out");
            await File.WriteAllTextAsync(At("join.ffconcat"), FfmpegArgs.ConcatList([Ff.Clip, At("trim.mp4")]), TestContext.Current.CancellationToken);
            await Ff.RunAsync(FfmpegArgs.Join(At("join.ffconcat"), At("joined.mp4")));
            await SameAsync(At("joined.mp4"), "clips joined");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task A_clip_made_elsewhere_reads_the_same_or_is_left_to_FFmpeg()
    {
        Ff.SkipWithout();
        var dir = Ff.Temp();
        try
        {
            string[][] ways =
            [
                ["-ss", "2.5", "-i", Ff.Clip, "-map", "0", "-c", "copy"],
                ["-itsoffset", "1.5", "-i", Ff.Clip, "-i", Ff.Clip, "-map", "0:v", "-map", "1:a", "-c", "copy"],
                ["-i", Ff.Clip, "-itsoffset", "0.7", "-i", Ff.Clip, "-map", "0:v", "-map", "1:a", "-c", "copy"],
                ["-i", Ff.Clip, "-c", "copy", "-movflags", "+frag_keyframe+empty_moov"],
                ["-i", Ff.Clip, "-c", "copy", "-use_editlist", "0"],
                ["-i", Ff.Clip, "-c", "copy", "-video_track_timescale", "59940"],
                ["-i", Ff.Clip, "-map", "0:v", "-map", "0:v", "-c", "copy"],
            ];
            foreach (var way in ways)
            {
                var clip = Path.Combine(dir, $"{Guid.NewGuid():N}.mp4");
                await Ff.RunAsync(["-v", "error", "-nostdin", .. way, "-f", "mp4", clip]);
                if (Mp4Index.Keyframes(clip) is { } read)
                {
                    Assert.True((await AskedAsync(clip)).SequenceEqual(read), $"{string.Join(' ', way)}: read {string.Join(' ', read)}");
                }
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
