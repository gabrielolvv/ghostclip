namespace Ghostclip.Page.Tests;

// The player hears a clip's other tracks from files the app takes out of it: when it asks for them, and when it tells
// the app to stop, as taking them out holds the clip open.
public class PlayerTracksTests(Edge edge) : IClassFixture<Edge>
{
    private const string Path = @"C:\V\G\G_2026-11-16_10-00-00.mp4";
    private static readonly object Clip = LibraryPage.Clip("G_2026-11-16_10-00-00");

    [Fact]
    public async Task A_clip_with_two_tracks_asks_for_them_once()
    {
        await using var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.OpenClipAsync(Clip, LibraryPage.Meta(2));
        // Its details again, as when the list changes.
        await page.SendAsync(new { type = "meta", path = Path, meta = LibraryPage.Meta(2) });

        Assert.Equal([Path], (await page.PostedAsync("tracks")).Select(m => m.GetProperty("path").GetString()));
    }

    [Fact]
    public async Task A_clip_with_one_track_asks_for_none()
    {
        await using var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.OpenClipAsync(Clip, LibraryPage.Meta(1));
        Assert.Empty(await page.PostedAsync("tracks"));
    }

    [Fact]
    public async Task Leaving_before_the_tracks_come_tells_the_app_to_stop_and_after_they_came_does_not()
    {
        await using var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.OpenClipAsync(Clip, LibraryPage.Meta(2));
        await page.EvalAsync("() => closeClip()");
        Assert.Equal([Path], (await page.PostedAsync("tracksStop")).Select(m => m.GetProperty("path").GetString()));

        await page.ClearPostedAsync();
        await page.OpenClipAsync(Clip, LibraryPage.Meta(2));
        await page.SendAsync(new { type = "tracks", path = Path, trackUrls = new[] { "https://cache.ghostclip/k.track1.mp4" } });
        Assert.Equal(1, await page.EvalAsync<int>("() => extraAudio.length"));
        await page.EvalAsync("() => closeClip()");
        Assert.Empty(await page.PostedAsync("tracksStop"));
        Assert.Equal(0, await page.EvalAsync<int>("() => extraAudio.length"));
    }

    [Fact]
    public async Task A_delete_that_fails_asks_for_the_tracks_again()
    {
        await using var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.OpenClipAsync(Clip, LibraryPage.Meta(2));
        await page.SendAsync(new { type = "tracks", path = Path, trackUrls = new[] { "https://cache.ghostclip/k.track1.mp4" } });
        await page.ClearPostedAsync();

        // The page lets go of the file before deleting it, then hears the delete failed.
        await page.EvalAsync("() => releaseVideo()");
        await page.SendAsync(new { type = "error", op = "delete", path = Path, message = "Kept the clip." });

        Assert.Single(await page.PostedAsync("tracks"));
    }

    [Fact]
    public async Task An_answer_for_a_clip_left_is_ignored()
    {
        await using var page = await LibraryPage.OpenAsync(edge.Browser);
        var other = LibraryPage.Clip("G_2026-11-16_10-00-05");
        await page.OpenClipAsync(Clip, LibraryPage.Meta(2), other);
        await page.EvalAsync("p => openClip(p)", @"C:\V\G\G_2026-11-16_10-00-05.mp4");
        await page.SendAsync(new { type = "tracks", path = Path, trackUrls = new[] { "https://cache.ghostclip/k.track1.mp4" } });

        Assert.Equal(0, await page.EvalAsync<int>("() => extraAudio.length"));
    }

    [Fact]
    public async Task Each_track_plays_at_the_players_volume_times_its_own_and_not_when_off()
    {
        await using var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.OpenClipAsync(Clip, LibraryPage.Meta(2));
        await page.SendAsync(new { type = "tracks", path = Path, trackUrls = new[] { "https://cache.ghostclip/k.track1.mp4" } });

        await page.EvalAsync("() => setVolume(50, false)");
        await page.EvalAsync("""
            () => {
              const sliders = document.querySelectorAll('#track-list input[type=range]');
              sliders[1].value = '40'; sliders[1].dispatchEvent(new Event('input'));
              sliders[0].value = '60'; sliders[0].dispatchEvent(new Event('input'));
            }
            """);
        Assert.Equal(0.2, await page.EvalAsync<double>("() => extraAudio[0].volume"), 3);
        Assert.Equal(0.3, await page.EvalAsync<double>("() => video.volume"), 3);

        await page.EvalAsync("() => document.querySelectorAll('#track-list > .track > button.act:not(.denoise)')[1].click()");
        Assert.Equal(0, await page.EvalAsync<double>("() => extraAudio[0].volume"), 3);
        await page.EvalAsync("() => setMuted(true, false)");
        Assert.True(await page.EvalAsync<bool>("() => extraAudio[0].muted"));
    }
}
