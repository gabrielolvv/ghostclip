namespace Ghostclip.Page.Tests;

// Acting on several clips at once from the bar under the grid. An action reaches only what is selected and on
// screen, and the Recycle Bin asks first.
public class SelectionTests(Edge edge) : IClassFixture<Edge>
{
    private static readonly string[] Stems = ["G_2026-11-16_10-00-15", "G_2026-11-16_10-00-10", "Boss fight", "G_2026-11-16_10-00-00"];

    private static string PathOf(string stem, string ext = "mp4") => $@"C:\V\G\{stem}.{ext}";

    private static async Task<LibraryPage> ListAsync(Edge edge, params object[] clips)
    {
        var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.SendAsync(new { type = "clips", clips = clips.Length > 0 ? clips : Stems.Select(s => LibraryPage.Clip(s)).ToArray() });
        return page;
    }

    private static Task PickAsync(LibraryPage page, int card, bool shift = false) =>
        page.Page.Locator("#grid .card .pick").Nth(card).ClickAsync(new() { Modifiers = shift ? [Microsoft.Playwright.KeyboardModifier.Shift] : [] });

    private static async Task<string?[]> PostedPathsAsync(LibraryPage page, string type) =>
        [.. (await page.PostedAsync(type)).SelectMany(m => m.GetProperty("paths").EnumerateArray().Select(p => p.GetString()))];

    private static Task ClickAsync(LibraryPage page, string id) => page.EvalAsync($"() => $('{id}').click()");

    // Past the time the question holds a second click back for.
    private static async Task SendToBinAsync(LibraryPage page)
    {
        await ClickAsync(page, "sel-bin");
        await Task.Delay(700, TestContext.Current.CancellationToken);
        await ClickAsync(page, "sel-bin");
    }

    [Fact]
    public async Task Shift_picks_every_card_between_as_they_are_on_screen()
    {
        await using var page = await ListAsync(edge);
        await PickAsync(page, 0);
        await PickAsync(page, 2, shift: true);
        await SendToBinAsync(page);

        Assert.Equal<string?[]>([.. Stems.Take(3).Select(s => PathOf(s))], await PostedPathsAsync(page, "deleteMany"));
    }

    [Fact]
    public async Task The_Recycle_Bin_asks_first_and_a_quick_second_click_sends_nothing()
    {
        await using var page = await ListAsync(edge);
        await PickAsync(page, 1);
        // A double click: the second lands on the question, under the pointer.
        await page.EvalAsync("() => { $('sel-bin').click(); $('sel-bin').click(); }");
        Assert.Empty(await page.PostedAsync("deleteMany"));
        Assert.Contains("Recycle Bin?", await page.Page.Locator("#selbar-text").TextContentAsync());

        await Task.Delay(700, TestContext.Current.CancellationToken);
        await ClickAsync(page, "sel-bin");
        Assert.Equal<string?[]>([PathOf(Stems[1])], await PostedPathsAsync(page, "deleteMany"));
    }

    [Fact]
    public async Task Keep_them_takes_the_question_back_and_sends_nothing()
    {
        await using var page = await ListAsync(edge);
        await PickAsync(page, 1);
        await ClickAsync(page, "sel-bin");
        await ClickAsync(page, "sel-cancel");
        await Task.Delay(700, TestContext.Current.CancellationToken);
        // Back to the bar as it was: the next click asks again.
        await ClickAsync(page, "sel-bin");

        Assert.Empty(await page.PostedAsync("deleteMany"));
        Assert.Equal(1, await page.EvalAsync<int>("() => selected.size"));
    }

    [Fact]
    public async Task A_search_leaves_selected_only_what_it_shows()
    {
        await using var page = await ListAsync(edge);
        await ClickAsync(page, "sel-all");
        Assert.Equal(4, await page.EvalAsync<int>("() => selected.size"));
        await page.Page.Locator("#search").FillAsync("boss");
        await SendToBinAsync(page);

        Assert.Equal<string?[]>([PathOf("Boss fight")], await PostedPathsAsync(page, "deleteMany"));
    }

    [Fact]
    public async Task A_list_that_changes_under_the_question_has_it_asked_again()
    {
        await using var page = await ListAsync(edge);
        await PickAsync(page, 1);
        await ClickAsync(page, "sel-bin");
        await page.SendAsync(new { type = "clips", clips = Stems.Skip(1).Select(s => LibraryPage.Clip(s)).ToArray() });
        await Task.Delay(700, TestContext.Current.CancellationToken);
        await ClickAsync(page, "sel-bin");

        Assert.Empty(await page.PostedAsync("deleteMany"));
        Assert.Contains("Recycle Bin?", await page.Page.Locator("#selbar-text").TextContentAsync());
    }

    [Fact]
    public async Task Join_is_offered_for_two_videos_or_more_and_not_with_a_picture()
    {
        var picture = LibraryPage.Clip("G_2026-11-16_10-00-20", image: true);
        await using var page = await ListAsync(edge, [picture, .. Stems.Select(s => LibraryPage.Clip(s))]);
        var join = page.Page.Locator("#sel-join");
        await PickAsync(page, 1);
        Assert.True(await join.IsHiddenAsync());
        await PickAsync(page, 3);
        Assert.True(await join.IsVisibleAsync());
        await PickAsync(page, 0);
        Assert.True(await join.IsHiddenAsync());

        await PickAsync(page, 0);
        await ClickAsync(page, "sel-join");
        Assert.Equal<string?[]>([PathOf(Stems[0]), PathOf(Stems[2])], await PostedPathsAsync(page, "joinClips"));
        Assert.Equal(0, await page.EvalAsync<int>("() => selected.size"));
    }

    [Fact]
    public async Task Favorites_are_added_to_a_mix_and_taken_off_when_all_are()
    {
        await using var page = await ListAsync(edge, LibraryPage.Clip(Stems[0], favorite: true), LibraryPage.Clip(Stems[1]), LibraryPage.Clip(Stems[2], favorite: true));
        await PickAsync(page, 0);
        await PickAsync(page, 1);
        Assert.Equal("Add to favorites", await page.Page.Locator("#sel-favorite").TextContentAsync());
        await ClickAsync(page, "sel-favorite");

        await PickAsync(page, 0);
        await PickAsync(page, 2);
        Assert.Equal("Remove from favorites", await page.Page.Locator("#sel-favorite").TextContentAsync());
        await ClickAsync(page, "sel-favorite");

        Assert.Equal([true, false], (await page.PostedAsync("favoriteMany")).Select(m => m.GetProperty("favorite").GetBoolean()));
    }

    [Fact]
    public async Task Change_game_needs_a_name_and_sends_it_without_spaces_around()
    {
        await using var page = await ListAsync(edge);
        await PickAsync(page, 0);
        await PickAsync(page, 3);
        await ClickAsync(page, "sel-game");
        var name = page.Page.Locator("#sel-game-name");
        await name.FillAsync("   ");
        await name.PressAsync("Enter");
        Assert.Empty(await page.PostedAsync("moveGame"));

        await name.FillAsync("  Elden Ring ");
        await name.PressAsync("Enter");
        var moved = (await page.PostedAsync("moveGame")).Single();
        Assert.Equal("Elden Ring", moved.GetProperty("name").GetString());
        Assert.Equal<string?[]>([PathOf(Stems[0]), PathOf(Stems[3])], await PostedPathsAsync(page, "moveGame"));
    }
}
