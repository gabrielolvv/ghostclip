using Ghostclip.Core;

namespace Ghostclip.Core.Tests;

// Copies of a clip being made while another is, or for a long time, or not at all: each keeps its own file, has the
// time it needs, and says so when Windows won't run FFmpeg.
public sealed class CopiesSideBySideTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ghostclip-copies-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void A_copy_still_being_made_keeps_its_name_from_the_next_one()
    {
        var clip = Path.Combine(_dir, "G_2026-12-22_10-00-00.mp4");
        var first = ClipNaming.DerivedPath(clip, "trim", PartFile.IsTaken);
        Assert.Equal("G_2026-12-22_10-00-00_trim.mp4", Path.GetFileName(first));

        File.WriteAllText(PartFile.For(first), "half of it");
        var second = ClipNaming.DerivedPath(clip, "trim", PartFile.IsTaken);
        Assert.Equal("G_2026-12-22_10-00-00_trim_2.mp4", Path.GetFileName(second));

        // Finished, the first is simply there, and the second goes on under its own name.
        PartFile.Commit(first);
        Assert.True(PartFile.IsTaken(first));
        Assert.False(PartFile.IsTaken(second));
    }

    [Fact]
    public void A_trim_has_time_for_hours_of_a_session_on_a_slow_disk()
    {
        // An hour at 20 Mbps is about 9 GB, written twice (faststart): 6 minutes at 50 MB/s.
        Assert.True(FfmpegArgs.CopyTimeout(3600) >= TimeSpan.FromMinutes(20));
        Assert.True(FfmpegArgs.CopyTimeout(5) >= TimeSpan.FromMinutes(2));
        // Never less than the part is long.
        Assert.True(FfmpegArgs.CopyTimeout(8 * 3600) >= TimeSpan.FromHours(8));
    }

    [Fact]
    public async Task A_program_windows_wont_start_says_which_and_why_as_any_failed_step_does()
    {
        // As an antivirus holding ffmpeg.exe, or one half downloaded: what saving a clip catches and shows.
        var exe = Path.Combine(_dir, "ffmpeg.exe");
        await File.WriteAllTextAsync(exe, "not a program", TestContext.Current.CancellationToken);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ProcessRunner.RunAsync(exe, ["-version"], TimeSpan.FromSeconds(5), ct: TestContext.Current.CancellationToken));
        Assert.Contains("ffmpeg.exe", ex.Message);
        var windows = Assert.IsType<System.ComponentModel.Win32Exception>(ex.InnerException);
        Assert.EndsWith(new System.ComponentModel.Win32Exception(windows.NativeErrorCode).Message, ex.Message);
    }
}
