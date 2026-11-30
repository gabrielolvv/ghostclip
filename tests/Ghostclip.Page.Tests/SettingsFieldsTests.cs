using System.Text.Json;
using Ghostclip.Core;

namespace Ghostclip.Page.Tests;

// Settings' fields against the app's own config: every choice the page offers is a value the app reads, and what the
// game profiles, the folders, the webhook and the program list send is what the app takes them to mean.
public class SettingsFieldsTests(Edge edge) : IClassFixture<Edge>
{
    private static async Task<LibraryPage> OpenAsync(Edge edge, GhostclipConfig config)
    {
        var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.EvalAsync("() => $('nav-settings').click()");
        await page.SendAsync(new LibraryEvent("settings", Config: config, Encoders: ["h264_nvenc"], Games: ["Elden Ring"],
            HotkeyLabels: new Dictionary<string, string> { ["hotkey"] = "Alt+F10" }));
        await page.ClearPostedAsync();
        return page;
    }

    // What Save sends, then the app's answer that it wasn't saved, so the button can be pressed again.
    private static async Task<JsonElement> SaveAsync(LibraryPage page)
    {
        await page.EvalAsync("() => $('s-save').click()");
        var sent = (await page.PostedAsync("saveSettings")).Single().GetProperty("config").Clone();
        await page.SendAsync(new LibraryEvent("error", Op: "saveSettings", Message: "Not saved here."));
        await page.ClearPostedAsync();
        return sent;
    }

    private static GhostclipConfig Read(JsonElement saved) =>
        JsonSerializer.Deserialize(saved.GetRawText(), LibraryJson.Default.GhostclipConfig)!;

