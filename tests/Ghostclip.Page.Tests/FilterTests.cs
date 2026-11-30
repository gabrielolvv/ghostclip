namespace Ghostclip.Page.Tests;

// What the grid shows and in what order: the search, the filters above it, the games on the side and the sort.
public class FilterTests(Edge edge) : IClassFixture<Edge>
{
    private static object Clip(string stem, string game = "G", string saved = "2026-11-16T10:00:00", long bytes = 1000000,
        string[]? tags = null, bool image = false, bool favorite = false) => new
    {
        path = $@"C:\V\{game}\{stem}.{(image ? "jpg" : "mp4")}",
        url = $"https://clips.ghostclip/{game}/{stem}.mp4",
        game,
        saved,
        bytes,
        derived = false,
        version = "1",
        image,
        favorite,
        tags = tags ?? [],
    };

    private static async Task<LibraryPage> ListAsync(Edge edge, params object[] clips)
    {
        var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.SendAsync(new { type = "clips", clips });
        return page;
    }

    // The cards on screen, by file name, in their order.
    private static Task<string[]> ShownAsync(LibraryPage page) =>
        page.EvalAsync<string[]>("() => [...document.querySelectorAll('#grid .card')].map(c => c.dataset.path.split('\\\\').pop().replace(/\\.\\w+$/, ''))");

    private static Task SendMetaAsync(LibraryPage page, string game, string stem, double duration) =>
        page.SendAsync(new { type = "meta", path = $@"C:\V\{game}\{stem}.mp4", meta = LibraryPage.Meta(1, duration) });

    [Fact]
    public async Task Search_finds_a_game_a_name_or_a_tag_whatever_the_case()
    {
        await using var page = await ListAsync(edge,
            Clip("Boss fight"), Clip("a", game: "Elden Ring"), Clip("b", tags: ["Clutch"]), Clip("c"));
        var search = page.Page.Locator("#search");

        await search.FillAsync("BOSS");
        Assert.Equal(["Boss fight"], await ShownAsync(page));
        await search.FillAsync("elden");
        Assert.Equal(["a"], await ShownAsync(page));
        await search.FillAsync("clu");
        Assert.Equal(["b"], await ShownAsync(page));
        await search.FillAsync("  ");
        Assert.Equal(4, (await ShownAsync(page)).Length);
    }

    [Fact]
    public async Task Last_7_days_goes_back_to_the_start_of_the_seventh_day_and_today_to_midnight()
    {
        await using var page = await ListAsync(edge,
            Clip("today", saved: "2026-11-16T00:10:00"), Clip("yesterday", saved: "2026-11-15T23:59:00"),
            Clip("seventh", saved: "2026-11-10T00:30:00"), Clip("eighth", saved: "2026-11-09T23:30:00"));
        // Later in the day than the clip a week ago: it doesn't go as the hours pass.
        await page.Page.Clock.SetFixedTimeAsync("2026-11-16T15:00:00");
        var since = page.Page.Locator("#since");

        await since.SelectOptionAsync("7");
        Assert.Equal(["today", "yesterday", "seventh"], await ShownAsync(page));
        await since.SelectOptionAsync("today");
        Assert.Equal(["today"], await ShownAsync(page));
        await since.SelectOptionAsync("all");
        Assert.Equal(4, (await ShownAsync(page)).Length);
    }

    [Fact]
    public async Task Videos_only_and_images_only_show_what_they_say()
    {
        await using var page = await ListAsync(edge, Clip("v1"), Clip("p1", image: true), Clip("v2"));
        var kind = page.Page.Locator("#kind");

        await kind.SelectOptionAsync("images");
        Assert.Equal(["p1"], await ShownAsync(page));
        await kind.SelectOptionAsync("videos");
        Assert.Equal(["v1", "v2"], await ShownAsync(page));
    }

    [Fact]
    public async Task A_game_on_the_side_shows_its_clips_and_one_gone_from_the_list_goes_back_to_all()
    {
        await using var page = await ListAsync(edge, Clip("a", game: "Elden Ring"), Clip("b", game: "Hades"), Clip("c", game: "Hades", favorite: true));
        var games = page.Page.Locator("#games .game");
        // All clips, favorites, then the games by how many clips each has.
        Assert.Equal(["All clips", "★ Favorites", "Hades", "Elden Ring"], await games.Locator(".name").AllTextContentsAsync());

        await games.Nth(3).ClickAsync();
        Assert.Equal(["a"], await ShownAsync(page));
        await games.Nth(1).ClickAsync();
        Assert.Equal(["c"], await ShownAsync(page));

        await games.Nth(3).ClickAsync();
        await page.SendAsync(new { type = "clips", clips = new[] { Clip("b", game: "Hades"), Clip("c", game: "Hades") } });
        Assert.Equal(["b", "c"], await ShownAsync(page));
        Assert.Equal("All clips", await page.Page.Locator("#games .game.on .name").TextContentAsync());
    }

    [Fact]
    public async Task Largest_and_oldest_sort_and_newest_keeps_the_lists_order()
    {
        await using var page = await ListAsync(edge,
            Clip("new", saved: "2026-11-16T12:00:00", bytes: 2_000_000), Clip("mid", saved: "2026-11-15T12:00:00", bytes: 9_000_000),
            Clip("old", saved: "2026-11-14T12:00:00", bytes: 5_000_000));
        var sort = page.Page.Locator("#sort");

        Assert.Equal(["new", "mid", "old"], await ShownAsync(page));
        await sort.SelectOptionAsync("largest");
        Assert.Equal(["mid", "old", "new"], await ShownAsync(page));
        await sort.SelectOptionAsync("oldest");
        Assert.Equal(["old", "mid", "new"], await ShownAsync(page));
    }

    [Fact]
    public async Task Longest_puts_a_clip_whose_length_isnt_known_yet_last_and_moves_it_when_it_comes()
    {
        await using var page = await ListAsync(edge, Clip("a"), Clip("b"), Clip("c"));
        await SendMetaAsync(page, "G", "a", 10);
        await SendMetaAsync(page, "G", "c", 30);
        await page.Page.Locator("#sort").SelectOptionAsync("longest");
        Assert.Equal(["c", "a", "b"], await ShownAsync(page));

        await SendMetaAsync(page, "G", "b", 20);
        // Moved a little later, all at once rather than with every answer.
        await page.Page.WaitForFunctionAsync(
            "() => [...document.querySelectorAll('#grid .card')].map(c => c.dataset.path.slice(-5)).join() === 'c.mp4,b.mp4,a.mp4'");
    }

    [Fact]
    public async Task The_sort_is_remembered_and_the_filters_are_not()
    {
        await using var page = await ListAsync(edge, Clip("a"));
        await page.Page.Locator("#sort").SelectOptionAsync("largest");
        await page.Page.Locator("#kind").SelectOptionAsync("images");
        await page.Page.ReloadAsync();

        // A filter kept would hide a clip just saved the next time the library opens.
        Assert.Equal("largest", await page.EvalAsync<string>("() => state.sort"));
        Assert.Equal("largest", await page.Page.Locator("#sort").InputValueAsync());
        Assert.Equal("all", await page.Page.Locator("#kind").InputValueAsync());
    }
}
