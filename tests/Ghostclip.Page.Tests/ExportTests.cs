using System.Text.Json;

namespace Ghostclip.Page.Tests;

// The copies made from the player: what each one carries from the tracks row and the switches, the Export menu, the
// question before anything goes to Discord, and the part of the picture a vertical copy keeps.
public class ExportTests(Edge edge) : IClassFixture<Edge>
{
    private const string Stem = "G_2026-11-16_10-00-00";
    private const string Path = @"C:\V\G\" + Stem + ".mp4";

    private static async Task<LibraryPage> OpenAsync(Edge edge, bool canSend = false, bool image = false)
    {
        var page = await LibraryPage.OpenAsync(edge.Browser);
        var clip = LibraryPage.Clip(Stem, image: image);
        await page.SendAsync(new { type = "clips", clips = new[] { clip }, canSendToDiscord = canSend });
        var path = image ? @"C:\V\G\" + Stem + ".jpg" : Path;
        await page.EvalAsync("p => openClip(p)", path);
        if (!image) await page.SendAsync(new { type = "meta", path, meta = LibraryPage.Meta(2) });
        await page.ClearPostedAsync();
        return page;
    }

    private static Task ClickAsync(LibraryPage page, string id) => page.EvalAsync($"() => $('{id}').click()");

    // Discord size, then the app's answer, so the button can be pressed again.
    private static async Task<JsonElement> CompressAsync(LibraryPage page)
    {
        await ClickAsync(page, "a-discord");
        var sent = (await page.PostedAsync("compress")).Single().Clone();
        await page.SendAsync(new { type = "error", op = "compress", message = "Not here." });
        await page.ClearPostedAsync();
        return sent;
    }

    private static string[] Extras(JsonElement sent) =>
        [.. sent.EnumerateObject().Select(p => p.Name).Except(["type", "path", "start", "end"]).Order()];

    private static double[] Numbers(JsonElement sent, string name) => [.. sent.GetProperty(name).EnumerateArray().Select(e => e.GetDouble())];

    [Fact]
    public async Task A_copy_carries_only_what_was_changed_from_how_the_clip_was_recorded()
    {
        await using var page = await OpenAsync(edge);
        Assert.Empty(Extras(await CompressAsync(page)));

        // The game turned down to nothing is left out, rather than sent silent.
        await page.Page.Locator("input[aria-label='Volume of GAME']").FillAsync("0");
        await page.Page.Locator("input[aria-label='Volume of MIC']").FillAsync("150");
        await page.Page.Locator("#track-list .denoise").ClickAsync();
        await ClickAsync(page, "a-fade");
        await ClickAsync(page, "a-level");
        var sent = await CompressAsync(page);
        Assert.Equal([1.0], Numbers(sent, "tracks"));
        Assert.Equal([0.0, 1.5], Numbers(sent, "volumes"));
        Assert.Equal([1.0], Numbers(sent, "denoise"));
        Assert.True(sent.GetProperty("fade").GetBoolean());
        Assert.True(sent.GetProperty("level").GetBoolean());

        // No sound left: nothing to clean or even out.
        await page.Page.Locator("#track-list button", new() { HasText = "MIC" }).First.ClickAsync();
        sent = await CompressAsync(page);
        Assert.Empty(Numbers(sent, "tracks"));
        Assert.Equal(["fade", "tracks", "volumes"], Extras(sent));
    }

    [Fact]
    public async Task The_switches_stay_on_for_the_next_copy_and_a_new_clip_starts_with_them_off()
    {
        await using var page = await OpenAsync(edge);
        await ClickAsync(page, "a-export");
        await ClickAsync(page, "a-fade");
        // A switch, not a copy: the menu stays open, and Export says it's on.
        Assert.True(await page.Page.Locator("#export-menu").IsVisibleAsync());
        Assert.Equal("· fade", await page.Page.Locator("#export-flags").TextContentAsync());
        await page.Page.Locator("#a-gif").ClickAsync();
        Assert.True(await page.Page.Locator("#export-menu").IsHiddenAsync());

        await page.EvalAsync("p => openClip(p)", Path);
        Assert.True(await page.Page.Locator("#export-flags").IsHiddenAsync());
        Assert.Empty(Extras(await CompressAsync(page)));
    }

    [Fact]
    public async Task The_Export_menu_opens_from_the_keyboard_goes_round_with_the_arrows_and_Esc_gives_the_focus_back()
    {
        await using var page = await OpenAsync(edge);
        var export = page.Page.Locator("#a-export");
        await export.FocusAsync();
        await page.Page.Keyboard.PressAsync("ArrowDown");
        Assert.Equal("true", await export.GetAttributeAsync("aria-expanded"));
        var first = await page.EvalAsync<string>("() => document.activeElement.id");
        Assert.Equal(await page.EvalAsync<string>("() => exportItems()[0].id"), first);

        await page.Page.Keyboard.PressAsync("ArrowUp");
        Assert.Equal(await page.EvalAsync<string>("() => exportItems().at(-1).id"), await page.EvalAsync<string>("() => document.activeElement.id"));
        await page.Page.Keyboard.PressAsync("ArrowDown");
        Assert.Equal(first, await page.EvalAsync<string>("() => document.activeElement.id"));

        await page.Page.Keyboard.PressAsync("Escape");
        Assert.True(await page.Page.Locator("#export-menu").IsHiddenAsync());
        Assert.Equal("a-export", await page.EvalAsync<string>("() => document.activeElement.id"));
        // Esc closed the menu only: the clip is still open.
        Assert.Equal(Path, await page.EvalAsync<string>("() => state.current.path"));
    }

