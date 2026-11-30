using System.Text.Json;
using Ghostclip.Core;

namespace Ghostclip.Page.Tests;

// Settings: what the page shows from the app's config and what it sends back to be saved. A save sends the whole
// config, so nothing the page doesn't show may be lost on the way.
public class SettingsTests(Edge edge) : IClassFixture<Edge>
{
    private static LibraryEvent SettingsFor(GhostclipConfig config) =>
        new("settings", Config: config, Encoders: ["h264_nvenc"], Games: ["Elden Ring"],
            HotkeyLabels: new Dictionary<string, string> { ["hotkey"] = "Alt+F10" });

    private static async Task<LibraryPage> OpenSettingsAsync(Edge edge, GhostclipConfig config)
    {
        var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.EvalAsync("() => $('nav-settings').click()");
        Assert.Single(await page.PostedAsync("settings"));
        await page.SendAsync(SettingsFor(config));
        return page;
    }

    private static JsonElement Saved(IReadOnlyList<JsonElement> posted) => posted.Single().GetProperty("config");

    private static JsonElement AsJson(GhostclipConfig config) =>
        JsonDocument.Parse(JsonSerializer.Serialize(config, LibraryJson.Default.GhostclipConfig)).RootElement;

    [Fact]
    public async Task A_change_saves_with_everything_else_as_it_came()
    {
        var config = new GhostclipConfig { Profiles = [new GameProfile { Game = "Elden Ring", ClipSeconds = 30 }] };
        await using var page = await OpenSettingsAsync(edge, config);
        // The first is the setting for every game; a profile has one of its own further down.
        var length = page.Page.Locator("[aria-label='Clip length']").First;
        Assert.Equal("60", await length.InputValueAsync());

        await length.FillAsync("90");
        await page.EvalAsync("() => $('s-save').click()");

        var saved = Saved(await page.PostedAsync("saveSettings"));
        var sent = AsJson(config);
        Assert.Equal(90, saved.GetProperty("clipSeconds").GetInt32());
        foreach (var p in sent.EnumerateObject().Where(p => p.Name != "clipSeconds"))
        {
            Assert.True(saved.TryGetProperty(p.Name, out var back), $"{p.Name} was dropped");
            Assert.True(JsonElement.DeepEquals(p.Value, back), $"{p.Name}: sent {p.Value.GetRawText()}, saved {back.GetRawText()}");
        }
        // And the app reads it back.
        var read = JsonSerializer.Deserialize(saved.GetRawText(), LibraryJson.Default.GhostclipConfig)!;
        Assert.Equal(90, read.ClipSeconds);
        Assert.Equal(30, read.Profiles.Single().ClipSeconds);
    }

    [Fact]
    public async Task A_number_past_its_range_is_kept_in_it()
    {
        await using var page = await OpenSettingsAsync(edge, new GhostclipConfig());
        var field = page.Page.Locator("[aria-label='Clip length']");
        await field.FillAsync("5");
        await field.DispatchEventAsync("change");
        Assert.Equal("10", await field.InputValueAsync());

        await page.EvalAsync("() => $('s-save').click()");
        Assert.Equal(10, Saved(await page.PostedAsync("saveSettings")).GetProperty("clipSeconds").GetInt32());
    }

    [Fact]
    public async Task A_switch_saves_what_it_shows()
    {
        await using var page = await OpenSettingsAsync(edge, new GhostclipConfig());
        var copy = page.Page.Locator("[role=switch][aria-label='Copy new clips']");
        Assert.Equal("false", await copy.GetAttributeAsync("aria-checked"));
        await copy.ClickAsync();
        Assert.Equal("true", await copy.GetAttributeAsync("aria-checked"));

        await page.EvalAsync("() => $('s-save').click()");
        Assert.True(Saved(await page.PostedAsync("saveSettings")).GetProperty("copyNewClips").GetBoolean());
    }

    [Fact]
    public async Task When_the_app_asks_first_the_second_save_says_it_was_confirmed()
    {
        await using var page = await OpenSettingsAsync(edge, new GhostclipConfig());
        await page.Page.Locator("[aria-label='Clip length']").FillAsync("120");
        await page.EvalAsync("() => $('s-save').click()");
        await page.SendAsync(new LibraryEvent("confirm", Message: "Saving restarts recording and clears the replay buffer."));
        await page.EvalAsync("() => $('s-save').click()");

        Assert.Equal([false, true], (await page.PostedAsync("saveSettings")).Select(m => m.GetProperty("confirmed").GetBoolean()));
    }

    [Fact]
    public async Task An_edit_in_progress_wins_over_a_late_refresh()
    {
        await using var page = await OpenSettingsAsync(edge, new GhostclipConfig());
        var length = page.Page.Locator("[aria-label='Clip length']");
        await length.FillAsync("75");
        // Done typing: the field is left, as before a refresh that comes late.
        await length.BlurAsync();
        await page.SendAsync(SettingsFor(new GhostclipConfig { ClipSeconds = 45 }));

        Assert.Equal("75", await page.Page.Locator("[aria-label='Clip length']").InputValueAsync());
    }

    [Fact]
    public async Task A_config_that_cant_be_read_is_never_saved_over()
    {
        await using var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.EvalAsync("() => $('nav-settings').click()");
        await page.SendAsync(new LibraryEvent("error", Op: "settings", Message: "config.json can't be read."));
        await page.EvalAsync("() => $('s-save').click()");

        // Saving would replace the file the app couldn't read with defaults.
        Assert.Empty(await page.PostedAsync("saveSettings"));
    }

    [Fact]
    public async Task Two_profiles_for_one_game_are_not_saved()
    {
        var config = new GhostclipConfig { Profiles = [new GameProfile { Game = "Elden Ring" }, new GameProfile { Game = "elden ring " }] };
        await using var page = await OpenSettingsAsync(edge, new GhostclipConfig());
        // Brought in as a backup would be.
        await page.SendAsync(new LibraryEvent("imported", Config: config));
        await page.EvalAsync("() => $('s-save').click()");

        Assert.Empty(await page.PostedAsync("saveSettings"));
    }
}
