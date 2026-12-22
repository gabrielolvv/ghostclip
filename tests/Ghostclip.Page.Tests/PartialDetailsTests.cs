namespace Ghostclip.Page.Tests;

// A clip's details come in two goes when they aren't known yet: enough to trim it, and then its waveform, which can
// take minutes for a long session on a hard disk.
public class PartialDetailsTests(Edge edge)
{
    private static string PathOf(string stem) => $@"C:\V\G\{stem}.mp4";

    private static object Details(double duration, double[] peaks) => new
    {
        duration, height = 1080, fps = 60, audioTracks = 2, videoCodec = "h264", keyframes = new[] { 0.0, 2, 4, 6, 8 }, peaks,
        loudMoments = peaks.Length > 0 ? new[] { 7.0 } : Array.Empty<double>(), audioTitles = new[] { "Game", "Microphone" },
    };

    private static Task SendAsync(LibraryPage page, string stem, double duration, bool partial) => page.SendAsync(new
    {
        type = "meta", path = PathOf(stem), partial = partial ? true : (bool?)null, meta = Details(duration, partial ? [] : [0.2, 0.9, 0.4]),
    });

    // Whether anything is drawn where the waveform goes.
    private static Task<bool> WaveAsync(LibraryPage page) => page.EvalAsync<bool>(
        "() => canvas.getContext('2d').getImageData(0, 0, canvas.width, canvas.height).data.some(v => v !== 0)");

    [Fact]
    public async Task A_clip_can_be_trimmed_before_its_waveform_comes_and_the_marks_stay_when_it_does()
    {
        await using var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.SendAsync(new { type = "clips", clips = new[] { LibraryPage.Clip("a") } });
        await page.EvalAsync("p => openClip(p)", PathOf("a"));
        await SendAsync(page, "a", 10, partial: true);
        Assert.False(await WaveAsync(page));

        await page.EvalAsync("() => { moveHandle('start', 4.5); moveHandle('end', 9); }");
        await SendAsync(page, "a", 10, partial: false);
        Assert.True(await WaveAsync(page));
        Assert.Equal(1, await page.Page.Locator(".bookmark.loud").CountAsync());

        await page.EvalAsync("() => $('a-trim').click()");
        var trim = (await page.PostedAsync("trim")).Single();
        Assert.Equal((4.0, 9.0), (trim.GetProperty("start").GetDouble(), trim.GetProperty("end").GetDouble()));
        // The other tracks were asked for with the first answer, and only once.
        Assert.Single(await page.PostedAsync("tracks"));
    }

    [Fact]
    public async Task Sorting_by_length_counts_both_goes_as_one_answer()
    {
        await using var page = await LibraryPage.OpenAsync(edge.Browser);
        // Asked for by the sort alone, two at a time: the cards on screen ask for theirs too, so these stay off it.
        await page.EvalAsync("() => { observer.observe = () => {}; }");
        await page.SendAsync(new { type = "clips", clips = "abcdef".Select(c => LibraryPage.Clip(c.ToString())).ToArray() });
        await page.EvalAsync("() => { state.sort = 'longest'; askNextLengths(); }");
        Assert.Equal(2, (await page.PostedAsync("meta")).Count);

        await SendAsync(page, "a", 10, partial: true);
        Assert.Equal(2, (await page.PostedAsync("meta")).Count);
        await SendAsync(page, "a", 10, partial: false);
        Assert.Equal(3, (await page.PostedAsync("meta")).Count);
    }

    [Fact]
    public async Task A_delete_that_fails_asks_again_for_a_waveform_it_stopped_and_not_for_one_it_has()
    {
        await using var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.SendAsync(new { type = "clips", clips = new[] { LibraryPage.Clip("a") } });
        await page.EvalAsync("p => openClip(p)", PathOf("a"));
        await SendAsync(page, "a", 10, partial: true);
        await page.ClearPostedAsync();
        await page.SendAsync(new { type = "error", op = "delete", path = PathOf("a"), message = "Kept the clip." });
        Assert.Single(await page.PostedAsync("meta"));

        await SendAsync(page, "a", 10, partial: false);
        await page.ClearPostedAsync();
        await page.SendAsync(new { type = "error", op = "delete", path = PathOf("a"), message = "Kept the clip." });
        Assert.Empty(await page.PostedAsync("meta"));
    }
}
