using System.Diagnostics;
using System.IO.Pipes;
using System.Threading.Channels;
using Ghostclip.Core;

namespace Ghostclip.Worker.Tests;

/// <summary>
/// The recorder's own process, Ghostclip.Worker.exe, talked to over its pipe as the tray does (WorkerSupervisor).
/// It keeps its log and settings in this user's GhostclipData, and with a GPU it would record the screen, so it only
/// runs where GHOSTCLIP_WORKER_EXE says to: CI, which has neither. Elsewhere the tests are skipped.
/// </summary>
internal sealed class RealWorker : IAsyncDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private readonly NamedPipeServerStream _pipe;
    private readonly IpcChannel _channel;
    private readonly Process _process;
    private readonly Channel<IpcMessage> _heard = Channel.CreateUnbounded<IpcMessage>();

    private RealWorker(NamedPipeServerStream pipe, IpcChannel channel, Process process)
    {
        (_pipe, _channel, _process) = (pipe, channel, process);
        _ = Task.Run(ListenAsync);
    }

    public static string? Exe => Environment.GetEnvironmentVariable("GHOSTCLIP_WORKER_EXE") is { Length: > 0 } exe ? exe : null;

    public static void SkipWithout() => Assert.SkipWhen(Exe is null, "GHOSTCLIP_WORKER_EXE isn't set");

    /// <summary>Every state it said it was in, in order.</summary>
    public List<WorkerState> States { get; } = [];

    public static async Task<RealWorker> StartAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var name = $"ghostclip-test-{Guid.NewGuid():N}";
        var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 65536, 65536);
        var process = Process.Start(new ProcessStartInfo(Exe!, ["--pipe", name]) { UseShellExecute = false, CreateNoWindow = true })!;
        await pipe.WaitForConnectionAsync(ct).WaitAsync(Patience, ct);
        return new RealWorker(pipe, new IpcChannel(pipe), process);
    }

    public Task SendAsync(IpcMessage message) => _channel.SendAsync(message, TestContext.Current.CancellationToken);

    /// <summary>What the tray sends as it connects: whether recording is paused, and then the settings.</summary>
    public async Task ConfigureAsync(GhostclipConfig config, bool paused = false)
    {
        await SendAsync(new IpcMessage { Type = IpcType.Pause, Paused = paused });
        await SendAsync(new IpcMessage { Type = IpcType.Config, Config = config });
    }

    /// <summary>The next message like this one, passing over the others.</summary>
    public async Task<IpcMessage> HearAsync(Func<IpcMessage, bool> wanted, string what, TimeSpan? patience = null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(patience ?? Patience);
        try
        {
            while (true)
            {
                var message = await _heard.Reader.ReadAsync(limit.Token);
                if (message.Type == IpcType.Status && message.Status is { } status && (States.Count == 0 || States[^1] != status.State)) States.Add(status.State);
                if (wanted(message)) return message;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ChannelClosedException)
        {
            throw new Xunit.Sdk.XunitException($"Never heard {what}. States: {string.Join(", ", States)}. Running: {!_process.HasExited}.");
        }
    }

    public Task<IpcMessage> HearStateAsync(WorkerState state) =>
        HearAsync(m => m.Type == IpcType.Status && m.Status?.State == state, $"that it is {state}");

    public Task<IpcMessage> HearErrorAsync(string text) =>
        HearAsync(m => m.Type == IpcType.Error && m.Message?.Contains(text, StringComparison.Ordinal) == true, $"\"{text}\"");

    /// <summary>Lets go of the pipe, as a tray that crashed.</summary>
    public void HangUp() => _pipe.Dispose();

    public async Task<int> ExitCodeAsync()
    {
        await _process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(Patience, TestContext.Current.CancellationToken);
        return _process.ExitCode;
    }

    private async Task ListenAsync()
    {
        try
        {
            while (await _channel.ReceiveAsync() is { } message) _heard.Writer.TryWrite(message);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
        }
        _heard.Writer.TryComplete();
    }

    public async ValueTask DisposeAsync()
    {
        try { _process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        await _pipe.DisposeAsync();
        _process.Dispose();
    }
}
