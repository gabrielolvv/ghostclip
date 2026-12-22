using System.Diagnostics;
using Ghostclip.Core;
using Microsoft.Playwright;

namespace Ghostclip.App.Tests;

/// <summary>
/// Ghostclip.exe itself: the tray, the recorder it starts and the library's window. It uses this user's GhostclipData,
/// and with a GPU it would record the screen, so it only runs where GHOSTCLIP_APP_EXE says to: CI, which has neither a
/// GPU nor a Ghostclip of its own. Elsewhere the tests are skipped, and where someone uses Ghostclip they refuse to run.
/// </summary>
internal sealed class RealApp : IAsyncDisposable
{
    private const string ExitEvent = @"Local\Ghostclip.Exit";
    private const string HostMutex = @"Local\Ghostclip.Host";

    private static readonly GhostclipPaths Paths = GhostclipPaths.Default;

    private readonly string _dir = Directory.CreateTempSubdirectory("ghostclip-app-").FullName;
    private readonly List<Process> _processes = [];
    private Process? _tray;

    private RealApp()
    {
    }

    private static string? Exe => Environment.GetEnvironmentVariable("GHOSTCLIP_APP_EXE") is { Length: > 0 } exe ? Path.GetFullPath(exe) : null;

    private static string? FfmpegDir => Environment.GetEnvironmentVariable("GHOSTCLIP_FFMPEG_DIR") is { Length: > 0 } dir ? dir : null;

    public static RealApp Create()
    {
        Assert.SkipWhen(Exe is null || FfmpegDir is null, "GHOSTCLIP_APP_EXE and GHOSTCLIP_FFMPEG_DIR aren't both set");
        if (File.Exists(Paths.ConfigFile) || Mutex.TryOpenExisting(HostMutex, out _))
        {
            Assert.Fail($"Ghostclip is in use here ({Paths.ConfigFile}): these tests would change its settings.");
        }
        return new RealApp();
    }

    public string ClipsFolder => Path.Combine(_dir, "Clips");

    public string BufferFolder => GhostclipPaths.BufferDirIn(_dir);

    public static string RealFfmpeg => Path.Combine(FfmpegDir!, "ffmpeg.exe");

    /// <summary>Settings that touch nothing but this test's folder. With no FFmpeg to run, the recorder says so and waits.</summary>
    public GhostclipConfig Config => new()
    {
        BufferFolder = _dir, ClipsFolder = ClipsFolder, FfmpegPath = Path.Combine(_dir, "none.exe"), Language = UiLanguage.English,
        SystemAudio = false, ConfirmationSound = false, StartWithWindows = false,
    };

    public static RecorderStatus? Status => StatusFile.Read(Paths.StatusFile);

    public static void Configure(GhostclipConfig config) => ConfigStore.Save(Paths.ConfigFile, config);

    public async Task<Process> StartTrayAsync(GhostclipConfig config)
    {
        Paths.EnsureCreated();
        Configure(config);
        _tray = Start([]);
        // Written once its commands are listened for and the recorder is on its way.
        await UntilAsync(() => Status?.ProcessId == _tray.Id, "the tray never wrote its status");
        return _tray;
    }

    /// <summary>Another launch of Ghostclip.exe, as from a Stream Deck; its exit code.</summary>
    public async Task<int> LaunchAsync(params string[] args)
    {
        var process = Start(args);
        await ExitedAsync(process, string.Join(' ', args.DefaultIfEmpty("a second copy")));
        return process.ExitCode;
    }

    /// <summary>
    /// What the installer does before an update or an uninstall. It must be quick, with no recorder started on the way
    /// out and none left. <paramref name="starting"/>: the first may not have been started yet.
    /// </summary>
    public async Task<int> ExitTrayAsync(bool starting = false)
    {
        var before = RecordersStarted();
        var waited = Stopwatch.StartNew();
        using (var exit = EventWaitHandle.OpenExisting(ExitEvent)) exit.Set();
        await ExitedAsync(_tray!, "the tray");
        waited.Stop();
        Assert.True(starting || RecordersStarted() == before, $"exiting took {waited.Elapsed.TotalSeconds:0.0} s and started a recorder again. {Logs()}");
        Assert.True(waited.Elapsed < TimeSpan.FromSeconds(4), $"exiting took {waited.Elapsed.TotalSeconds:0.0} s. {Logs()}");
        Assert.True(Recorders().Count == 0, $"a recorder is still running. {Logs()}");
        return _tray!.ExitCode;
    }

    /// <summary>This build's recorders, and nobody else's.</summary>
    public static IReadOnlyList<int> Recorders()
    {
        var ours = Path.Combine(Path.GetDirectoryName(Exe!)!, "Ghostclip.Worker.exe");
        var found = new List<int>();
        foreach (var process in Process.GetProcessesByName("Ghostclip.Worker"))
        {
            using (process)
            {
                try
                {
                    if (string.Equals(process.MainModule?.FileName, ours, StringComparison.OrdinalIgnoreCase)) found.Add(process.Id);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // Gone while it was being looked at.
                }
            }
        }
        return found;
    }

