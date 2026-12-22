using System.Diagnostics;

namespace Ghostclip.Core;

/// <summary>Keeps a process's background work from ending without anyone noticing.</summary>
public static class Supervision
{
    /// <summary>
    /// Runs <paramref name="pass"/> every <paramref name="every"/> until told to stop. One that fails doesn't end them:
    /// the next comes all the same. <paramref name="failed"/> hears the first of each run of failures, so one that lasts
    /// doesn't fill the log.
    /// </summary>
    public static async Task RepeatAsync(TimeSpan every, Action pass, Action<Exception> failed, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(every);
        var failing = false;
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            try
            {
                pass();
                failing = false;
            }
            catch (Exception ex)
            {
                if (!failing) failed(ex);
                failing = true;
            }
        }
    }

    /// <summary>
    /// Waits while <paramref name="work"/> goes on and <paramref name="listening"/> hears what to do. Whichever ends first
    /// stops the other through <paramref name="stop"/>; what either failed with is thrown, the work's first.
    /// </summary>
    public static async Task RunWhileListeningAsync(Task work, Task listening, CancellationTokenSource stop)
    {
        await Task.WhenAny(work, listening).ConfigureAwait(false);
        await stop.CancelAsync().ConfigureAwait(false);
        await work.ConfigureAwait(false);
        try
        {
            await listening.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Stopped because the work ended.
        }
    }

    /// <summary>
    /// Runs <paramref name="run"/> again every time it ends, whether by itself or with an error, until told to stop. The
    /// wait before the next doubles from <paramref name="first"/> to <paramref name="most"/>, and starts over after a run
    /// longer than <paramref name="settled"/>. <paramref name="ended"/> hears what ended it and how long the wait is.
    /// </summary>
    public static async Task KeepRunningAsync(Func<Task> run, TimeSpan first, TimeSpan most, TimeSpan settled,
        Action<Exception?, TimeSpan> ended, CancellationToken ct)
    {
        var wait = first;
        while (!ct.IsCancellationRequested)
        {
            var started = Stopwatch.StartNew();
            Exception? error = null;
            try
            {
                await run().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                error = ex;
            }
            if (ct.IsCancellationRequested) return;
            if (started.Elapsed > settled) wait = first;
            ended(error, wait);
            try
            {
                await Task.Delay(wait, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            wait = TimeSpan.FromTicks(Math.Min(wait.Ticks * 2, most.Ticks));
        }
    }
}
