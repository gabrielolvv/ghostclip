using System.Text.Json;
using Microsoft.Playwright;

// One browser for every class: each opening its own took more memory than a busy PC has, and pages crashed.
// Tests don't meet in it, as each page has a context, and so storage, of its own.
[assembly: AssemblyFixture(typeof(Ghostclip.Page.Tests.Edge))]

namespace Ghostclip.Page.Tests;

/// <summary>
/// The library page (src/Ghostclip.Host/Library/wwwroot) in Edge, which is WebView2's engine, with no window. It's
/// served at its own origin from the folder itself, and a stand-in for the app's bridge keeps what the page posts
/// and lets a test send it what the app would.
/// </summary>
public sealed class Edge : IAsyncLifetime
{
    private IPlaywright? _playwright;

    public IBrowser Browser { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        _playwright = await Playwright.CreateAsync();
        Browser = await _playwright.Chromium.LaunchAsync(new() { Channel = "msedge", Headless = true });
    }

    public async ValueTask DisposeAsync()
    {
        await Browser.CloseAsync();
        _playwright?.Dispose();
    }
}

internal sealed class LibraryPage : IAsyncDisposable
{
    private const string Origin = "https://app.ghostclip/";

    // As WebView2 gives it to the page: postMessage takes a string, and messages come to listeners as { data }.
    private const string Bridge = """
        window.__posted = [];
        window.__listeners = [];
        window.chrome = { webview: {
          addEventListener: (type, f) => window.__listeners.push(f),
          postMessage: json => window.__posted.push(JSON.parse(json)),
        } };
        window.__send = e => window.__listeners.forEach(f => f({ data: JSON.stringify(e) }));
        """;

    private readonly IBrowserContext _context;

    public IPage Page { get; }

    private LibraryPage(IBrowserContext context, IPage page)
    {
        _context = context;
        Page = page;
    }

    public static async Task<LibraryPage> OpenAsync(IBrowser browser)
    {
        var context = await browser.NewContextAsync(new() { ViewportSize = new() { Width = 1280, Height = 900 } });
        // Clips, thumbnails and tracks: nothing to play here. First, as the route added last is the one tried first.
        await context.RouteAsync("https://*.ghostclip/**", route => route.FulfillAsync(new() { Status = 404 }));
        await context.RouteAsync(Origin + "**", async route =>
        {
            var path = new Uri(route.Request.Url).AbsolutePath.TrimStart('/');
            var file = Path.Combine(Wwwroot, path.Length == 0 ? "index.html" : path.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(file)) await route.FulfillAsync(new() { Path = file });
            else await route.FulfillAsync(new() { Status = 404 });
        });
        await context.AddInitScriptAsync(Bridge);
        var page = await context.NewPageAsync();
        await page.GotoAsync(Origin + "index.html?lang=en");
        return new LibraryPage(context, page);
    }

    private static string Wwwroot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Ghostclip.slnx"))) dir = dir.Parent;
            return Path.Combine(dir?.FullName ?? throw new DirectoryNotFoundException("Ghostclip.slnx"), "src", "Ghostclip.Host", "Library", "wwwroot");
        }
    }

    /// <summary>Sends the page a message from the app, as a LibraryEvent comes.</summary>
    public Task SendAsync(object message) => Page.EvaluateAsync("m => window.__send(m)", message);

    /// <summary>Sends the page a LibraryEvent serialized as the app serializes it.</summary>
    public Task SendAsync(Ghostclip.Core.LibraryEvent e) =>
        Page.EvaluateAsync("j => window.__send(JSON.parse(j))", JsonSerializer.Serialize(e, Ghostclip.Core.LibraryJson.Default.LibraryEvent));

    /// <summary>What the page has posted to the app, of one type.</summary>
    public async Task<IReadOnlyList<JsonElement>> PostedAsync(string type)
    {
        // As the app gets them, a JSON string: Playwright's own handover of objects adds "$id" marks of its own.
        var json = await Page.EvaluateAsync<string>("() => JSON.stringify(window.__posted)");
        var all = JsonDocument.Parse(json).RootElement;
        return [.. all.EnumerateArray().Where(m => m.GetProperty("type").GetString() == type)];
    }

    public Task ClearPostedAsync() => Page.EvaluateAsync("() => { window.__posted.length = 0; }");

    public Task<T> EvalAsync<T>(string script, object? arg = null) => Page.EvaluateAsync<T>(script, arg);

    public Task EvalAsync(string script, object? arg = null) => Page.EvaluateAsync(script, arg);

    public static object Clip(string stem, bool derived = false, bool image = false, string version = "1", bool favorite = false) => new
    {
        path = $@"C:\V\G\{stem}.{(image ? "jpg" : "mp4")}",
        url = "https://clips.ghostclip/G/" + stem + ".mp4",
        game = "G",
        saved = "2026-11-16T10:00:00",
        bytes = 1000000,
        derived,
        version,
        image,
        favorite,
    };

    public static object Meta(int audioTracks, double duration = 30) => new
    {
        duration,
        height = 1080,
        fps = 60,
        audioTracks,
        videoCodec = "h264",
        keyframes = new[] { 0.0, 2, 4, 6, 8, 10, 12, 14, 16, 18, 20 },
        peaks = Array.Empty<float>(),
        loudMoments = Array.Empty<double>(),
        audioTitles = audioTracks == 2 ? new[] { "Game", "Microphone" } : null,
    };

    /// <summary>The list with these clips, then one of them open in the player with its details.</summary>
    public async Task OpenClipAsync(object clip, object meta, params object[] others)
    {
        await SendAsync(new { type = "clips", clips = new[] { clip }.Concat(others).ToArray() });
        var path = (string)clip.GetType().GetProperty("path")!.GetValue(clip)!;
        await EvalAsync("p => openClip(p)", path);
        await SendAsync(new { type = "meta", path, meta });
    }

    public async ValueTask DisposeAsync() => await _context.CloseAsync();
}
