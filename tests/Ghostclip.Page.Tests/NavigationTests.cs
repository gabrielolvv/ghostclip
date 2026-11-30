namespace Ghostclip.Page.Tests;

// Going from clip to clip in the player: N and P through the list as it is on screen, Play all through a list's videos,
// what the end of a video leads to, and Esc back out.
public class NavigationTests(Edge edge) : IClassFixture<Edge>
{
    private static readonly string[] Stems = ["G_2026-11-16_10-00-15", "G_2026-11-16_10-00-10", "Boss fight", "G_2026-11-16_10-00-00"];

    private static string PathOf(string stem) => $@"C:\V\G\{stem}.mp4";

    // No file plays here: play() is counted and answers as a loaded video would, and the page sets and reads paused.
    private const string StubPlayer = """
        () => {
          window.__plays = 0;
          window.__paused = true;
          video.play = () => { window.__plays++; window.__paused = false; return Promise.resolve(); };
          video.pause = () => { window.__paused = true; };
          Object.defineProperty(video, 'paused', { get: () => window.__paused, configurable: true });
        }
        """;

    private static async Task<LibraryPage> ListAsync(Edge edge, params object[] clips)
    {
        var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.SendAsync(new { type = "clips", clips = clips.Length > 0 ? clips : Stems.Select(s => LibraryPage.Clip(s)).ToArray() });
        await page.EvalAsync(StubPlayer);
        return page;
    }

    private static Task<string?> CurrentAsync(LibraryPage page) => page.EvalAsync<string?>("() => state.current && state.current.path");

    private static Task PressAsync(LibraryPage page, string key) => page.Page.Keyboard.PressAsync(key);

    private static Task EndAsync(LibraryPage page) => page.EvalAsync("() => video.dispatchEvent(new Event('ended'))");

    [Fact]
    public async Task N_and_P_go_through_the_list_as_the_search_leaves_it_and_stop_at_its_ends()
    {
        await using var page = await ListAsync(edge);
        // "Boss fight" is left out by the search.
        await page.Page.Locator("#search").FillAsync("G_");
        await page.EvalAsync("p => openClip(p)", PathOf(Stems[0]));
        await page.EvalAsync("() => document.activeElement && document.activeElement.blur()");
        Assert.True(await page.Page.Locator("#c-prev").IsDisabledAsync());

        await PressAsync(page, "n");
        Assert.Equal(PathOf(Stems[1]), await CurrentAsync(page));
        await PressAsync(page, "n");
        Assert.Equal(PathOf(Stems[3]), await CurrentAsync(page));
        Assert.True(await page.Page.Locator("#c-next").IsDisabledAsync());
        await PressAsync(page, "n");
        Assert.Equal(PathOf(Stems[3]), await CurrentAsync(page));

        await PressAsync(page, "p");
        Assert.Equal(PathOf(Stems[1]), await CurrentAsync(page));
    }

    [Fact]
    public async Task The_next_clip_plays_when_the_one_left_was_playing_and_waits_when_it_was_paused()
    {
        await using var page = await ListAsync(edge);
        await page.EvalAsync("p => openClip(p)", PathOf(Stems[0]));
        await page.EvalAsync("() => $('c-next').click()");
        Assert.Equal(0, await page.EvalAsync<int>("() => window.__plays"));

        await page.EvalAsync("() => { window.__paused = false; $('c-next').click(); }");
        Assert.Equal(PathOf(Stems[2]), await CurrentAsync(page));
        Assert.Equal(1, await page.EvalAsync<int>("() => window.__plays"));
    }

