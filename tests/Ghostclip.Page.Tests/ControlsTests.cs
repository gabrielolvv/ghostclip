namespace Ghostclip.Page.Tests;

// The player's controls from the keyboard: marking the trim, moving its handles, seeking, speed and volume.
public class ControlsTests(Edge edge) : IClassFixture<Edge>
{
    private const string Stem = "G_2026-11-16_10-00-00";

    // A 30 s clip at 60 fps with a keyframe every 2 s. No file plays here: the video's time is a value the page sets
    // and reads, as it would on a loaded clip.
    private static async Task<LibraryPage> OpenAsync(Edge edge)
    {
        var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.OpenClipAsync(LibraryPage.Clip(Stem), LibraryPage.Meta(1));
        await page.EvalAsync("""
            () => {
              window.__t = 0;
              window.__paused = false;
              Object.defineProperty(video, 'currentTime', { get: () => window.__t, set: v => { window.__t = v; }, configurable: true });
              Object.defineProperty(video, 'paused', { get: () => window.__paused, configurable: true });
              video.pause = () => { window.__paused = true; };
              document.activeElement && document.activeElement.blur();
            }
            """);
        return page;
    }

    private static Task AtAsync(LibraryPage page, double t) => page.EvalAsync("t => { window.__t = t; }", t);

    private static Task<double> TimeAsync(LibraryPage page) => page.EvalAsync<double>("() => window.__t");

    private static Task<double[]> MarksAsync(LibraryPage page) => page.EvalAsync<double[]>("() => [state.start, state.end]");

    private static Task PressAsync(LibraryPage page, string key) => page.Page.Keyboard.PressAsync(key);

    [Fact]
    public async Task I_and_O_mark_the_trim_where_the_video_is_the_start_at_the_keyframe_before()
    {
        await using var page = await OpenAsync(edge);
        Assert.Equal<double[]>([0.0, 30], await MarksAsync(page));
        await AtAsync(page, 5.3);
        await PressAsync(page, "i");
        await AtAsync(page, 12.7);
        await PressAsync(page, "o");

        Assert.Equal<double[]>([4.0, 12.7], await MarksAsync(page));
        Assert.Equal(5.3, await page.EvalAsync<double>("() => state.startAsked"), 3);
    }

    [Fact]
    public async Task The_end_never_comes_before_the_start()
    {
        await using var page = await OpenAsync(edge);
        await AtAsync(page, 10);
        await PressAsync(page, "i");
        await AtAsync(page, 3);
        await PressAsync(page, "o");

        // Half a second at least.
        Assert.Equal<double[]>([10.0, 10.5], await MarksAsync(page));
    }

    [Fact]
    public async Task With_a_handle_in_focus_the_arrows_move_it_the_start_keyframe_to_keyframe_and_the_end_a_second()
    {
        await using var page = await OpenAsync(edge);
        await page.Page.Locator("#h-start").FocusAsync();
        await PressAsync(page, "ArrowRight");
        await PressAsync(page, "ArrowRight");
        await PressAsync(page, "ArrowLeft");
        await page.Page.Locator("#h-end").FocusAsync();
        await PressAsync(page, "ArrowLeft");
        await PressAsync(page, "ArrowLeft");
        await PressAsync(page, "ArrowRight");

        Assert.Equal<double[]>([2.0, 29], await MarksAsync(page));
        // The arrows were the handles', not the video's.
        Assert.Equal(0, await TimeAsync(page));
    }

    [Fact]
    public async Task The_arrows_seek_5_seconds_or_1_with_Shift_and_comma_and_period_a_frame_paused()
    {
        await using var page = await OpenAsync(edge);
        await AtAsync(page, 10);
        await PressAsync(page, "ArrowRight");
        Assert.Equal(15, await TimeAsync(page));
        await PressAsync(page, "Shift+ArrowLeft");
        Assert.Equal(14, await TimeAsync(page));
        await PressAsync(page, "Period");
        Assert.Equal(14 + 1.0 / 60, await TimeAsync(page), 6);
        Assert.True(await page.EvalAsync<bool>("() => window.__paused"));

        // Not past either end.
        await AtAsync(page, 28);
        await PressAsync(page, "ArrowRight");
        Assert.Equal(30, await TimeAsync(page));
        await AtAsync(page, 2);
        await PressAsync(page, "ArrowLeft");
        Assert.Equal(0, await TimeAsync(page));
    }

    [Fact]
    public async Task The_speed_keys_stop_at_the_ends_the_button_goes_round_and_a_new_clip_starts_at_1x()
    {
        await using var page = await OpenAsync(edge);
        var speed = page.Page.Locator("#speed");
        for (var i = 0; i < 5; i++) await PressAsync(page, ">");
        Assert.Equal("4x", await speed.TextContentAsync());
        Assert.Equal(4, await page.EvalAsync<double>("() => video.playbackRate"));
        for (var i = 0; i < 6; i++) await PressAsync(page, "<");
        Assert.Equal("0.25x", await speed.TextContentAsync());
        Assert.True(await speed.EvaluateAsync<bool>("b => b.classList.contains('changed')"));

        await page.EvalAsync("() => { setSpeed(4); $('speed').click(); }");
        Assert.Equal("0.25x", await speed.TextContentAsync());

        await page.EvalAsync("() => openClip(state.current.path)");
        Assert.Equal("1x", await speed.TextContentAsync());
        Assert.False(await speed.EvaluateAsync<bool>("b => b.classList.contains('changed')"));
    }

    [Fact]
    public async Task Volume_and_mute_are_remembered_and_turning_the_volume_up_unmutes()
    {
        await using var page = await OpenAsync(edge);
        await page.Page.Locator("#volume").FillAsync("40");
        // Let go of with the mouse, the slider gives the keys back to the player.
        await page.Page.Locator("#volume").DispatchEventAsync("pointerup");
        await PressAsync(page, "m");
        Assert.True(await page.EvalAsync<bool>("() => video.muted"));
        Assert.Equal("true", await page.Page.Locator("#mute").GetAttributeAsync("aria-pressed"));

        await page.Page.ReloadAsync();
        Assert.Equal("40", await page.Page.Locator("#volume").InputValueAsync());
        Assert.True(await page.EvalAsync<bool>("() => video.muted"));
        Assert.Equal(0.4, await page.EvalAsync<double>("() => video.volume"), 3);

        // The player is closed after the reload: the slider moved as its input event says.
        await page.EvalAsync("() => { $('volume').value = 60; $('volume').dispatchEvent(new Event('input')); }");
        Assert.False(await page.EvalAsync<bool>("() => video.muted"));
    }
}
