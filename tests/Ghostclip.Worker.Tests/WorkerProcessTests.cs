using System.Diagnostics;
using Ghostclip.Core;

namespace Ghostclip.Worker.Tests;

// The recorder as a process: that it starts, says why it can't record, cleans up, and ends when it should. CI has no
// GPU, so what it can't show is the recording itself. One class, so one at a time: they share this user's data folder.
public sealed class WorkerProcessTests : IDisposable
{
    // Everyone, on any language of Windows.
    private const string Everyone = "*S-1-1-0";

    private readonly string _dir = Directory.CreateTempSubdirectory("ghostclip-worker-").FullName;

    private string Buffer => GhostclipPaths.BufferDirIn(_dir);

    // With no FFmpeg to run it gets as far as it can without a GPU, and stays there.
    private GhostclipConfig WithoutFfmpeg => new()
    {
        BufferFolder = _dir, FfmpegPath = Path.Combine(_dir, "none.exe"), Language = UiLanguage.English, SystemAudio = false,
    };

    public void Dispose()
    {
        if (Directory.Exists(Buffer)) Icacls(Buffer, "/remove:d", Everyone, "/t");
        Directory.Delete(_dir, recursive: true);
    }

    private static void Icacls(params string[] args)
    {
        using var p = Process.Start(new ProcessStartInfo("icacls", args) { CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
    }

    private void FillBuffer(int segments)
    {
        Directory.CreateDirectory(Buffer);
        for (var i = 1; i <= segments; i++) File.WriteAllBytes(Path.Combine(Buffer, SegmentRing.FileName(i)), [0x47]);
    }

    private static async Task UntilAsync(Func<bool> done, string what)
    {
        var waited = Stopwatch.StartNew();
        while (!done())
        {
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(20), what);
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task It_says_why_it_cant_record_goes_on_answering_and_ends_when_told()
    {
        RealWorker.SkipWithout();
        await using var worker = await RealWorker.StartAsync();
        await worker.ConfigureAsync(WithoutFfmpeg);

        Assert.True((await worker.HearErrorAsync("FFmpeg was not found")).Fatal);
        await worker.HearStateAsync(WorkerState.Stopped);
        // Every second: ten without one and the tray takes it for hung.
        await worker.HearStateAsync(WorkerState.Stopped);
        await worker.SendAsync(new IpcMessage { Type = IpcType.Shutdown });
        Assert.Equal(0, await worker.ExitCodeAsync());
    }

    [Fact]
    public async Task It_doesnt_outlive_the_tray()
    {
        RealWorker.SkipWithout();
        await using var worker = await RealWorker.StartAsync();
        await worker.ConfigureAsync(WithoutFfmpeg);
        await worker.HearStateAsync(WorkerState.Stopped);
        worker.HangUp();
        await worker.ExitCodeAsync();
    }

    [Fact]
    public async Task When_recording_fails_it_says_so_and_ends_for_the_tray_to_start_it_again()
    {
        RealWorker.SkipWithout();
        // A folder Windows won't list: an error the recorder has no answer for.
        FillBuffer(1);
        Icacls(Buffer, "/deny", $"{Everyone}:(RD)");
        await using var worker = await RealWorker.StartAsync();
        await worker.ConfigureAsync(WithoutFfmpeg);

        Assert.False((await worker.HearErrorAsync("Recording stopped")).Fatal);
        Assert.Equal(1, await worker.ExitCodeAsync());
    }

    [Fact]
    public async Task The_buffer_keeps_being_cleaned_whatever_a_file_in_it_does()
    {
        RealWorker.SkipWithout();
        FillBuffer(100);
        AudioSync.Write(Buffer, new RecordingSession(1, 100));
        Icacls(Path.Combine(Buffer, AudioSync.FileName(1)), "/deny", $"{Everyone}:(R)");
        var config = WithoutFfmpeg;
        var keep = SegmentRing.KeepCount(config.MaxClipSeconds, GhostclipConfig.SegmentSeconds);
        var oldest = new FileStream(Path.Combine(Buffer, SegmentRing.FileName(1)), FileMode.Open, FileAccess.Read, FileShare.None);
        await using var worker = await RealWorker.StartAsync();
        try
        {
            await worker.ConfigureAsync(config);
            await UntilAsync(() => SegmentRing.Scan(Buffer).Count == keep + 1, "the old segments were not deleted");
        }
        finally
        {
            await oldest.DisposeAsync();
        }
        // The one that was held goes on a later pass: they still come, past the file that can't be read.
        await UntilAsync(() => SegmentRing.Scan(Buffer).Count == keep, "the cleaning stopped");
        Assert.Equal(100 - keep + 1, SegmentRing.Scan(Buffer)[0].Sequence);
    }

    [Fact]
    public async Task Paused_it_deletes_the_buffer_and_goes_on_when_told()
    {
        RealWorker.SkipWithout();
        FillBuffer(5);
        await using var worker = await RealWorker.StartAsync();
        await worker.ConfigureAsync(WithoutFfmpeg, paused: true);
        await worker.HearStateAsync(WorkerState.Paused);
        await UntilAsync(() => SegmentRing.Scan(Buffer).Count == 0, "what was on screen is still in the buffer");

        await worker.SendAsync(new IpcMessage { Type = IpcType.Pause, Paused = false });
        await worker.HearErrorAsync("FFmpeg was not found");
        await worker.HearStateAsync(WorkerState.Stopped);
    }

    [Fact]
    public async Task Without_a_GPU_it_doesnt_record_with_the_processor()
    {
        RealWorker.SkipWithout();
        var ffmpeg = Environment.GetEnvironmentVariable("GHOSTCLIP_FFMPEG_DIR");
        Assert.SkipWhen(string.IsNullOrEmpty(ffmpeg), "GHOSTCLIP_FFMPEG_DIR isn't set");
        await using var worker = await RealWorker.StartAsync();
        await worker.ConfigureAsync(WithoutFfmpeg with { FfmpegPath = Path.Combine(ffmpeg!, "ffmpeg.exe") });

        // It tries every encoder first. A session with no screen to capture is taken for a locked one.
        await worker.HearAsync(m => m.Message?.Contains("No hardware encoder", StringComparison.Ordinal) == true
            || m.Status?.State == WorkerState.WaitingForDesktop, "that there is no encoder or no screen", TimeSpan.FromSeconds(100));
        Assert.DoesNotContain(WorkerState.Recording, worker.States);
        await worker.SendAsync(new IpcMessage { Type = IpcType.Shutdown });
        Assert.Equal(0, await worker.ExitCodeAsync());
        Assert.Empty(SegmentRing.Scan(Buffer));
    }
}
