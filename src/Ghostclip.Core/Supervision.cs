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
}
