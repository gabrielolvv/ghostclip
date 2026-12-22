using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Ghostclip.Core;
using Serilog;

namespace Ghostclip.Host.Library;

/// <summary>
/// A clip's details, waveform peaks, keyframes and thumbnail, made once and
/// cached in Data\Thumbs under a key that changes with the file. Only for
/// clips the page shows, two at a time, at below-normal priority. The waveform
/// comes last: it takes reading through the file, and nothing else needs it.
/// </summary>
internal sealed class ClipMetaService(GhostclipPaths paths, ClipTools tools, ILogger log)
{
    private readonly SemaphoreSlim _gate = new(2);
    private readonly SemaphoreSlim _waveGate = new(1);
    private readonly SemaphoreSlim _trackGate = new(1);
    private readonly ConcurrentDictionary<string, ClipMeta> _outlines = new();
    // Tracks being taken out and waveforms being read, by clip, to stop when the clip is about to go or move: FFmpeg
    // holds it open.
    private readonly Dictionary<string, List<Run>> _runs = new(StringComparer.OrdinalIgnoreCase);

    public string ThumbsDir { get; } = Path.Combine(paths.DataDir, "Thumbs");

    /// <param name="coverAt">The second people picked for its card; null for the automatic one.</param>
    /// <param name="early">Told what is known before the waveform, which takes reading through the file: minutes, for a
    /// session of hours on a hard disk, that trimming doesn't have to wait for.</param>
    public async Task<(ClipMeta Meta, string? ThumbFile)> GetAsync(string clip, CancellationToken ct, double? coverAt = null,
        IProgress<(ClipMeta Meta, string? ThumbFile)>? early = null)
    {
        var info = new FileInfo(clip);
        var key = ClipMedia.CacheKey(clip, info.Length, info.LastWriteTimeUtc);
        var metaFile = Path.Combine(ThumbsDir, key + ".json");
        var thumb = Path.Combine(ThumbsDir, ClipMedia.ThumbName(key, coverAt));
        var cached = ReadCached(metaFile);
        if (cached is not null && File.Exists(thumb))
        {
            // Seen again: kept out of the cache pruning for another 90 days.
            ClipMedia.Touch(metaFile, DateTime.UtcNow);
            ClipMedia.Touch(thumb, DateTime.UtcNow);
            return (cached, thumb);
        }

        ClipMeta outline;
        string? shown;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(ThumbsDir);
            outline = cached ?? await ReadOutlineAsync(clip, key, info.Length, ct).ConfigureAwait(false);
            shown = await MakeThumbnailAsync(clip, thumb, outline, coverAt, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
        if (cached is not null) return (cached, shown);

        if (outline.AudioTracks > 0) early?.Report((outline, shown));
        // One at a time, and apart from the rest: the other cards don't wait for a long one's.
        await _waveGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Asked for twice, the second finds it made.
            if (ReadCached(metaFile) is { } made) return (made, shown);
            ProcessResult? peaks = null;
            if (outline.AudioTracks > 0)
            {
                try
                {
                    // astats prints at info level, to stderr.
                    peaks = await HoldingAsync(clip, track: false, stop => ProcessRunner.RunAsync(tools.Ffmpeg(),
                        FfmpegArgs.AudioPeaks(clip, ClipMedia.SamplesPerPeak(outline.Duration)),
                        FfmpegArgs.ReadTimeout(info.Length), ProcessPriorityClass.BelowNormal, stop), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // Let go of for the clip to be deleted, renamed or moved: without a waveform, and not cached as such.
                    return (outline, shown);
                }
            }
            // Throws on a failed or timed-out reading, so nothing partial is cached.
            var meta = ClipMedia.WithPeaks(outline, peaks);
            await WriteAtomicallyAsync(metaFile, JsonSerializer.Serialize(meta, LibraryJson.Default.ClipMeta), ct).ConfigureAwait(false);
            _outlines.TryRemove(key, out _);
            return (meta, shown);
        }
        finally
        {
            _waveGate.Release();
        }
    }

    /// <summary>A clip's details without its waveform: what cutting it needs, and soon.</summary>
    public async Task<ClipMeta> OutlineAsync(string clip, CancellationToken ct)
    {
        var info = new FileInfo(clip);
        var key = ClipMedia.CacheKey(clip, info.Length, info.LastWriteTimeUtc);
        if (ReadCached(Path.Combine(ThumbsDir, key + ".json")) is { } cached) return cached;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await ReadOutlineAsync(clip, key, info.Length, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    // Kept while its waveform is being read, for what is asked of the clip meanwhile.
    private async Task<ClipMeta> ReadOutlineAsync(string clip, string key, long bytes, CancellationToken ct)
    {
        if (_outlines.TryGetValue(key, out var known)) return known;
        var probe = await tools.ProbeAsync(clip, ct).ConfigureAwait(false);
        var keys = Mp4Index.Keyframes(clip) ?? ClipMedia.KeyframesFrom(await ProcessRunner.RunAsync(tools.Ffprobe(), FfmpegArgs.Keyframes(clip),
            FfmpegArgs.ReadTimeout(bytes), ProcessPriorityClass.BelowNormal, ct).ConfigureAwait(false));
        var outline = ClipMedia.Outline(probe.Duration, probe.Height, probe.Fps, probe.AudioTracks, probe.VideoCodec, keys,
            probe.AudioTitles.Count > 0 ? probe.AudioTitles : null);
        _outlines[key] = outline;
        return outline;
    }

    // A clip works without a thumbnail; a failed one is tried again the next time it is asked for.
    private async Task<string?> MakeThumbnailAsync(string clip, string thumb, ClipMeta meta, double? coverAt, CancellationToken ct)
    {
        if (File.Exists(thumb)) return thumb;
        var part = $"{thumb}.{Guid.NewGuid():N}.part";
        ProcessResult shot;
        try
        {
            shot = await ProcessRunner.RunAsync(tools.Ffmpeg(), FfmpegArgs.Thumbnail(clip, part, coverAt is { } at ? FfmpegArgs.FrameSeek(at, meta.Fps) : meta.Duration / 3),
                TimeSpan.FromSeconds(30), ProcessPriorityClass.BelowNormal, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryDelete(part);
            throw;
        }
        if (!shot.Succeeded || !File.Exists(part))
        {
            log.Warning("No thumbnail for {Clip}: {Error}", clip, shot.TimedOut ? "timed out" : shot.FirstError);
            TryDelete(part);
            return null;
        }
        File.Move(part, thumb, overwrite: true);
        return thumb;
    }

    /// <summary>
    /// A clip's audio track <paramref name="track"/> on its own, made once by stream copy and cached beside its details,
    /// for the player to play beside the video, which plays the first track only.
    /// </summary>
    public async Task<string> TrackFileAsync(string clip, int track, CancellationToken ct)
    {
        var info = new FileInfo(clip);
        var key = ClipMedia.CacheKey(clip, info.Length, info.LastWriteTimeUtc);
        var file = Path.Combine(ThumbsDir, ClipMedia.TrackName(key, track));
        if (File.Exists(file))
        {
            ClipMedia.Touch(file, DateTime.UtcNow);
            return file;
        }

        return await HoldingAsync(clip, track: true, stop => ExtractTrackAsync(clip, track, file, stop), ct).ConfigureAwait(false);
    }

    // Work that holds a clip open for a while, which StopAsync can end.
    private async Task<T> HoldingAsync<T>(string clip, bool track, Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        var run = new Run(track);
        lock (_runs)
        {
            if (!_runs.TryGetValue(clip, out var runs)) _runs[clip] = runs = [];
            runs.Add(run);
        }
        try
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, run.Stop.Token);
            return await work(stop.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (_runs)
            {
                if (_runs.TryGetValue(clip, out var runs) && runs.Remove(run) && runs.Count == 0) _runs.Remove(clip);
            }
            run.Done.TrySetResult();
        }
    }

    /// <summary>
    /// Stops what holds these clips open, tracks being taken out and waveforms being read, and waits for FFmpeg to let go
    /// of them: for clips about to be deleted, renamed or moved.
    /// </summary>
    public Task LetGoAsync(IEnumerable<string> clips) => StopAsync(clips, tracksOnly: false);

    /// <summary>Stops the tracks being taken out of a clip the player left before they were ready.</summary>
    public Task StopTracksAsync(string clip) => StopAsync([clip], tracksOnly: true);

    private async Task StopAsync(IEnumerable<string> clips, bool tracksOnly)
    {
        var runs = new List<Run>();
        lock (_runs)
        {
            foreach (var clip in clips)
            {
                if (_runs.TryGetValue(clip, out var those)) runs.AddRange(those.Where(r => r.Track || !tracksOnly));
            }
        }
        if (runs.Count == 0) return;
        foreach (var run in runs) run.Stop.Cancel();
        try
        {
            // FFmpeg is killed and waited for (ProcessRunner): once each has ended, the file is free.
            await Task.WhenAll(runs.Select(r => r.Done.Task)).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            log.Warning("A clip was still being read after 10 s");
        }
    }

    // One at a time, and on a gate of their own: a session's tracks take a while, and the cards' details mustn't wait
    // for them. A second request for the same track waits here and finds it made.
    private async Task<string> ExtractTrackAsync(string clip, int track, string file, CancellationToken ct)
    {
        await _trackGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (File.Exists(file))
            {
                ClipMedia.Touch(file, DateTime.UtcNow);
                return file;
            }
            Directory.CreateDirectory(ThumbsDir);
            var part = $"{file}.{Guid.NewGuid():N}.part";
            ProcessResult r;
            try
            {
                // About the time it takes to read the file: a session of hours on a slow disk takes a while.
                var time = FfmpegArgs.ReadTimeout(new FileInfo(clip).Length);
                r = await ProcessRunner.RunAsync(tools.Ffmpeg(), FfmpegArgs.ExtractTrack(clip, part, track),
                    time > TimeSpan.FromMinutes(10) ? time : TimeSpan.FromMinutes(10), ProcessPriorityClass.BelowNormal, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                TryDelete(part);
                throw;
            }
            if (!r.Succeeded || !File.Exists(part))
            {
                TryDelete(part);
                throw new InvalidOperationException($"Track {track} of {Path.GetFileName(clip)}: {(r.TimedOut ? "timed out" : r.FirstError)}");
            }
            File.Move(part, file, overwrite: true);
            log.Information("Track {Track} of {Clip} for the player: {File}", track, clip, file);
            return file;
        }
        finally
        {
            _trackGate.Release();
        }
    }

    // Not disposed: StopAsync may cancel one just as it ends.
    private sealed class Run(bool track)
    {
        public bool Track => track;
        public CancellationTokenSource Stop { get; } = new();
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static ClipMeta? ReadCached(string metaFile)
    {
        try
        {
            return File.Exists(metaFile) ? JsonSerializer.Deserialize(File.ReadAllText(metaFile), LibraryJson.Default.ClipMeta) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }

    // Two requests for the same clip can race; each writes its own temporary file and the last move wins.
    private static async Task WriteAtomicallyAsync(string path, string text, CancellationToken ct)
    {
        var temp = $"{path}.{Environment.ProcessId}.{Environment.CurrentManagedThreadId}.tmp";
        try
        {
            await File.WriteAllTextAsync(temp, text, ct).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
