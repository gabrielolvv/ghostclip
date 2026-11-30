namespace Ghostclip.Page.Tests;

// The keys of the library and the player, pressed as a person would.
public class KeysTests(Edge edge) : IClassFixture<Edge>
{
    private const string Path = @"C:\V\G\G_2026-11-16_10-00-00.mp4";
    private static readonly object Clip = LibraryPage.Clip("G_2026-11-16_10-00-00");

    // No file plays here: the video's time is a value the page sets and reads, as it would on a loaded clip.
    private const string StubTime = """
        () => {
          window.__t = 0;
          Object.defineProperty(video, 'currentTime', { get: () => window.__t, set: v => { window.__t = v; }, configurable: true });
          Object.defineProperty(video, 'paused', { get: () => true, configurable: true });
        }
        """;

    [Fact]
    public async Task Ctrl_C_on_a_card_copies_that_clip()
    {
        await using var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.SendAsync(new { type = "clips", clips = new[] { Clip } });
        await page.EvalAsync("() => document.querySelector('.card').focus()");
        await page.Page.Keyboard.PressAsync("Control+C");

        Assert.Equal([Path], (await page.PostedAsync("copy")).Select(m => m.GetProperty("path").GetString()));
    }

    [Fact]
    public async Task While_the_bar_asks_which_game_Delete_waits_and_Esc_goes_back()
    {
        await using var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.SendAsync(new { type = "clips", clips = new[] { Clip, LibraryPage.Clip("G_2026-11-16_10-00-05") } });
        await page.EvalAsync("() => document.querySelector('.card').focus()");
        await page.Page.Keyboard.PressAsync("Space");
        await page.EvalAsync("() => $('sel-game').click()");
        await page.EvalAsync("() => document.querySelector('.card').focus()");
        Assert.True(await page.EvalAsync<bool>("() => gameAsking"));

        await page.Page.Keyboard.PressAsync("Delete");
        Assert.False(await page.EvalAsync<bool>("() => binAsking"), "Delete asked about the Recycle Bin over the game question");
        Assert.True(await page.EvalAsync<bool>("() => gameAsking"));

        await page.Page.Keyboard.PressAsync("Escape");
        Assert.False(await page.EvalAsync<bool>("() => gameAsking"));
        Assert.Equal(1, await page.EvalAsync<int>("() => selected.size"));
    }

    [Fact]
    public async Task Ctrl_C_in_the_player_copies_the_marks_or_all_of_it()
    {
        await using var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.OpenClipAsync(Clip, LibraryPage.Meta(2));
        await page.EvalAsync("() => document.activeElement && document.activeElement.blur()");

        await page.Page.Keyboard.PressAsync("Control+C");
        Assert.Equal([Path], (await page.PostedAsync("copy")).Select(m => m.GetProperty("path").GetString()));

        await page.EvalAsync("() => { moveHandle('start', 4); moveHandle('end', 9); }");
        await page.Page.Keyboard.PressAsync("Control+C");
        var trim = (await page.PostedAsync("copyTrim")).Single();
        Assert.Equal(4, trim.GetProperty("start").GetDouble(), 3);
        Assert.Equal(9, trim.GetProperty("end").GetDouble(), 3);
    }

    [Fact]
    public async Task B_goes_to_the_next_bookmark_or_loud_moment_and_Shift_B_back()
    {
        await using var page = await LibraryPage.OpenAsync(edge.Browser);
        var session = new
        {
            path = Path, url = "https://clips.ghostclip/G/s.mp4", game = "G", saved = "2026-11-16T10:00:00", bytes = 1000000,
            derived = false, version = "1", bookmarks = new[] { 50.0, 150.0 },
        };
        var meta = new
        {
            duration = 300.0, height = 1080, fps = 60, audioTracks = 1, videoCodec = "h264",
            keyframes = new[] { 0.0 }, peaks = Array.Empty<float>(), loudMoments = new[] { 100.0, 200.0 },
        };
        await page.OpenClipAsync(session, meta);
        await page.EvalAsync(StubTime);
        await page.EvalAsync("() => document.activeElement && document.activeElement.blur()");

        var stops = new List<double>();
        for (var i = 0; i < 4; i++)
        {
            await page.Page.Keyboard.PressAsync("b");
            stops.Add(await page.EvalAsync<double>("() => window.__t"));
        }
        Assert.Equal([50.0, 100, 150, 200], stops);
        await page.Page.Keyboard.PressAsync("Shift+B");
        Assert.Equal(150, await page.EvalAsync<double>("() => window.__t"));

        // With the loud moments turned off, only the bookmarks.
        await page.EvalAsync("() => { $('loud-toggle').click(); window.__t = 60; }");
        await page.Page.Keyboard.PressAsync("b");
        Assert.Equal(150, await page.EvalAsync<double>("() => window.__t"));
    }

    [Fact]
    public async Task Plus_zooms_the_timeline_in_and_0_shows_all_of_it()
    {
        await using var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.OpenClipAsync(Clip, LibraryPage.Meta(2));
        await page.EvalAsync(StubTime);
        await page.EvalAsync("() => { window.__t = 15; document.activeElement && document.activeElement.blur(); }");

        await page.Page.Keyboard.PressAsync("+");
        var span = await page.EvalAsync<double>("() => view.to - view.from");
        Assert.InRange(span, 20, 22);
        Assert.True(await page.EvalAsync<bool>("() => view.from <= 15 && view.to >= 15"));

        await page.Page.Keyboard.PressAsync("0");
        Assert.True(await page.EvalAsync<bool>("() => view === null"));
    }

    [Fact]
    public async Task Zoomed_in_a_seek_with_the_video_paused_leaves_the_view_where_it_is()
    {
        await using var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.OpenClipAsync(Clip, LibraryPage.Meta(2));
        await page.EvalAsync(StubTime);
        await page.EvalAsync("() => zoomTo(currentMeta(), 10, 14)");

        // As when a trim handle is let go: the video goes there and says it's done.
        await page.EvalAsync("() => { window.__t = 25; video.dispatchEvent(new Event('seeked')); }");
        var after = await page.EvalAsync<double[]>("() => [view.from, view.to]");
        Assert.Equal(new[] { 10.0, 14.0 }, after);
    }
}
