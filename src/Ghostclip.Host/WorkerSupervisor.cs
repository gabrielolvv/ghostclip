using System.Diagnostics;
using System.IO.Pipes;
using Ghostclip.Core;
using Serilog;

namespace Ghostclip.Host;

/// <summary>
/// Starts the capture worker, talks to it over a named pipe and restarts it if
/// it crashes or stops answering. The buffer lives on disk, so a restarted
/// worker picks up where the old one stopped.
/// </summary>
internal sealed class WorkerSupervisor(ILogger log) : IAsyncDisposable
{
    private static readonly TimeSpan HeartbeatTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

    private readonly CancellationTokenSource _cts = new();
    private volatile GhostclipConfig _config = new();
    private volatile IpcChannel? _channel;
    private Process? _process;
    private Task? _loop;

    /// <summary>Raised on a thread-pool thread for every heartbeat.</summary>
    public event Action<WorkerStatus>? StatusChanged;

    /// <summary>Raised on a thread-pool thread. The flag says the worker can't record until the config changes.</summary>
    public event Action<string, bool>? ErrorReported;

    public void Start(GhostclipConfig config)
    {
        _config = ForWorker(config);
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    // The worker runs without culture data, so it can't tell what Windows speaks: it gets the language already decided.
    private static GhostclipConfig ForWorker(GhostclipConfig config) =>
        config with { Language = UiText.Current };

    private volatile IpcMessage _foreground = new() { Type = IpcType.Foreground, Game = ClipNaming.FallbackGame };

    /// <summary>Tells the worker which game is in front, for game-only audio and per-game mic mute.</summary>
    public void SetForeground(string game, uint processId)
    {
        _foreground = new IpcMessage { Type = IpcType.Foreground, Game = game, ProcessId = processId };
        if (_channel is { } channel)
        {
            _ = SendQuietlyAsync(channel, _foreground);
        }
    }

    private volatile IpcMessage _microphone = new() { Type = IpcType.Microphone };

    /// <summary>Tells the worker whether the mute hotkey muted the microphone track; a restarted worker hears it again.</summary>
    public void SetMicrophoneMuted(bool muted)
    {
        _microphone = new IpcMessage { Type = IpcType.Microphone, MicrophoneMuted = muted };
        if (_channel is { } channel)
        {
            _ = SendQuietlyAsync(channel, _microphone);
        }
    }

    private volatile IpcMessage _pause = new() { Type = IpcType.Pause };

    /// <summary>Tells the worker to stop recording and delete the buffer, or to go on; a restarted worker hears it before anything else.</summary>
    public void SetPaused(bool paused)
    {
        _pause = new IpcMessage { Type = IpcType.Pause, Paused = paused };
        if (_channel is { } channel)
        {
            _ = SendQuietlyAsync(channel, _pause);
        }
    }

    public void UpdateConfig(GhostclipConfig config)
    {
        _config = ForWorker(config);
        if (_channel is { } channel)
        {
            _ = SendQuietlyAsync(channel, new IpcMessage { Type = IpcType.Config, Config = _config });
        }
    }

    private Task LoopAsync(CancellationToken ct)
    {
        var exe = Path.Combine(AppContext.BaseDirectory, "Ghostclip.Worker.exe");
        string? told = null;
        return Supervision.KeepRunningAsync(async () =>
        {
            if (!File.Exists(exe))
            {
                throw new InvalidOperationException(L($"The capture worker is missing ({exe}). Reinstall Ghostclip.",
                    $"O processo de captura não foi encontrado ({exe}). Reinstale o Ghostclip.", $"No se encontró el proceso de captura ({exe}). Reinstala Ghostclip."));
            }
            await RunWorkerOnceAsync(exe, () => told = null, ct).ConfigureAwait(false);
        }, TimeSpan.FromSeconds(1), MaxBackoff, TimeSpan.FromMinutes(1), (error, wait) =>
        {
            log.Warning("Worker ended ({Error}); restarting in {Delay} s", error?.Message ?? "by itself", wait.TotalSeconds);
            StatusChanged?.Invoke(new WorkerStatus { State = WorkerState.Restarting });
            // Once, not on every try: it can last, as when an antivirus took the file.
            if (error is null || error.Message == told) return;
            told = error.Message;
            ErrorReported?.Invoke(error.Message, true);
        }, ct);
    }

    private async Task RunWorkerOnceAsync(string exe, Action started, CancellationToken ct)
    {
        var name = $"ghostclip-{Environment.ProcessId}-{Guid.NewGuid():N}";
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 65536, 65536);
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
        psi.ArgumentList.Add("--pipe");
        psi.ArgumentList.Add(name);
        using var process = StartWorker(psi);
        _process = process;
        log.Information("Worker started (pid {Pid})", process.Id);

        try
        {
            using (var connect = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                connect.CancelAfter(TimeSpan.FromSeconds(10));
                await server.WaitForConnectionAsync(connect.Token).ConfigureAwait(false);
            }

            await using var channel = new IpcChannel(server);
            // Before the config, which is what starts it recording.
            var pause = _pause;
            await channel.SendAsync(pause, ct).ConfigureAwait(false);
            await channel.SendAsync(new IpcMessage { Type = IpcType.Config, Config = _config }, ct).ConfigureAwait(false);
            await channel.SendAsync(_foreground, ct).ConfigureAwait(false);
            var microphone = _microphone;
            await channel.SendAsync(microphone, ct).ConfigureAwait(false);
            _channel = channel;
            started();
            // A press while this worker connected went nowhere: it must not stay unheard.
            if (!ReferenceEquals(microphone, _microphone)) await channel.SendAsync(_microphone, ct).ConfigureAwait(false);
            if (!ReferenceEquals(pause, _pause)) await channel.SendAsync(_pause, ct).ConfigureAwait(false);

            var lastMessage = Stopwatch.StartNew();
            using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var watch = Task.Run(async () =>
            {
                while (!watchdog.IsCancellationRequested)
                {
                    await Task.Delay(1000, watchdog.Token).ConfigureAwait(false);
                    if (lastMessage.Elapsed > HeartbeatTimeout)
                    {
                        log.Warning("Worker stopped answering for {Seconds:0} s; killing it", lastMessage.Elapsed.TotalSeconds);
                        Kill(process);
                        return;
                    }
                }
            }, watchdog.Token);

            try
            {
                while (await channel.ReceiveAsync(ct).ConfigureAwait(false) is { } message)
                {
                    lastMessage.Restart();
                    if (message.Type == IpcType.Status && message.Status is { } status)
                    {
                        StatusChanged?.Invoke(status);
                    }
                    else if (message.Type == IpcType.Error && message.Message is { } text)
                    {
                        log.Warning("Worker: {Message}", text);
                        ErrorReported?.Invoke(text, message.Fatal);
                    }
                }
            }
            catch (IOException)
            {
                // Worker died: the pipe broke.
            }
            await watchdog.CancelAsync().ConfigureAwait(false);
            try { await watch.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            log.Warning("Worker did not connect within 10 s");
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _channel = null;
            if (!ct.IsCancellationRequested) Kill(process);
            _process = null;
        }
    }

    // Windows can refuse for a moment, as when an antivirus is looking at the file: said, and tried again.
    private static Process StartWorker(ProcessStartInfo psi)
    {
        try
        {
            return Process.Start(psi) ?? throw new InvalidOperationException(L("Could not start the recorder.", "Não foi possível iniciar o gravador.", "No se pudo iniciar la grabadora."));
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            var reason = new System.ComponentModel.Win32Exception(ex.NativeErrorCode).Message;
            throw new InvalidOperationException(L($"Could not start the recorder: {reason}", $"Não foi possível iniciar o gravador: {reason}", $"No se pudo iniciar la grabadora: {reason}"), ex);
        }
    }

    /// <summary>Asks the worker to stop cleanly, then kills it if it doesn't.</summary>
    public async ValueTask DisposeAsync()
    {
        var process = _process;
        if (_channel is { } channel)
        {
            await SendQuietlyAsync(channel, new IpcMessage { Type = IpcType.Shutdown }).ConfigureAwait(false);
        }
        if (process is not null && !process.HasExited)
        {
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await process.WaitForExitAsync(wait.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { Kill(process); }
        }
        await _cts.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { }
        }
        _cts.Dispose();
    }

    private static void Kill(Process process)
    {
        try { process.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    private async Task SendQuietlyAsync(IpcChannel channel, IpcMessage message)
    {
        try
        {
            await channel.SendAsync(message).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            log.Debug("Could not reach the worker: {Error}", ex.Message);
        }
    }
}
