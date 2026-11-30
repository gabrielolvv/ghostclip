namespace Ghostclip.Page.Tests;

// A card in the grid, acted on without opening it: its menu from the right button, and its keys.
public class CardTests(Edge edge) : IClassFixture<Edge>
{
    private static readonly string[] Stems = ["G_2026-11-16_10-00-10", "G_2026-11-16_10-00-05", "G_2026-11-16_10-00-00"];

    private static string PathOf(string stem) => $@"C:\V\G\{stem}.mp4";

    private static async Task<LibraryPage> ListAsync(Edge edge)
    {
        var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.SendAsync(new { type = "clips", clips = Stems.Select(s => LibraryPage.Clip(s)).ToArray() });
        return page;
    }

    private static Microsoft.Playwright.ILocator Card(LibraryPage page, int i) => page.Page.Locator("#grid .card").Nth(i);

    private static Task<string> FocusedAsync(LibraryPage page) => page.EvalAsync<string>("() => document.activeElement.textContent");

    private static async Task<string?[]> AskedToDeleteAsync(LibraryPage page)
    {
        await Task.Delay(700, TestContext.Current.CancellationToken);
        await page.EvalAsync("() => $('sel-bin').click()");
        return [.. (await page.PostedAsync("deleteMany")).Single().GetProperty("paths").EnumerateArray().Select(p => p.GetString())];
    }

    [Fact]
    public async Task The_menu_opens_at_the_pointer_on_Open_and_the_arrows_go_round_it()
    {
        await using var page = await ListAsync(edge);
        await Card(page, 0).ClickAsync(new() { Button = Microsoft.Playwright.MouseButton.Right, Position = new() { X = 40, Y = 30 } });
        var menu = page.Page.Locator("#card-menu");
        Assert.True(await menu.IsVisibleAsync());
        Assert.Equal("Open", await FocusedAsync(page));

        await page.Page.Keyboard.PressAsync("ArrowUp");
        Assert.Equal("Delete", await FocusedAsync(page));
        await page.Page.Keyboard.PressAsync("ArrowDown");
        Assert.Equal("Open", await FocusedAsync(page));
        await page.Page.Keyboard.PressAsync("ArrowDown");
        await page.Page.Keyboard.PressAsync("Enter");
        Assert.True(await menu.IsHiddenAsync());
        Assert.Equal([PathOf(Stems[0])], (await page.PostedAsync("copy")).Select(m => m.GetProperty("path").GetString()));
    }

    [Fact]
    public async Task Esc_or_a_click_elsewhere_closes_the_menu_and_does_nothing_else()
    {
        await using var page = await ListAsync(edge);
        var menu = page.Page.Locator("#card-menu");
        await Card(page, 1).ClickAsync(new() { Button = Microsoft.Playwright.MouseButton.Right });
        await page.Page.Keyboard.PressAsync("Escape");
        Assert.True(await menu.IsHiddenAsync());

        await Card(page, 1).ClickAsync(new() { Button = Microsoft.Playwright.MouseButton.Right });
        await page.Page.Mouse.ClickAsync(5, 5);
        Assert.True(await menu.IsHiddenAsync());
        Assert.Null(await page.EvalAsync<string?>("() => state.current && state.current.path"));
    }

    [Fact]
    public async Task The_menu_stays_inside_the_window_from_a_corner_and_opens_at_the_card_from_the_keyboard()
    {
        await using var page = await ListAsync(edge);
        // The right button at the window's far corner.
        await page.EvalAsync("() => openCardMenu(state.clips[0], innerWidth - 2, innerHeight - 2)");
        var box = (await page.Page.Locator("#card-menu").BoundingBoxAsync())!;
        Assert.True(box.X + box.Width <= 1280 && box.Y + box.Height <= 900, $"menu at {box.X},{box.Y} {box.Width}x{box.Height}");
        await page.Page.Keyboard.PressAsync("Escape");

        // Shift+F10 or the menu key: the event comes with no pointer position.
        await page.EvalAsync("() => document.querySelectorAll('#grid .card')[2].dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, button: 0, clientX: 0, clientY: 0 }))");
        var card = (await Card(page, 2).BoundingBoxAsync())!;
        box = (await page.Page.Locator("#card-menu").BoundingBoxAsync())!;
        Assert.Equal(card.X + 16, box.X, 1);
        Assert.Equal(card.Y + 16, box.Y, 1);
    }

    [Fact]
    public async Task Delete_from_the_menu_asks_about_that_card_alone_unless_it_is_in_the_selection()
    {
        await using (var page = await ListAsync(edge))
        {
            await Card(page, 0).ClickAsync(new() { Modifiers = [Microsoft.Playwright.KeyboardModifier.Control] });
            await Card(page, 2).ClickAsync(new() { Button = Microsoft.Playwright.MouseButton.Right });
            await page.Page.Locator("#card-menu button", new() { HasText = "Delete" }).ClickAsync();
            Assert.Equal([PathOf(Stems[2])], await AskedToDeleteAsync(page));
        }

        await using (var page = await ListAsync(edge))
        {
            await Card(page, 0).ClickAsync(new() { Modifiers = [Microsoft.Playwright.KeyboardModifier.Control] });
            await Card(page, 2).ClickAsync(new() { Modifiers = [Microsoft.Playwright.KeyboardModifier.Control] });
            await Card(page, 2).ClickAsync(new() { Button = Microsoft.Playwright.MouseButton.Right });
            await page.Page.Locator("#card-menu button", new() { HasText = "Delete" }).ClickAsync();
            Assert.Equal(new[] { PathOf(Stems[0]), PathOf(Stems[2]) }.Order(), (await AskedToDeleteAsync(page)).Order());
        }
    }

    [Fact]
    public async Task Enter_opens_Space_picks_and_with_a_selection_going_a_click_picks_too()
    {
        await using var page = await ListAsync(edge);
        await Card(page, 1).FocusAsync();
        await page.Page.Keyboard.PressAsync("Space");
        Assert.Equal(1, await page.EvalAsync<int>("() => selected.size"));
        // A selection is going: Enter and a click add to it rather than open.
        await Card(page, 0).ClickAsync();
        await Card(page, 2).FocusAsync();
        await page.Page.Keyboard.PressAsync("Enter");
        Assert.Equal(3, await page.EvalAsync<int>("() => selected.size"));
        Assert.Null(await page.EvalAsync<string?>("() => state.current && state.current.path"));

        await page.EvalAsync("() => $('sel-cancel').click()");
        await Card(page, 2).FocusAsync();
        await page.Page.Keyboard.PressAsync("Enter");
        Assert.Equal(PathOf(Stems[2]), await page.EvalAsync<string>("() => state.current.path"));
    }

    [Fact]
    public async Task F_stars_the_card_in_focus_and_Delete_asks_about_it()
    {
        await using var page = await ListAsync(edge);
        await Card(page, 1).FocusAsync();
        await page.Page.Keyboard.PressAsync("f");
        var star = (await page.PostedAsync("favorite")).Single();
        Assert.Equal(PathOf(Stems[1]), star.GetProperty("path").GetString());
        Assert.True(star.GetProperty("favorite").GetBoolean());

        await page.Page.Keyboard.PressAsync("Delete");
        Assert.Contains("Recycle Bin?", await page.Page.Locator("#selbar-text").TextContentAsync());
        Assert.Equal([PathOf(Stems[1])], await AskedToDeleteAsync(page));
    }
}
