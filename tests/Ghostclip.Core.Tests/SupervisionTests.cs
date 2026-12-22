using System.Diagnostics;
using Ghostclip.Core;

namespace Ghostclip.Core.Tests;

// The recorder's background work must not end unnoticed: rotation that stops fills the disk, and a recorder that fell
// over while its process went on answering the tray was never started again.
public sealed class SupervisionTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task A_pass_that_fails_is_told_once_and_the_next_ones_still_come()
    {
        using var stop = new CancellationTokenSource();
        var passes = 0;
        var told = new List<string>();
        var enough = new TaskCompletionSource();
        var repeating = Supervision.RepeatAsync(TimeSpan.FromMilliseconds(5), () =>
        {
            passes++;
            if (passes == 7) enough.SetResult();
            // Fails twice in a row, works, then fails again.
            if (passes is 2 or 3 or 5) throw new IOException($"pass {passes}");
        }, ex => told.Add(ex.Message), stop.Token);

        await Task.WhenAny(enough.Task, repeating).WaitAsync(Soon, TestContext.Current.CancellationToken);
        Assert.True(passes >= 7, $"stopped after {passes} passes");
        // Once for each run of failures: one that lasts mustn't fill the log, a line a second.
        Assert.Equal(["pass 2", "pass 5"], told);

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => repeating.WaitAsync(Soon, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Work_that_fails_ends_the_listening_and_says_why()
    {
        using var stop = new CancellationTokenSource();
        var listening = Task.Delay(Timeout.Infinite, stop.Token);
        var work = Task.FromException(new IOException("There is not enough space on the disk."));

        var ex = await Assert.ThrowsAsync<IOException>(() =>
            Supervision.RunWhileListeningAsync(work, listening, stop).WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));
        Assert.Equal("There is not enough space on the disk.", ex.Message);
        Assert.True(stop.IsCancellationRequested);
    }

    [Fact]
    public async Task Told_to_stop_it_waits_for_the_work_to_finish()
    {
        using var stop = new CancellationTokenSource();
        var finished = false;
        async Task Work()
        {
            try { await Task.Delay(Timeout.Infinite, stop.Token); } catch (OperationCanceledException) { }
            await Task.Delay(50, CancellationToken.None);
            finished = true;
        }

        await Supervision.RunWhileListeningAsync(Work(), Task.CompletedTask, stop).WaitAsync(Soon, TestContext.Current.CancellationToken);
        Assert.True(finished);
    }

    [Fact]
    public async Task Listening_that_fails_ends_the_work_and_says_why()
    {
        using var stop = new CancellationTokenSource();
        async Task Work()
        {
            try { await Task.Delay(Timeout.Infinite, stop.Token); } catch (OperationCanceledException) { }
        }

        await Assert.ThrowsAsync<InvalidDataException>(() => Supervision
            .RunWhileListeningAsync(Work(), Task.FromException(new InvalidDataException("not a message")), stop)
            .WaitAsync(Soon, TestContext.Current.CancellationToken));
        Assert.True(stop.IsCancellationRequested);
    }

    [Fact]
    public void A_session_file_windows_wont_open_is_unknown_and_one_it_wont_delete_stays()
    {
        var dir = Directory.CreateTempSubdirectory("ghostclip-sync-").FullName;
        var locked = Path.Combine(dir, AudioSync.FileName(10));
        try
        {
            AudioSync.Write(dir, new RecordingSession(10, 100));
            AudioSync.Write(dir, new RecordingSession(20, 200));
            // Access denied, which isn't an IOException: what an antivirus or a file being deleted gives.
            Icacls(locked, "/deny", "*S-1-1-0:(R)");
            Assert.Equal([20L], AudioSync.Scan(dir).Select(s => s.StartSequence));
            Icacls(locked, "/remove:d", "*S-1-1-0");

            File.SetAttributes(locked, FileAttributes.ReadOnly);
            AudioSync.Delete(dir, new RecordingSession(10, 100));
            Assert.True(File.Exists(locked));
        }
        finally
        {
            Icacls(locked, "/remove:d", "*S-1-1-0");
            File.SetAttributes(locked, FileAttributes.Normal);
            Directory.Delete(dir, recursive: true);
        }
    }

    private static void Icacls(params string[] args)
    {
        using var p = Process.Start(new ProcessStartInfo("icacls", args) { CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
    }
}
