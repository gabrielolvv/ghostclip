using Ghostclip.Core;
using Microsoft.Playwright;

namespace Ghostclip.Page.Tests;

// Choosing a hotkey in Settings: the next keys pressed become it. A registered hotkey takes its keys away from every
// other program, so the page refuses what the app would, and records the key as Windows names it on any layout.
public class HotkeyTests(Edge edge) : IClassFixture<Edge>
{
    private static async Task<LibraryPage> OpenAsync(Edge edge)
    {
        var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.EvalAsync("() => $('nav-settings').click()");
        await page.SendAsync(new LibraryEvent("settings", Config: new GhostclipConfig(), Encoders: ["h264_nvenc"], Games: [],
            HotkeyLabels: new Dictionary<string, string> { ["hotkey"] = "Alt+F10" }));
        await page.ClearPostedAsync();
        return page;
    }

    private static ILocator Button(LibraryPage page, string label) => page.Page.Locator($"button.hotkey[aria-label^='{label}:']");

    private static Task<bool> ListeningAsync(ILocator button) => button.EvaluateAsync<bool>("b => b.classList.contains('listening')");

    private static async Task<System.Text.Json.JsonElement> SaveAsync(LibraryPage page)
    {
        await page.EvalAsync("() => $('s-save').click()");
        return (await page.PostedAsync("saveSettings")).Single().GetProperty("config");
    }

    [Fact]
    public async Task A_key_is_saved_as_Windows_names_it_and_shown_as_it_prints()
    {
        await using var page = await OpenAsync(edge);
        var save = Button(page, "Save a clip");
        Assert.Equal("Alt+F10", await save.TextContentAsync());
        await save.ClickAsync();
        Assert.True(await ListeningAsync(save));
        // The tray lets go of its hotkeys meanwhile, or the one pressed would run instead.
        Assert.Single(await page.PostedAsync("hotkeyCaptureStart"));

        await page.Page.Keyboard.PressAsync("Control+Semicolon");
        Assert.False(await ListeningAsync(save));
        Assert.Equal("Ctrl+;", await save.TextContentAsync());
        Assert.Single(await page.PostedAsync("hotkeyCaptureEnd"));
        Assert.Equal("Ctrl+OemSemicolon", (await SaveAsync(page)).GetProperty("hotkey").GetString());
    }

    [Fact]
    public async Task Esc_leaves_the_hotkey_as_it_was()
    {
        await using var page = await OpenAsync(edge);
        var save = Button(page, "Save a clip");
        await save.ClickAsync();
        await page.Page.Keyboard.PressAsync("Escape");

        Assert.False(await ListeningAsync(save));
        Assert.Equal("Alt+F10", await save.TextContentAsync());
        Assert.Single(await page.PostedAsync("hotkeyCaptureEnd"));
        Assert.Equal("Alt+F10", (await SaveAsync(page)).GetProperty("hotkey").GetString());
    }

    [Fact]
    public async Task A_key_pressed_after_leaving_the_field_is_not_taken()
    {
        await using var page = await OpenAsync(edge);
        var save = Button(page, "Save a clip");
        await save.ClickAsync();
        await save.BlurAsync();
        Assert.Single(await page.PostedAsync("hotkeyCaptureEnd"));
        await page.Page.Keyboard.PressAsync("Alt+KeyK");

        Assert.Equal("Alt+F10", await save.TextContentAsync());
        Assert.Equal("Alt+F10", (await SaveAsync(page)).GetProperty("hotkey").GetString());
    }

    [Fact]
    public async Task Modifiers_alone_wait_for_the_main_key()
    {
        await using var page = await OpenAsync(edge);
        var save = Button(page, "Save a clip");
        await save.ClickAsync();
        await page.Page.Keyboard.PressAsync("Control");
        await page.Page.Keyboard.PressAsync("Shift");

        Assert.True(await ListeningAsync(save));
        Assert.Equal("Press keys…", await save.TextContentAsync());
    }