    [Fact]
    public async Task Play_all_goes_through_the_lists_videos_one_after_another_and_says_when_it_was_the_last()
    {
        await using var page = await ListAsync(edge,
            LibraryPage.Clip(Stems[0]), LibraryPage.Clip("G_2026-11-16_10-00-12", image: true), LibraryPage.Clip(Stems[1]), LibraryPage.Clip(Stems[3]));
        await page.EvalAsync("() => $('play-all').click()");
        var info = page.Page.Locator("#seq-info");
        Assert.Equal(PathOf(Stems[0]), await CurrentAsync(page));
        Assert.Equal("1 / 3", await info.TextContentAsync());
        Assert.Equal(1, await page.EvalAsync<int>("() => window.__plays"));

        // One gone from the folder meanwhile is passed over.
        await page.SendAsync(new { type = "clips", clips = new[] { LibraryPage.Clip(Stems[0]), LibraryPage.Clip(Stems[3]) } });
        await EndAsync(page);
        Assert.Equal(PathOf(Stems[3]), await CurrentAsync(page));
        Assert.Equal("3 / 3", await info.TextContentAsync());
        Assert.Equal(2, await page.EvalAsync<int>("() => window.__plays"));

        await EndAsync(page);
        Assert.Equal(PathOf(Stems[3]), await CurrentAsync(page));
        Assert.True(await info.IsHiddenAsync());
        Assert.Equal("That was the last one", await page.Page.Locator("#toast-text").TextContentAsync());
        Assert.True(await page.EvalAsync<bool>("() => video.paused"));
    }

    [Fact]
    public async Task A_video_that_cant_play_here_doesnt_stop_Play_all()
    {
        await using var page = await ListAsync(edge);
        // The first can't be decoded here; the ones after it can.
        await page.EvalAsync("""
            () => {
              let first = true;
              video.play = () => {
                window.__plays++;
                if (first) { first = false; return Promise.reject(new DOMException('no decoder', 'NotSupportedError')); }
                return Promise.resolve();
              };
            }
            """);
        await page.EvalAsync("() => $('play-all').click()");
        await page.Page.WaitForFunctionAsync("() => window.__plays === 2");
        Assert.Equal(PathOf(Stems[1]), await CurrentAsync(page));
    }

    [Fact]
    public async Task During_Play_all_N_stays_in_what_is_playing()
    {
        await using var page = await ListAsync(edge);
        await page.Page.Locator("#search").FillAsync("boss");
        await page.EvalAsync("() => $('play-all').click()");
        // The search is cleared meanwhile: the list playing is still the one it started with.
        await page.EvalAsync("() => { $('search').value = ''; state.query = ''; renderGrid(); document.activeElement && document.activeElement.blur(); }");
        await PressAsync(page, "n");
        Assert.Equal(PathOf("Boss fight"), await CurrentAsync(page));
        Assert.Equal("1 / 1", await page.Page.Locator("#seq-info").TextContentAsync());
    }

    [Fact]
    public async Task On_its_own_a_clip_that_ends_starts_again_from_the_start_mark()
    {
        await using var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.OpenClipAsync(LibraryPage.Clip(Stems[0]), LibraryPage.Meta(1));
        await page.EvalAsync(StubPlayer);
        await page.EvalAsync("""
            () => {
              window.__t = 0;
              Object.defineProperty(video, 'currentTime', { get: () => window.__t, set: v => { window.__t = v; }, configurable: true });
              moveHandle('start', 4);
              window.__t = 30;
            }
            """);
        await EndAsync(page);

        Assert.Equal(4, await page.EvalAsync<double>("() => window.__t"));
        Assert.Equal(1, await page.EvalAsync<int>("() => window.__plays"));
    }

    [Fact]
    public async Task Esc_goes_back_to_the_library_and_ends_Play_all()
    {
        await using var page = await ListAsync(edge);
        await page.EvalAsync("() => $('play-all').click()");
        await page.EvalAsync("() => document.activeElement && document.activeElement.blur()");
        // As if the window had only just opened on the clip: the clock held at its start, wherever this machine is.
        await page.Page.Clock.InstallAsync();
        await PressAsync(page, "Escape");

        Assert.Null(await CurrentAsync(page));
        Assert.True(await page.Page.Locator("#library").IsVisibleAsync());
        Assert.True(await page.EvalAsync<bool>("() => sequence === null"));

        await page.EvalAsync("() => $('nav-settings').click()");
        await PressAsync(page, "Escape");
        Assert.True(await page.Page.Locator("#library").IsVisibleAsync());
    }
}
