using System.Diagnostics;
using Ghostclip.Core;
using Microsoft.Playwright;

namespace Ghostclip.App.Tests;

// The app as people run it, in CI. With no GPU it can't record there; the rest is real: the tray and the recorder it
// looks after, the commands, a save out of the replay buffer, and the library showing it in WebView2. One class, so one
// at a time: there is one tray per user.
public sealed class AppTests
{
    private const string NoFfmpeg = "FFmpeg was not found";

    [Fact]
    public async Task It_starts_the_recorder_says_why_it_cant_record_and_leaves_nothing_running()
    {
        await using var app = RealApp.Create();
        await app.StartTrayAsync(app.Config);
        await StoppedWithoutFfmpegAsync(app);
        Assert.Single(RealApp.Recorders());

        Assert.Equal(0, await app.ExitTrayAsync());
        Assert.Null(RealApp.Status);
    }

    [Fact]
    public async Task Exiting_while_the_recorder_starts_leaves_none_behind()
    {
        await using var app = RealApp.Create();
        await app.StartTrayAsync(app.Config);
        Assert.Equal(0, await app.ExitTrayAsync(starting: true));
    }

    [Fact]
    public async Task A_recorder_that_dies_is_started_again()
    {
        await using var app = RealApp.Create();
        await app.StartTrayAsync(app.Config);
        await StoppedWithoutFfmpegAsync(app);
        var first = Assert.Single(RealApp.Recorders());
        using (var recorder = Process.GetProcessById(first)) recorder.Kill();

        await app.UntilAsync(() => RealApp.Recorders() is [var second] && second != first, "no new recorder was started");
        await StoppedWithoutFfmpegAsync(app);
        Assert.Equal(0, await app.ExitTrayAsync());
    }

    [Fact]
    public async Task Another_launch_hands_its_command_to_the_one_running()
    {
        await using var app = RealApp.Create();
        // With none running there is nothing to pause, and it must not start recording.
        Assert.Equal(0, await app.LaunchAsync("--pause"));
        Assert.Empty(RealApp.Recorders());

        var tray = await app.StartTrayAsync(app.Config);
        await StoppedWithoutFfmpegAsync(app);
        Assert.Equal(0, await app.LaunchAsync());
        Assert.Equal(0, await app.LaunchAsync("--pause"));
        await app.UntilAsync(() => RealApp.Status?.State == WorkerState.Paused, "it didn't pause");
        Assert.Equal(0, await app.LaunchAsync("--pause"));
        await StoppedWithoutFfmpegAsync(app);
        Assert.False(tray.HasExited);
        Assert.Single(RealApp.Recorders());
    }

    [Fact]
    public async Task Settings_saved_while_it_runs_reach_the_recorder()
    {
        await using var app = RealApp.Create();
        await app.StartTrayAsync(app.Config);
        await StoppedWithoutFfmpegAsync(app);

        RealApp.Configure(app.Config with { FfmpegPath = RealApp.RealFfmpeg });
        // Now it has an FFmpeg, and finds no encoder. A session with no screen to capture is taken for a locked one.
        await app.UntilAsync(() => RealApp.Status is { } status && (status.State == WorkerState.WaitingForDesktop
            || (status is { State: WorkerState.Stopped, Problem: { } problem } && !problem.Contains(NoFfmpeg, StringComparison.Ordinal))), "the new settings weren't used");
    }

    [Fact]
    public async Task A_save_becomes_a_clip_the_library_plays_and_trims()
    {
        await using var app = RealApp.Create();
        await app.FillBufferAsync();
        await app.StartTrayAsync(app.Config with { FfmpegPath = RealApp.RealFfmpeg });

        Assert.Equal(0, await app.LaunchAsync("--save"));
        await app.UntilAsync(() => app.Clips().Length == 1, "the clip wasn't saved");
        await app.UntilAsync(() => !Directory.EnumerateDirectories(GhostclipPaths.PendingDirIn(Path.GetDirectoryName(app.BufferFolder)!)).Any(),
            "what the clip was made from is still there");

        using var playwright = await Playwright.CreateAsync();
        var (window, page) = await app.OpenLibraryAsync(playwright);
        await page.Locator("#grid .card").ClickAsync();
        // The details come from the app, and the picture from the file through WebView2.
        await page.WaitForFunctionAsync("() => currentMeta()?.keyframes?.length === 6 && currentMeta().peaks?.length > 0");
        await page.WaitForFunctionAsync("() => $('video').readyState >= 2 && $('video').videoWidth > 0");
        Assert.InRange(await page.EvaluateAsync<double>("() => $('video').duration"), 5.9, 6.1);
        await page.EvaluateAsync("() => { $('video').muted = true; return $('video').play(); }");
        await page.WaitForFunctionAsync("() => $('video').currentTime > 0.5");

        await page.EvaluateAsync("() => { $('video').pause(); moveHandle('end', 3); $('a-trim').click(); }");
        await app.UntilAsync(() => app.Clips("*_trim.mp4").Length == 1, "the trim wasn't saved");
        await page.WaitForFunctionAsync("() => !$('a-trim').classList.contains('busy')");

        await RealApp.CloseLibraryAsync(window);
        Assert.Equal(2, app.Clips().Length);
        Assert.Equal(0, await app.ExitTrayAsync());
    }

    private static Task StoppedWithoutFfmpegAsync(RealApp app) =>
        app.UntilAsync(() => RealApp.Status is { State: WorkerState.Stopped, Problem: { } problem } && problem.Contains(NoFfmpeg, StringComparison.Ordinal),
            "it never said that FFmpeg is missing");
}
