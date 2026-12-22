using Ghostclip.Core;

namespace Ghostclip.Page.Tests;

// What the library says at a glance: with no clips, how many and how much, the days they're under, the list of keys,
// and all of it again in another language without losing what's being edited.
public class FirstLookTests(Edge edge)
{
    private static object Clip(string stem, string saved, long bytes = 1000000) => new
    {
        path = $@"C:\V\G\{stem}.mp4",
        url = $"https://clips.ghostclip/G/{stem}.mp4",
        game = "G",
        saved,
        bytes,
        derived = false,
        version = "1",
    };

    private static Task<string?> TextAsync(LibraryPage page, string selector) => page.Page.Locator(selector).TextContentAsync();

    private static Task<IReadOnlyList<string>> DaysAsync(LibraryPage page) => page.Page.Locator("#grid .day").AllTextContentsAsync();

    [Fact]
    public async Task An_empty_library_says_which_key_saves_a_clip_as_this_keyboard_prints_it()
    {
        await using var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.SendAsync(new LibraryEvent("clips", Clips: [], HotkeyLabels: new Dictionary<string, string> { ["hotkey"] = "Ctrl+´" }));

        Assert.True(await page.Page.Locator("#empty").IsVisibleAsync());
        Assert.Equal("Press Ctrl+´ in a game to save a clip.", await TextAsync(page, "#empty-hint"));
        Assert.True(await page.Page.Locator("#no-match").IsHiddenAsync());
        Assert.Equal("", await TextAsync(page, "#count"));
        await page.Page.Locator("#empty-folder").ClickAsync();
        Assert.Single(await page.PostedAsync("openFolder"));
    }

    [Fact]
    public async Task The_count_and_size_follow_what_is_shown_and_a_search_with_nothing_says_so()
    {
        await using var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.SendAsync(new
        {
            type = "clips",
            clips = new[] { Clip("a", "2026-11-16T10:00:00", 1536 * 1024), Clip("b", "2026-11-16T09:00:00", 512 * 1024), Clip("boss", "2026-11-16T08:00:00", 1024 * 1024) },
        });
        Assert.Equal("3 CLIPS", await TextAsync(page, "#count"));
        Assert.Equal("3.0 MB", await TextAsync(page, "#total"));

        await page.Page.Locator("#search").FillAsync("boss");
        Assert.Equal("1 CLIP", await TextAsync(page, "#count"));
        await page.Page.Locator("#search").FillAsync("nothing like it");
        Assert.True(await page.Page.Locator("#no-match").IsVisibleAsync());
        Assert.True(await page.Page.Locator("#empty").IsHiddenAsync());
        Assert.Equal("0 CLIPS", await TextAsync(page, "#count"));
    }

    [Fact]
    public async Task Clips_come_under_their_day_by_date_and_with_the_day_on_each_card_by_size()
    {
        await using var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.Page.Clock.SetFixedTimeAsync("2026-11-16T15:00:00");
        await page.SendAsync(new
        {
            type = "clips",
            clips = new[]
            {
                Clip("a", "2026-11-16T00:05:00"), Clip("b", "2026-11-15T23:55:00"), Clip("c", "2026-11-10T12:00:00"),
                Clip("d", "2025-12-31T12:00:00", 5000000),
            },
        });
        Assert.Equal(["TODAY", "YESTERDAY", "NOV 10", "DEC 31, 2025"], await DaysAsync(page));

        await page.Page.Locator("#sort").SelectOptionAsync("largest");
        Assert.Empty(await DaysAsync(page));
        Assert.StartsWith("DEC 31, 2025 · 12:00", await page.Page.Locator("#grid .card .card-sub").First.TextContentAsync());
    }

    [Fact]
    public async Task The_language_changes_at_once_and_a_setting_being_edited_stays()
    {
        await using var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.Page.Clock.SetFixedTimeAsync("2026-11-16T15:00:00");
        await page.SendAsync(new { type = "clips", clips = new[] { Clip("a", "2026-11-16T10:00:00"), Clip("b", "2026-11-16T09:00:00") } });
        await page.EvalAsync("() => $('nav-settings').click()");
        await page.SendAsync(new LibraryEvent("settings", Config: new GhostclipConfig(), Encoders: ["h264_nvenc"], Games: []));
        await page.Page.Locator("[aria-label='Clip length']").First.FillAsync("75");

        await page.SendAsync(new LibraryEvent("language", Language: "pt"));
        Assert.Equal("pt-BR", await page.EvalAsync<string>("() => document.documentElement.lang"));
        Assert.Equal("Todos os clipes", await page.Page.Locator("#games .game .name").First.TextContentAsync());
        Assert.Equal("75", await page.Page.Locator("[aria-label='Duração do clipe']").First.InputValueAsync());

        await page.SendAsync(new LibraryEvent("language", Language: "es"));
        Assert.Equal("75", await page.Page.Locator("[aria-label='Duración del clip']").First.InputValueAsync());
        await page.EvalAsync("() => showView('library')");
        Assert.Equal(["HOY"], await DaysAsync(page));
        Assert.Equal("2 CLIPS", await TextAsync(page, "#count"));

        // Anything else is English.
        await page.SendAsync(new LibraryEvent("language", Language: "de"));
        Assert.Equal(["TODAY"], await DaysAsync(page));
    }

    [Fact]
    public async Task Question_mark_lists_the_keys_in_the_language_of_the_moment_and_holds_the_rest_while_open()
    {
        await using var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.SendAsync(new { type = "clips", clips = new[] { Clip("a", "2026-11-16T10:00:00") } });
        await page.SendAsync(new LibraryEvent("language", Language: "pt"));
        await page.Page.Keyboard.PressAsync("?");
        Assert.True(await page.Page.Locator("#keys-panel").IsVisibleAsync());
        Assert.Equal("Teclas", await TextAsync(page, "#keys-title"));
        Assert.Contains("Tocar ou pausar", await TextAsync(page, "#keys-panel"));

        await page.Page.Keyboard.PressAsync("Control+A");
        Assert.Equal(0, await page.EvalAsync<int>("() => selected.size"));
        await page.Page.Keyboard.PressAsync("Escape");
        Assert.True(await page.Page.Locator("#keys-panel").IsHiddenAsync());

        // Not while typing: in the search, ? is a character.
        await page.Page.Locator("#search").FocusAsync();
        await page.Page.Keyboard.PressAsync("?");
        Assert.True(await page.Page.Locator("#keys-panel").IsHiddenAsync());
        Assert.Equal("?", await page.Page.Locator("#search").InputValueAsync());
    }
}
