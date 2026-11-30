using Ghostclip.Core;

namespace Ghostclip.Page.Tests;

// What the app reports to the page about this PC: the self-test as it runs, and what recording costs right now.
// Sent as the app serializes them, so the names the page reads are the ones the app writes.
public class StatusTests(Edge edge) : IClassFixture<Edge>
{
    private static readonly SelfTestStep Passed = new("H.264 on the GPU", true);
    private static readonly SelfTestStep Failed = new("Slow motion", false, "The encoder refused the frame rate.");

    private static Task<string?> TitleAsync(LibraryPage page) => page.Page.Locator("#test-title").TextContentAsync();

    [Fact]
    public async Task The_self_test_shows_each_step_as_it_comes_and_says_how_it_went()
    {
        await using var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.EvalAsync("() => $('nav-settings').click()");
        await page.SendAsync(new LibraryEvent("settings", Config: new GhostclipConfig(), Encoders: ["h264_nvenc"], Games: []));
        await page.Page.GetByRole(Microsoft.Playwright.AriaRole.Button, new() { Name = "Run the test" }).ClickAsync();
        Assert.Single(await page.PostedAsync("selfTest"));

        // The panel opens before the first step has anything to say.
        await page.SendAsync(new LibraryEvent("selfTest", Steps: []));
        Assert.True(await page.Page.Locator("#test-panel").IsVisibleAsync());
        Assert.Equal("Testing this PC…", await TitleAsync(page));
        Assert.True(await page.Page.Locator("#test-copy").IsHiddenAsync());

        await page.SendAsync(new LibraryEvent("selfTest", Steps: [Passed, Failed]));
        var rows = page.Page.Locator("#test-list .test-row");
        Assert.Equal(2, await rows.CountAsync());
        Assert.Equal(["✓", "✕"], await rows.Locator(".mark").AllTextContentsAsync());
        Assert.Equal("The encoder refused the frame rate.", await rows.Nth(1).Locator(".detail").TextContentAsync());
        Assert.Equal(0, await rows.Nth(0).Locator(".detail").CountAsync());
        Assert.Equal("Testing this PC…", await TitleAsync(page));

        await page.SendAsync(new LibraryEvent("selfTest", Steps: [Passed, Failed], Message: "done"));
        Assert.Equal("1 of 2 failed", await TitleAsync(page));
        await page.Page.Locator("#test-copy").ClickAsync();
        Assert.Single(await page.PostedAsync("selfTestCopy"));

        await page.SendAsync(new LibraryEvent("selfTest", Steps: [Passed, Passed with { Name = "Trim" }], Message: "done"));
        Assert.Equal("Everything passed", await TitleAsync(page));
        Assert.Equal(0, await page.Page.Locator("#test-list .test-row.failed").CountAsync());
    }

    [Fact]
    public async Task While_the_self_test_is_shown_the_librarys_keys_wait_and_Esc_closes_it()
    {
        await using var page = await LibraryPage.OpenAsync(edge.Browser);
        await page.SendAsync(new { type = "clips", clips = new[] { LibraryPage.Clip("G_2026-11-16_10-00-00"), LibraryPage.Clip("G_2026-11-16_10-00-05") } });
        await page.SendAsync(new LibraryEvent("selfTest", Steps: [Passed], Message: "done"));

        await page.Page.Keyboard.PressAsync("Control+A");
        Assert.Equal(0, await page.EvalAsync<int>("() => selected.size"));
        await page.Page.Keyboard.PressAsync("Escape");
        Assert.True(await page.Page.Locator("#test-panel").IsHiddenAsync());

        // Closed, the same keys reach the library again.
        await page.Page.Keyboard.PressAsync("Control+A");
        Assert.Equal(2, await page.EvalAsync<int>("() => selected.size"));
    }

    private static Task<string?> CostAsync(LibraryPage page) => page.Page.Locator("#cost").TextContentAsync();

    [Fact]
    public async Task What_recording_costs_is_shown_under_the_clips_and_hidden_when_nothing_records()
    {
        await using var page = await LibraryPage.OpenAsync(edge.Browser);
        const long Mb = 1024 * 1024;

        await page.SendAsync(new LibraryEvent("cost", Cost: new LiveCost(3.42, 300 * Mb, 12.6)));
        Assert.Equal("CPU 3.4% · RAM 300 MB · 13 MB/min to disk", await CostAsync(page));

        // Ten and over without decimals; the first reading has no CPU yet, and a stopped recorder writes nothing.
        await page.SendAsync(new LibraryEvent("cost", Cost: new LiveCost(12.6, 1536 * Mb, 30)));
        Assert.Equal("CPU 13% · RAM 1.5 GB · 30 MB/min to disk", await CostAsync(page));
        await page.SendAsync(new LibraryEvent("cost", Cost: new LiveCost(null, 80 * Mb, null)));
        Assert.Equal("CPU … · RAM 80.0 MB · not recording", await CostAsync(page));

        // The tray isn't running: nothing to show.
        await page.SendAsync(new LibraryEvent("cost"));
        Assert.True(await page.Page.Locator("#cost").IsHiddenAsync());
    }
}
