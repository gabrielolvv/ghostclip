namespace Ghostclip.Page.Tests;

// The library page's player, as the app drives it: clips and details come in as messages, and what the page asks
// for goes out as messages.
public class PlayerTests(Edge edge) : IClassFixture<Edge>
{
    private static readonly object TwoTracks = LibraryPage.Clip("G_2026-11-16_10-00-00");

    [Fact]
    public async Task Copies_are_called_what_they_are_on_their_cards()
    {
        await using var page = await LibraryPage.OpenAsync(edge.Browser);
        var stems = new[] { "muted", "cut", "fast", "slow_2", "trim", "discord", "trim_joined" };
        await page.SendAsync(new { type = "clips", clips = stems.Select(s => LibraryPage.Clip("G_2026-11-16_10-00-00_" + s, derived: true)).ToArray() });

        var tags = await page.EvalAsync<string[]>("() => [...document.querySelectorAll('.card')].map(c => fileName(c.dataset.path).replace('G_2026-11-16_10-00-00_', '') + '=' + (c.querySelector('.tag')?.textContent || ''))");
        Assert.Equal(
            ["cut.mp4=CUT OUT", "discord.mp4=DISCORD", "fast.mp4=FAST", "muted.mp4=MUTED", "slow_2.mp4=SLOW", "trim.mp4=TRIM", "trim_joined.mp4=JOINED"],
            tags.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Mute_starts_where_the_start_was_put_and_a_trim_or_cut_out_at_the_keyframe_before()
    {
        await using var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.OpenClipAsync(TwoTracks, LibraryPage.Meta(2));
        await page.EvalAsync("() => { moveHandle('start', 15.6); moveHandle('end', 17); }");
        await page.EvalAsync("() => { $('a-mute').click(); $('a-cut').click(); $('a-trim').click(); }");

        Assert.Equal(15.6, (await page.PostedAsync("mute")).Single().GetProperty("start").GetDouble(), 3);
        Assert.Equal(14, (await page.PostedAsync("cutOut")).Single().GetProperty("start").GetDouble(), 3);
        Assert.Equal(14, (await page.PostedAsync("trim")).Single().GetProperty("start").GetDouble(), 3);
        Assert.Equal(17, (await page.PostedAsync("mute")).Single().GetProperty("end").GetDouble(), 3);
    }

    [Fact]
    public async Task Speed_up_goes_at_the_players_speed_when_faster_and_twice_otherwise()
    {
        await using var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.OpenClipAsync(TwoTracks, LibraryPage.Meta(2));

        await page.EvalAsync("() => setSpeed(4)");
        Assert.Equal("4x", await page.EvalAsync<string>("() => $('fast-speed').textContent"));
        await page.EvalAsync("() => $('a-fast').click()");
        await page.SendAsync(new { type = "done", op = "fast", path = @"C:\V\G\G_2026-11-16_10-00-00.mp4", output = "x" });
        await page.EvalAsync("() => setSpeed(0.5)");
        Assert.Equal("2x", await page.EvalAsync<string>("() => $('fast-speed').textContent"));
        await page.EvalAsync("() => $('a-fast').click()");

        Assert.Equal([4.0, 2.0], (await page.PostedAsync("fast")).Select(m => m.GetProperty("speed").GetDouble()));
    }

    [Fact]
    public async Task A_busy_copy_is_asked_for_once_and_its_button_comes_back_after_an_error()
    {
        await using var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.OpenClipAsync(TwoTracks, LibraryPage.Meta(2));

        await page.EvalAsync("() => { $('a-mute').click(); $('a-mute').click(); }");
        Assert.Single(await page.PostedAsync("mute"));
        Assert.True(await page.EvalAsync<bool>("() => $('a-mute').classList.contains('busy')"));
        await page.SendAsync(new { type = "error", op = "mute", message = "Mark the part to mute first." });
        Assert.False(await page.EvalAsync<bool>("() => $('a-mute').classList.contains('busy')"));
    }

    [Fact]
    public async Task Mute_part_is_offered_only_for_a_clip_with_sound()
    {
        await using var page = await LibraryPage.OpenAsync(edge.Browser);
        var silent = LibraryPage.Clip("G_2026-11-16_10-00-05");
        await page.OpenClipAsync(silent, LibraryPage.Meta(0), TwoTracks);
        Assert.True(await page.EvalAsync<bool>("() => $('a-mute').hidden"));

        await page.EvalAsync("p => openClip(p)", @"C:\V\G\G_2026-11-16_10-00-00.mp4");
        await page.SendAsync(new { type = "meta", path = @"C:\V\G\G_2026-11-16_10-00-00.mp4", meta = LibraryPage.Meta(2) });
        Assert.False(await page.EvalAsync<bool>("() => $('a-mute').hidden"));
    }
}