    // As Playwright names the keys, and as the app would read what the page records.
    public static TheoryData<string, string> Presses => new()
    {
        { "Control+KeyC", "Ctrl+C" }, { "Control+KeyV", "Ctrl+V" }, { "Control+KeyZ", "Ctrl+Z" }, { "Control+KeyS", "Ctrl+S" },
        { "Control+KeyW", "Ctrl+W" }, { "Control+Shift+KeyZ", "Ctrl+Shift+Z" }, { "Control+Shift+KeyT", "Ctrl+Shift+T" },
        { "Alt+F4", "Alt+F4" }, { "Alt+Tab", "Alt+Tab" }, { "Control+KeyK", "Ctrl+K" }, { "Control+Shift+KeyC", "Ctrl+Shift+C" },
        { "Alt+KeyC", "Alt+C" }, { "Alt+F10", "Alt+F10" }, { "Control+Alt+F12", "Ctrl+Alt+F12" }, { "Shift+Digit1", "Shift+1" },
        { "F9", "F9" }, { "F12", "F12" }, { "Pause", "Pause" }, { "ScrollLock", "Scroll" },
        { "KeyK", "K" }, { "Digit1", "1" }, { "Space", "Space" }, { "Tab", "Tab" }, { "Enter", "Enter" },
        { "Delete", "Delete" }, { "ArrowUp", "Up" },
    };

    [Theory]
    [MemberData(nameof(Presses))]
    public async Task The_page_takes_a_key_exactly_when_the_app_would(string press, string gesture)
    {
        await using var page = await OpenAsync(edge);
        var save = Button(page, "Save a clip");
        await save.ClickAsync();
        await page.Page.Keyboard.PressAsync(press);

        var hasModifier = gesture.Contains('+');
        var appTakes = !HotkeyRules.TakesCommonShortcut(gesture) && (hasModifier || HotkeyRules.AllowedWithoutModifier(gesture));
        Assert.Equal(appTakes, !await ListeningAsync(save));
        if (appTakes) Assert.Equal(gesture, (await SaveAsync(page)).GetProperty("hotkey").GetString());
    }

    [Fact]
    public async Task A_numpad_digit_alone_is_taken_with_NumLock_on()
    {
        await using var page = await OpenAsync(edge);
        var save = Button(page, "Save a clip");
        await save.ClickAsync();
        // Playwright's numpad is NumLock off (the Clear key): the digit, as Windows sends it with NumLock on.
        var cdp = await page.Page.Context.NewCDPSessionAsync(page.Page);
        foreach (var type in new[] { "keyDown", "keyUp" })
        {
            await cdp.SendAsync("Input.dispatchKeyEvent", new Dictionary<string, object>
            {
                ["type"] = type, ["key"] = "5", ["code"] = "Numpad5", ["windowsVirtualKeyCode"] = 101, ["location"] = 3,
            });
        }

        Assert.True(HotkeyRules.AllowedWithoutModifier("NumPad5"));
        Assert.False(await ListeningAsync(save));
        Assert.Equal("Num 5", await save.TextContentAsync());
        Assert.Equal("NumPad5", (await SaveAsync(page)).GetProperty("hotkey").GetString());
    }

    [Fact]
    public async Task An_optional_hotkey_gains_Remove_once_it_has_a_key_and_Remove_leaves_it_with_none()
    {
        await using var page = await OpenAsync(edge);
        var mark = Button(page, "Mark a session");
        var remove = page.Page.Locator("button[aria-label='Remove: Mark a session']");
        Assert.Equal("Choose a key", await mark.TextContentAsync());
        Assert.Equal(0, await remove.CountAsync());

        await mark.ClickAsync();
        await page.Page.Keyboard.PressAsync("Alt+KeyB");
        Assert.Equal("Alt+B", await mark.TextContentAsync());
        Assert.Equal(1, await remove.CountAsync());
        // The form was drawn again under the keyboard: its place stays on the field.
        Assert.Equal("Mark a session: Alt+B", await page.EvalAsync<string>("() => document.activeElement.getAttribute('aria-label')"));

        await remove.ClickAsync();
        Assert.Equal("Choose a key", await mark.TextContentAsync());
        Assert.Equal("", (await SaveAsync(page)).GetProperty("bookmarkHotkey").GetString());
    }
}