    // Worked out by the app from the rest (the longest clip any key asks for, say): sent along, never read back.
    private static readonly HashSet<string> Computed = [.. typeof(GhostclipConfig).GetProperties()
        .Where(p => !p.CanWrite).Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name))];

    // Read by the app and written again: a value it didn't understand comes back different, or not at all.
    private static void AssertTheAppReadsBack(JsonElement saved, string what)
    {
        GhostclipConfig config;
        try { config = Read(saved); }
        catch (JsonException e) { throw new Xunit.Sdk.XunitException($"{what}: the app can't read it: {e.Message}"); }
        var again = JsonDocument.Parse(JsonSerializer.Serialize(config, LibraryJson.Default.GhostclipConfig)).RootElement;
        foreach (var p in saved.EnumerateObject().Where(p => p.Value.ValueKind != JsonValueKind.Null && !Computed.Contains(p.Name)))
        {
            Assert.True(again.TryGetProperty(p.Name, out var back), $"{what}: {p.Name} isn't a setting the app has");
            Assert.True(JsonElement.DeepEquals(p.Value, back), $"{what}: {p.Name} sent {p.Value.GetRawText()}, read as {back.GetRawText()}");
        }
    }

    [Fact]
    public async Task Every_choice_the_page_offers_is_one_the_app_reads_back()
    {
        await using var page = await OpenAsync(edge, new GhostclipConfig { Profiles = [new GameProfile { Game = "Elden Ring" }] });
        // The encoder options are folded away; their choices count too.
        await page.EvalAsync("() => document.querySelectorAll('#settings-form details').forEach(d => d.open = true)");
        var selects = page.Page.Locator("#settings-form select");
        var tried = 0;
        for (var i = 0; i < await selects.CountAsync(); i++)
        {
            var select = selects.Nth(i);
            var label = await select.GetAttributeAsync("aria-label");
            foreach (var value in await select.EvaluateAsync<string[]>("s => [...s.options].map(o => o.value)"))
            {
                await select.SelectOptionAsync(value);
                AssertTheAppReadsBack(await SaveAsync(page), $"{label} = {value}");
                tried++;
            }
        }
        var buttons = page.Page.Locator("#settings-form .segmented button");
        for (var i = 0; i < await buttons.CountAsync(); i++)
        {
            await buttons.Nth(i).ClickAsync();
            AssertTheAppReadsBack(await SaveAsync(page), $"{await buttons.Nth(i).TextContentAsync()}");
            tried++;
        }
        Assert.True(tried > 20, $"only {tried} choices found");
    }

    [Fact]
    public async Task A_game_profile_saves_what_its_row_shows_and_Default_leaves_the_setting_to_every_game()
    {
        await using var page = await OpenAsync(edge, new GhostclipConfig());
        await page.Page.GetByRole(Microsoft.Playwright.AriaRole.Button, new() { Name = "Add a game" }).ClickAsync();
        var row = page.Page.Locator(".profile:not(.profile-head)").Last;
        var game = row.Locator("input[aria-label='Game']");
        Assert.True(await game.EvaluateAsync<bool>("i => document.activeElement === i"));

        await game.FillAsync("Elden Ring");
        var length = row.Locator("input[aria-label='Clip length']");
        await length.FillAsync("900");
        await length.DispatchEventAsync("change");
        Assert.Equal("600", await length.InputValueAsync());
        await row.Locator("select[aria-label='Sound']").SelectOptionAsync("GameOnly");
        await row.Locator("select[aria-label='Microphone']").SelectOptionAsync("true");
        await row.Locator("select[aria-label='Session recording']").SelectOptionAsync("true");
        var saved = await SaveAsync(page);
        AssertTheAppReadsBack(saved, "profile");
        Assert.Equal(new GameProfile { Game = "Elden Ring", ClipSeconds = 600, AudioSource = AudioSourceMode.GameOnly, MuteMicrophone = true, AutoSession = true },
            Read(saved).Profiles.Single());

        await length.FillAsync("");
        await length.DispatchEventAsync("change");
        await row.Locator("select[aria-label='Sound']").SelectOptionAsync("");
        await row.Locator("select[aria-label='Microphone']").SelectOptionAsync("");
        await row.Locator("select[aria-label='Session recording']").SelectOptionAsync("");
        Assert.Equal(new GameProfile { Game = "Elden Ring" }, Read(await SaveAsync(page)).Profiles.Single());
    }

    [Fact]
    public async Task A_profile_without_a_name_is_not_saved_until_it_has_one_or_is_removed()
    {
        await using var page = await OpenAsync(edge, new GhostclipConfig());
        await page.Page.GetByRole(Microsoft.Playwright.AriaRole.Button, new() { Name = "Add a game" }).ClickAsync();
        await page.Page.Locator(".profile:not(.profile-head) input[aria-label='Game']").FillAsync("   ");
        await page.EvalAsync("() => $('s-save').click()");
        Assert.Empty(await page.PostedAsync("saveSettings"));
        Assert.Contains("name", await page.Page.Locator("#toast-text").TextContentAsync());

        await page.Page.Locator(".profile:not(.profile-head) button[aria-label^='Remove']").ClickAsync();
        Assert.Empty(Read(await SaveAsync(page)).Profiles);
    }

    [Fact]
    public async Task A_folder_or_file_picked_lands_in_its_setting_and_Default_clears_it()
    {
        await using var page = await OpenAsync(edge, new GhostclipConfig());
        // As the app answers its file dialogs.
        await page.SendAsync(new LibraryEvent("picked", Op: "clipsFolder", Path: @"D:\Clips"));
        await page.SendAsync(new LibraryEvent("picked", Op: "bufferFolder", Path: @"E:\Buffer"));
        await page.SendAsync(new LibraryEvent("picked", Op: "ffmpegPath", Path: @"C:\Tools\ffmpeg.exe"));
        var read = Read(await SaveAsync(page));
        Assert.Equal((@"D:\Clips", @"E:\Buffer", @"C:\Tools\ffmpeg.exe"), (read.ClipsFolder, read.BufferFolder, read.FfmpegPath));
        Assert.Equal(@"D:\Clips", await page.Page.Locator("span.path").First.TextContentAsync());

        await page.Page.Locator("span.path").First.Locator("xpath=..").GetByRole(Microsoft.Playwright.AriaRole.Button, new() { Name = "Default" }).ClickAsync();
        read = Read(await SaveAsync(page));
        Assert.Null(read.ClipsFolder);
        Assert.Equal(@"E:\Buffer", read.BufferFolder);
    }

    [Fact]
    public async Task The_webhook_and_the_program_list_are_saved_without_the_spaces_typed_around_them()
    {
        await using var page = await OpenAsync(edge, new GhostclipConfig());
        var webhook = page.Page.Locator("input[aria-label='Discord webhook']");
        Assert.Equal("password", await webhook.GetAttributeAsync("type"));
        await webhook.FillAsync("  https://discord.com/api/webhooks/1/made-up ");
        await page.Page.Locator("input[aria-label='Pause for these programs']").FillAsync(" bank-app, KeePass ; ;  1Password ");
        var read = Read(await SaveAsync(page));
        Assert.Equal("https://discord.com/api/webhooks/1/made-up", read.DiscordWebhook);
        Assert.Equal(["bank-app", "KeePass", "1Password"], read.PrivateApps);

        // Only spaces: no webhook at all, rather than one that can't post.
        await webhook.FillAsync("   ");
        Assert.Null(Read(await SaveAsync(page)).DiscordWebhook);
    }
}