    /// <summary>6 s of a made-up clip in the replay buffer, cut as the recorder cuts it.</summary>
    public async Task FillBufferAsync()
    {
        Directory.CreateDirectory(BufferFolder);
        var clip = Path.Combine(AppContext.BaseDirectory, "Fixtures", "two-tracks.mp4");
        var cut = await ProcessRunner.RunAsync(RealFfmpeg,
            ["-hide_banner", "-nostdin", "-loglevel", "error", "-i", clip, "-map", "0", "-c", "copy", "-f", "segment", "-segment_time", "2",
                "-segment_format", "mpegts", "-segment_start_number", "1", "-reset_timestamps", "0", Path.Combine(BufferFolder, SegmentRing.FfmpegPattern)],
            TimeSpan.FromMinutes(1));
        Assert.True(cut.Succeeded, cut.FirstError);
        Assert.Equal(3, SegmentRing.Scan(BufferFolder).Count);
    }

    public string[] Clips(string pattern = "*.mp4") =>
        Directory.Exists(ClipsFolder) ? Directory.GetFiles(ClipsFolder, pattern, SearchOption.AllDirectories) : [];

    /// <summary>The library's window, and the page inside it as WebView2 shows it, with the app answering.</summary>
    public async Task<(Process Window, IPage Page)> OpenLibraryAsync(IPlaywright playwright)
    {
        var port = Environment.GetEnvironmentVariable("GHOSTCLIP_WEBVIEW_PORT");
        Assert.False(string.IsNullOrEmpty(port), "GHOSTCLIP_WEBVIEW_PORT isn't set");
        var window = Start(["--library"]);
        // Looked for from outside first: connecting while WebView2 still starts, and letting go of it, can end it.
        var home = "https://" + LibraryOrigin.AppHost + "/";
        var seen = "nothing";
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        await UntilAsync(async () =>
        {
            Assert.False(window.HasExited, $"the library closed by itself. {Logs()}");
            try
            {
                seen = await http.GetStringAsync($"http://127.0.0.1:{port}/json/list", TestContext.Current.CancellationToken);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                seen = ex.Message;
            }
            return seen.Contains(home, StringComparison.Ordinal);
        }, () => $"the library's page never loaded: {seen} (administrator: {Environment.IsPrivilegedProcess}). WebView2: {WebViewCommandLines()}");
        var browser = await playwright.Chromium.ConnectOverCDPAsync($"http://127.0.0.1:{port}");
        var page = browser.Contexts.SelectMany(c => c.Pages).Single(p => p.Url.StartsWith(home, StringComparison.Ordinal));
        return (window, page);
    }

    public static async Task CloseLibraryAsync(Process window)
    {
        window.Refresh();
        Assert.True(window.CloseMainWindow(), "the library has no window to close");
        await ExitedAsync(window, "the library");
        Assert.Equal(0, window.ExitCode);
    }

    public Task UntilAsync(Func<bool> done, string what) => UntilAsync(() => Task.FromResult(done()), () => what);

    private static async Task UntilAsync(Func<Task<bool>> done, Func<string> what)
    {
        var waited = Stopwatch.StartNew();
        while (!await done())
        {
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(60), $"{what()}. Status: {Status}. {Logs()}");
            await Task.Delay(200, TestContext.Current.CancellationToken);
        }
    }

    private Process Start(string[] args)
    {
        var process = Process.Start(new ProcessStartInfo(Exe!, args) { UseShellExecute = false })!;
        _processes.Add(process);
        return process;
    }

    private static async Task ExitedAsync(Process process, string what)
    {
        try
        {
            await process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        }
        catch (TimeoutException)
        {
            Assert.Fail($"{what} didn't exit. {Logs()}");
        }
    }

    // How WebView2 was started, for a failure in CI to say why.
    private static string WebViewCommandLines()
    {
        using var ps = Process.Start(new ProcessStartInfo("powershell",
            ["-NoProfile", "-Command", "Get-CimInstance Win32_Process -Filter \"Name='msedgewebview2.exe'\" | Where-Object { $_.CommandLine -notmatch '--type=' } | ForEach-Object CommandLine"])
            { RedirectStandardOutput = true, CreateNoWindow = true })!;
        var text = ps.StandardOutput.ReadToEnd();
        ps.WaitForExit();
        return text;
    }

    private static int RecordersStarted() => Directory.GetFiles(Paths.LogsDir, "host-*.log").Sum(f => ReadShared(f).Split("Worker started").Length - 1);

    private static string ReadShared(string file)
    {
        using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return reader.ReadToEnd();
    }

    // The end of what each process logged, for a failure in CI to say why.
    private static string Logs()
    {
        var text = new System.Text.StringBuilder();
        foreach (var file in new DirectoryInfo(Paths.LogsDir).EnumerateFiles("*.log"))
        {
            text.AppendLine().AppendLine(file.Name).AppendJoin(Environment.NewLine, ReadShared(file.FullName).Split(Environment.NewLine).TakeLast(25));
        }
        return text.ToString();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var process in _processes)
        {
            try
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
            catch (InvalidOperationException)
            {
            }
            process.Dispose();
        }
        // Only what the app wrote for this test: the next one starts as on a new PC.
        foreach (var file in new[] { Paths.ConfigFile, Paths.StatusFile, Paths.LibraryFile, Paths.BufferFoldersFile }) File.Delete(file);
        for (var tries = 0; ; tries++)
        {
            try
            {
                Directory.Delete(_dir, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && tries < 20)
            {
                // A process that was just ended can hold its files a moment longer.
                await Task.Delay(250);
            }
        }
    }
}
