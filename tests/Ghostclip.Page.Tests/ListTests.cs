namespace Ghostclip.Page.Tests;

// The list comes again whenever the clips folder changes. What's open in the player follows it: a clip renamed,
// replaced, deleted or just saved.
public class ListTests(Edge edge) : IClassFixture<Edge>
{
    private const string First = "G_2026-11-16_10-00-00";
    private const string Second = "G_2026-11-16_10-00-05";

    private static string PathOf(string stem) => $@"C:\V\G\{stem}.mp4";

    private static Task<string?> CurrentAsync(LibraryPage page) =>
        page.EvalAsync<string?>("() => state.current && state.current.path");

    private static Task<bool> PlayerShownAsync(LibraryPage page) => page.EvalAsync<bool>("() => !$('clip').hidden");

    [Fact]
    public async Task A_copy_saved_from_the_player_opens_once_the_list_has_it()
    {
        await using var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.OpenClipAsync(LibraryPage.Clip(First), LibraryPage.Meta(1));
        await page.ClearPostedAsync();
        // Not listed yet, and named with other capitals than the list will use.
        var output = PathOf("G_2026-11-16_10-00-00_TRIM");
        await page.SendAsync(new { type = "done", op = "trim", path = PathOf(First), output });

        await page.EvalAsync("() => $('toast-show').click()");
        Assert.Single(await page.PostedAsync("list"));
        Assert.Equal(PathOf(First), await CurrentAsync(page));

        await page.SendAsync(new { type = "clips", clips = new[] { LibraryPage.Clip(First), LibraryPage.Clip("G_2026-11-16_10-00-00_trim", derived: true) } });
        Assert.Equal(PathOf("G_2026-11-16_10-00-00_trim"), await CurrentAsync(page));
    }

    [Fact]
    public async Task A_clip_renamed_while_open_opens_again_under_its_new_name()
    {
        await using var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.OpenClipAsync(LibraryPage.Clip(First), LibraryPage.Meta(1));
        var renamed = PathOf("Boss fight");
        await page.SendAsync(new { type = "done", op = "rename", path = PathOf(First), output = renamed });
        await page.SendAsync(new { type = "clips", clips = new[] { LibraryPage.Clip("Boss fight") } });

        Assert.Equal(renamed, await CurrentAsync(page));
        Assert.True(await PlayerShownAsync(page));
    }

    [Fact]
    public async Task A_clip_deleted_while_open_goes_back_to_the_library()
    {
        await using var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.OpenClipAsync(LibraryPage.Clip(First), LibraryPage.Meta(1), LibraryPage.Clip(Second));
        await page.SendAsync(new { type = "done", op = "delete", path = PathOf(First) });

        Assert.Null(await CurrentAsync(page));
        Assert.False(await PlayerShownAsync(page));
    }

    [Fact]
    public async Task A_clip_gone_from_the_folder_closes_the_player()
    {
        await using var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.OpenClipAsync(LibraryPage.Clip(First), LibraryPage.Meta(1), LibraryPage.Clip(Second));
        // Deleted in Explorer, say: only the list says so.
        await page.SendAsync(new { type = "clips", clips = new[] { LibraryPage.Clip(Second) } });

        Assert.Null(await CurrentAsync(page));
        Assert.False(await PlayerShownAsync(page));
    }

    [Fact]
    public async Task A_clip_replaced_under_its_name_is_read_again_and_one_left_as_it_was_is_not()
    {
        await using var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.OpenClipAsync(LibraryPage.Clip(First), LibraryPage.Meta(1));
        await page.ClearPostedAsync();

        await page.SendAsync(new { type = "clips", clips = new[] { LibraryPage.Clip(First) } });
        Assert.Empty(await page.PostedAsync("meta"));

        await page.SendAsync(new { type = "clips", clips = new[] { LibraryPage.Clip(First, version: "2") } });
        Assert.Equal([PathOf(First)], (await page.PostedAsync("meta")).Select(m => m.GetProperty("path").GetString()));
        Assert.Equal(PathOf(First), await CurrentAsync(page));
        // And the player loads the new file, not the one the browser kept.
        Assert.EndsWith("?v=2", await page.EvalAsync<string>("() => video.getAttribute('src')"));
    }

    [Fact]
    public async Task A_star_the_app_could_not_keep_goes_back_to_how_it_is()
    {
        await using var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.OpenClipAsync(LibraryPage.Clip(First), LibraryPage.Meta(1));
        await page.EvalAsync("() => $('a-favorite').click()");
        Assert.Equal("true", await page.Page.Locator("#a-favorite").GetAttributeAsync("aria-pressed"));
        await page.ClearPostedAsync();

        await page.SendAsync(new { type = "error", op = "favorite", path = PathOf(First), message = "Can't save favorites." });
        Assert.Single(await page.PostedAsync("list"));
        await page.SendAsync(new { type = "clips", clips = new[] { LibraryPage.Clip(First) } });
        Assert.Equal("false", await page.Page.Locator("#a-favorite").GetAttributeAsync("aria-pressed"));
    }
}