    [Fact]
    public async Task Nothing_goes_to_Discord_without_being_asked_and_a_picture_goes_whole()
    {
        await using (var none = await OpenAsync(edge))
            Assert.True(await none.Page.Locator("#a-send").IsHiddenAsync());

        await using var page = await OpenAsync(edge, canSend: true);
        await page.EvalAsync("() => { moveHandle('start', 4); moveHandle('end', 9); }");
        await ClickAsync(page, "a-send");
        Assert.True(await page.Page.Locator("#send-row").IsVisibleAsync());
        await ClickAsync(page, "s-no");
        Assert.Empty(await page.PostedAsync("sendToDiscord"));

        await ClickAsync(page, "a-send");
        await ClickAsync(page, "s-yes");
        var sent = (await page.PostedAsync("sendToDiscord")).Single();
        Assert.Equal((4.0, 9.0), (sent.GetProperty("start").GetDouble(), sent.GetProperty("end").GetDouble()));

        await using var picture = await OpenAsync(edge, canSend: true, image: true);
        await ClickAsync(picture, "a-send");
        await ClickAsync(picture, "s-yes");
        Assert.Equal(["path", "type"], (await picture.PostedAsync("sendToDiscord")).Single().EnumerateObject().Select(p => p.Name).Order());
    }

    // As a loaded video would say how big its picture is.
    private static Task PictureAsync(LibraryPage page, int width, int height) => page.EvalAsync(
        "([w, h]) => { Object.defineProperty(video, 'videoWidth', { get: () => w, configurable: true }); Object.defineProperty(video, 'videoHeight', { get: () => h, configurable: true }); }",
        new[] { width, height });

    [Fact]
    public async Task A_wide_clip_asks_which_part_to_keep_and_the_arrows_move_it_within_the_picture()
    {
        await using var page = await OpenAsync(edge);
        await PictureAsync(page, 1920, 1080);
        await ClickAsync(page, "a-vertical");
        var frame = page.Page.Locator("#vframe");
        Assert.True(await frame.IsVisibleAsync());
        Assert.Empty(await page.PostedAsync("vertical"));
        Assert.Equal("50", await frame.GetAttributeAsync("aria-valuenow"));

        await frame.PressAsync("ArrowLeft");
        await frame.PressAsync("Shift+ArrowLeft");
        Assert.Equal("44", await frame.GetAttributeAsync("aria-valuenow"));
        for (var i = 0; i < 30; i++) await frame.PressAsync("ArrowRight");
        Assert.Equal("100", await frame.GetAttributeAsync("aria-valuenow"));
        // The arrows moved the frame, not the video.
        Assert.Equal(0, await page.EvalAsync<double>("() => video.currentTime"));

        await ClickAsync(page, "v-yes");
        Assert.Equal(1.0, (await page.PostedAsync("vertical")).Single().GetProperty("cropAt").GetDouble());
        Assert.True(await frame.IsHiddenAsync());
    }

    [Fact]
    public async Task A_clip_already_narrow_is_made_vertical_at_once_and_a_second_press_takes_the_frame_away()
    {
        await using (var narrow = await OpenAsync(edge))
        {
            await PictureAsync(narrow, 1080, 1920);
            await ClickAsync(narrow, "a-vertical");
            Assert.Equal(0.5, (await narrow.PostedAsync("vertical")).Single().GetProperty("cropAt").GetDouble());
        }

        await using var page = await OpenAsync(edge);
        await PictureAsync(page, 1920, 1080);
        await ClickAsync(page, "a-vertical");
        await ClickAsync(page, "a-vertical");
        Assert.True(await page.Page.Locator("#vframe").IsHiddenAsync());
        Assert.Empty(await page.PostedAsync("vertical"));
    }

    [Fact]
    public async Task Save_frame_stops_on_the_frame_it_saves()
    {
        await using var page = await OpenAsync(edge);
        await page.EvalAsync("""
            () => {
              window.__paused = false;
              Object.defineProperty(video, 'currentTime', { get: () => 12.5, set: () => {}, configurable: true });
              video.pause = () => { window.__paused = true; };
            }
            """);
        await ClickAsync(page, "a-frame");
        Assert.True(await page.EvalAsync<bool>("() => window.__paused"));
        Assert.Equal(12.5, (await page.PostedAsync("frame")).Single().GetProperty("start").GetDouble());
    }
}
