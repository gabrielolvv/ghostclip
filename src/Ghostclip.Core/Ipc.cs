using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ghostclip.Core;

/// <summary>Message types on the host/worker pipe.</summary>
public static class IpcType
{
    /// <summary>Host → worker: the config to record with. Sent on connect and on every change.</summary>
    public const string Config = "config";

    /// <summary>Host → worker: stop recording and exit.</summary>
    public const string Shutdown = "shutdown";

    /// <summary>Host → worker: the foreground game changed. Drives game-only audio and per-game mic mute.</summary>
    public const string Foreground = "foreground";

    /// <summary>Host → worker: the mute hotkey muted or unmuted the microphone track.</summary>
    public const string Microphone = "microphone";

    /// <summary>Host → worker: stop recording and delete the buffer, or go on. Sent before the config, so a restarted worker records nothing first.</summary>
    public const string Pause = "pause";

    /// <summary>Worker → host: heartbeat, every second. Silence means the worker hung.</summary>
    public const string Status = "status";

    /// <summary>Worker → host: something the user should know about.</summary>
    public const string Error = "error";
}

[JsonConverter(typeof(JsonStringEnumConverter<WorkerState>))]
public enum WorkerState { Starting, Probing, Recording, Restarting, Stopped, WaitingForDesktop, Paused }

public sealed record WorkerStatus
{
    public WorkerState State { get; set; }
    public string? Encoder { get; set; }
    public long Frames { get; set; }
    public double Fps { get; set; }
    public long Dropped { get; set; }
    public long Duplicated { get; set; }
    public bool Audio { get; set; }

    /// <summary>What the main audio track is recording right now ("system", "game: Elden Ring").</summary>
    public string? AudioRoute { get; set; }

    public bool Microphone { get; set; }

    /// <summary>There is a microphone track and it records silence (the mute hotkey or the game's profile).</summary>
    public bool MicrophoneMuted { get; set; }

    /// <summary>Discord is running and recorded on its own track.</summary>
    public bool Discord { get; set; }

    /// <summary>
    /// Names the recorder run (FFmpeg start) the segments come from: it changes on every restart, even one
    /// too quick for a status in between to say so. Null from a worker older than this field.
    /// </summary>
    public string? RunId { get; set; }

    /// <summary>The first segment number of that run.</summary>
    public long RunStart { get; set; }
}

public sealed record IpcMessage
{
    public required string Type { get; init; }
    public GhostclipConfig? Config { get; set; }
    public WorkerStatus? Status { get; set; }
    public string? Message { get; set; }

    /// <summary>On a foreground message: the game's name and process id (0 for the desktop).</summary>
    public string? Game { get; set; }
    public uint ProcessId { get; set; }

    /// <summary>On a microphone message: muted by the hotkey.</summary>
    public bool MicrophoneMuted { get; set; }

    /// <summary>On a pause message: recording stays stopped until told otherwise.</summary>
    public bool Paused { get; set; }

    /// <summary>On an error: the worker can't record until the config changes.</summary>
    public bool Fatal { get; set; }
}

/// <summary>Newline-delimited JSON over a pipe. Writes are serialized; reads come from one loop.</summary>
public sealed class IpcChannel : IAsyncDisposable
{
    private readonly Stream _stream;
    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public IpcChannel(Stream stream)
    {
        _stream = stream;
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        _reader = new StreamReader(stream, utf8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        _writer = new StreamWriter(stream, utf8, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
    }

    public async Task SendAsync(IpcMessage message, CancellationToken ct = default)
    {
        var line = JsonSerializer.Serialize(message, CoreJson.Default.IpcMessage);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _writer.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// The next message, or null when the other side closed the pipe. One that can't be read, as when the other side died
    /// in the middle of it, is an <see cref="IOException"/>: the pipe broke.
    /// </summary>
    public async Task<IpcMessage?> ReceiveAsync(CancellationToken ct = default)
    {
        while (true)
        {
            var line = await _reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null) return null;
            if (line.Length == 0) continue;
            try
            {
                return JsonSerializer.Deserialize(line, CoreJson.Default.IpcMessage) ?? throw new JsonException("Empty IPC message.");
            }
            catch (JsonException ex)
            {
                throw new IOException($"A message that can't be read: {ex.Message}", ex);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _reader.Dispose();
        try
        {
            await _writer.DisposeAsync().ConfigureAwait(false);
            await _stream.DisposeAsync().ConfigureAwait(false);
        }
        catch (IOException)
        {
            // The peer is gone (crashed or exited): there is nothing left to flush to.
        }
        _writeLock.Dispose();
    }
}
