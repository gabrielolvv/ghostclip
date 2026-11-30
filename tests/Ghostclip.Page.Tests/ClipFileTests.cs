namespace Ghostclip.Page.Tests;

// Renaming, deleting and tagging the clip open in the player. Windows can't rename or delete a file that's open, so
// the player lets go of it first, and only when the app is really asked.
public class ClipFileTests(Edge edge) : IClassFixture<Edge>
{
    private const string Stem = "G_2026-11-16_10-00-00";
    private const string Path = @"C:\V\G\" + Stem + ".mp4";

    private static async Task<LibraryPage> OpenAsync(Edge edge)
    {
        var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.OpenClipAsync(LibraryPage.Clip(Stem), LibraryPage.Meta(1));
        await page.ClearPostedAsync();
        return page;
    }

    private static Task<bool> HoldsFileAsync(LibraryPage page) => page.EvalAsync<bool>("() => video.hasAttribute('src')");

    private static Task ClickAsync(LibraryPage page, string id) => page.EvalAsync($"() => $('{id}').click()");

    [Fact]
    public async Task Rename_offers_the_name_without_its_extension_and_sends_the_new_one_after_letting_go()
    {
        await using var page = await OpenAsync(edge);
        await ClickAsync(page, "a-rename");
        var name = page.Page.Locator("#rename-name");
        Assert.Equal(Stem, await name.InputValueAsync());
        Assert.Equal(".mp4", await page.Page.Locator("#rename-ext").TextContentAsync());
        // All of it selected: typing replaces it.
        Assert.Equal(Stem.Length, await page.EvalAsync<int>("() => $('rename-name').selectionEnd - $('rename-name').selectionStart"));

        await name.FillAsync("  Boss fight ");
        await name.PressAsync("Enter");
        var sent = (await page.PostedAsync("rename")).Single();
        Assert.Equal(Path, sent.GetProperty("path").GetString());
        Assert.Equal("Boss fight", sent.GetProperty("name").GetString());
        Assert.False(await HoldsFileAsync(page));
    }

    [Fact]
    public async Task Rename_to_the_same_name_or_to_nothing_asks_nothing_and_keeps_playing()
    {
        await using var page = await OpenAsync(edge);
        var name = page.Page.Locator("#rename-name");
        foreach (var typed in new[] { Stem, "   " })
        {
            await ClickAsync(page, "a-rename");
            await name.FillAsync(typed);
            await name.PressAsync("Enter");
            Assert.True(await page.Page.Locator("#rename").IsHiddenAsync());
        }
        await ClickAsync(page, "a-rename");
        await name.FillAsync("Boss fight");
        await name.PressAsync("Escape");
        Assert.True(await page.Page.Locator("#rename").IsHiddenAsync());

        Assert.Empty(await page.PostedAsync("rename"));
        Assert.True(await HoldsFileAsync(page));
    }

    [Fact]
    public async Task F2_on_a_card_opens_it_with_its_name_to_change()
    {
        await using var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.SendAsync(new { type = "clips", clips = new[] { LibraryPage.Clip(Stem) } });
        await page.EvalAsync("() => document.querySelector('.card').focus()");
        await page.Page.Keyboard.PressAsync("F2");

        Assert.Equal(Path, await page.EvalAsync<string>("() => state.current.path"));
        Assert.True(await page.Page.Locator("#rename-name").IsVisibleAsync());
        Assert.Equal("rename-name", await page.EvalAsync<string>("() => document.activeElement.id"));
    }

    [Fact]
    public async Task Delete_asks_first_and_Cancel_keeps_the_clip_playing()
    {
        await using var page = await OpenAsync(edge);
        await ClickAsync(page, "a-delete");
        Assert.True(await page.Page.Locator("#confirm").IsVisibleAsync());
        Assert.Empty(await page.PostedAsync("delete"));

        await ClickAsync(page, "c-no");
        Assert.True(await page.Page.Locator("#confirm").IsHiddenAsync());
        Assert.Empty(await page.PostedAsync("delete"));
        Assert.True(await HoldsFileAsync(page));

        await ClickAsync(page, "a-delete");
        await ClickAsync(page, "c-yes");
        Assert.Equal([Path], (await page.PostedAsync("delete")).Select(m => m.GetProperty("path").GetString()));
        Assert.False(await HoldsFileAsync(page));
    }

    [Fact]
    public async Task Rename_and_delete_never_ask_at_once()
    {
        await using var page = await OpenAsync(edge);
        await ClickAsync(page, "a-rename");
        await ClickAsync(page, "a-delete");
        Assert.True(await page.Page.Locator("#rename").IsHiddenAsync());
        await ClickAsync(page, "a-rename");
        Assert.True(await page.Page.Locator("#confirm").IsHiddenAsync());
    }

    [Fact]
    public async Task Tags_are_sent_on_Enter_and_a_list_coming_meanwhile_leaves_what_is_typed()
    {
        await using var page = await OpenAsync(edge);
        var tags = page.Page.Locator("#tags");
        await tags.FillAsync("clutch, ranked");
        // The list comes again while the field is in use: what's typed is newer.
        await page.SendAsync(new { type = "clips", clips = new[] { LibraryPage.Clip(Stem) } });
        Assert.Equal("clutch, ranked", await tags.InputValueAsync());

        await tags.PressAsync("Enter");
        var sent = (await page.PostedAsync("tags")).Single();
        // The app trims each one.
        Assert.Equal(["clutch", "ranked"], sent.GetProperty("tags").EnumerateArray().Select(t => t.GetString()!.Trim()));
        Assert.False(await page.EvalAsync<bool>("() => document.activeElement === $('tags')"));
    }
}
