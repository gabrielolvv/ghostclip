using Ghostclip.Core;

namespace Ghostclip.Core.Tests;

// Files that take their time: settings another program holds as Ghostclip starts, and a session of hours on a slow disk.
public sealed class BusyFilesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ghostclip-busy-").FullName;

    private string Config => Path.Combine(_dir, "config.json");

    public BusyFilesTests() => ConfigStore.Save(Config, new GhostclipConfig { ClipSeconds = 90 });

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task Settings_held_for_a_moment_as_it_starts_are_waited_for()
    {
        // As an antivirus reading it at sign-in, when Ghostclip starts too.
        var held = new FileStream(Config, FileMode.Open, FileAccess.Read, FileShare.None);
        var letGo = Task.Run(async () =>
        {
            await Task.Delay(300, CancellationToken.None);
            await held.DisposeAsync();
        }, TestContext.Current.CancellationToken);

        var config = ConfigStore.Load(Config, out var problem);
        await letGo;
        Assert.Equal(90, config.ClipSeconds);
        Assert.Null(problem);
    }

    [Fact]
    public void Settings_that_stay_held_dont_stop_it_from_starting_and_are_left_as_they_are()
    {
        using (new FileStream(Config, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var config = ConfigStore.Load(Config, out var problem, TimeSpan.FromMilliseconds(200));
            Assert.Equal(new GhostclipConfig().ClipSeconds, config.ClipSeconds);
            Assert.Contains("config.json", problem);
        }
        Assert.Equal(90, ConfigStore.Load(Config, out _).ClipSeconds);
        Assert.False(File.Exists(Config + ".invalid"));
    }

    [Fact]
    public void Reading_all_of_a_long_session_has_the_time_a_hard_disk_takes()
    {
        // Listing keyframes reads the whole file: two hours at 20 Mbps are 18 GB, 3 minutes at 100 MB/s with nothing
        // else on the disk, and the recorder is.
        const long Gb = 1024L * 1024 * 1024;
        Assert.True(FfmpegArgs.ReadTimeout(18 * Gb) >= TimeSpan.FromMinutes(6));
        Assert.True(FfmpegArgs.ReadTimeout(100 * Gb) > FfmpegArgs.ReadTimeout(18 * Gb));
        Assert.Equal(TimeSpan.FromSeconds(60), FfmpegArgs.ReadTimeout(150 * 1024 * 1024));
    }
}
