using System.Globalization;
using System.Text;

namespace Ghostclip.Core;

/// <summary>Resolved capture parameters: no Auto values left.</summary>
public sealed record CaptureSettings(
    EncoderKind Encoder,
    EncoderInput Input,
    VideoCodec Codec,
    int Monitor,
    int Fps,
    int BitrateMbps,
    int OutputHeight,
    int QsvAsyncDepth,
    bool LowPower = true,
    CaptureMethod Capture = CaptureMethod.DesktopDuplication,
    long MonitorHandle = 0)
{
    /// <param name="monitorHandle">The HMONITOR of Desktop Duplication output <see cref="GhostclipConfig.Monitor"/>
    /// (0: unknown). Graphics Capture records it, so both methods record the same screen.</param>
    public static CaptureSettings From(GhostclipConfig config, EncoderKind encoder, EncoderInput input, long monitorHandle = 0) => new(
        encoder, input, config.Codec, config.Monitor, config.Fps, config.BitrateMbps,
        config.OutputHeight, config.QsvAsyncDepth, Capture: config.Capture,
        MonitorHandle: config.Capture == CaptureMethod.GraphicsCapture ? monitorHandle : 0);

    public string EncoderName =>
        $"{(Codec == VideoCodec.H264 ? "h264" : "hevc")}_{Encoder.ToString().ToLowerInvariant()}";

    public string Describe() =>
        $"{EncoderName} ({Input.ToString().ToLowerInvariant()}{(Capture == CaptureMethod.GraphicsCapture ? ", graphics capture" : "")})";
}

/// <summary>Builds FFmpeg command lines. Kept pure so the exact flags are unit tested.</summary>
public static class FfmpegArgs
{
    public const int AudioSampleRate = 48000;
    public const int AudioChannels = 2;
    public const int AudioBytesPerFrame = AudioChannels * sizeof(float);

    /// <summary>Hardware device setup, capture filter and encoder flags.</summary>
    public static (string[] Init, string Filter, string[] Codec) Video(CaptureSettings s)
    {
        if (s.Encoder == EncoderKind.Auto || s.Input == EncoderInput.Auto)
        {
            throw new ArgumentException("Encoder and input must be resolved before building arguments.", nameof(s));
        }

        // Both capture at the clip rate, never at the monitor's refresh rate, and hand over D3D11 BGRA frames.
        // Graphics Capture's own monitor_idx counts monitors in another order than Desktop Duplication's
        // outputs, so it gets the output's monitor when the worker could find it. Only the low 32 bits of a
        // USER handle count, and FFmpeg parses the option through a double: a sign-extended one would round.
        var filter = new StringBuilder(s.Capture != CaptureMethod.GraphicsCapture
            ? Inv($"ddagrab=output_idx={s.Monitor}:framerate={s.Fps}")
            : s.MonitorHandle != 0
                ? Inv($"gfxcapture=hmonitor={unchecked((uint)s.MonitorHandle)}:max_framerate={s.Fps}:capture_cursor=1")
                : Inv($"gfxcapture=monitor_idx={s.Monitor}:max_framerate={s.Fps}:capture_cursor=1"));
        var nv12 = s.Input == EncoderInput.Nv12 || s.OutputHeight > 0;
        if (s.Input == EncoderInput.Memory)
        {
            // One copy of each frame to system memory. NVENC and AMF take BGRA as it is and convert
            // the colors on the GPU, so the CPU only copies; scaling down here is done by the CPU.
            filter.Append(",hwdownload,format=bgra");
            if (s.OutputHeight > 0) filter.Append(Inv($",scale=-2:{s.OutputHeight}"));
        }
        else if (s.Encoder == EncoderKind.Qsv)
        {
            filter.Append(",hwmap=derive_device=qsv,format=qsv");
            if (nv12)
            {
                filter.Append(",vpp_qsv=format=nv12");
                if (s.OutputHeight > 0) filter.Append(Inv($":w=-1:h={s.OutputHeight}"));
            }
        }
        else if (nv12)
        {
            filter.Append(",scale_d3d11=format=nv12");
            if (s.OutputHeight > 0) filter.Append(Inv($":width=-2:height={s.OutputHeight}"));
        }

        var gop = s.Fps * GhostclipConfig.SegmentSeconds;
        var rate = Inv($"{s.BitrateMbps}M");
        // Constant bitrate keeps the disk buffer size predictable. A fixed GOP of
        // exactly one segment, no B-frames and forced IDRs make every segment
        // start on a keyframe that decodes on its own.
        var codec = new List<string>
        {
            "-r", Inv($"{s.Fps}"), "-fps_mode", "cfr", "-g", Inv($"{gop}"), "-bf", "0",
            "-b:v", rate, "-maxrate", rate, "-bufsize", rate,
            "-c:v", s.EncoderName,
        };
        var forceKey = new[] { "-force_key_frames", Inv($"expr:gte(t,n_forced*{GhostclipConfig.SegmentSeconds})") };
        switch (s.Encoder)
        {
            case EncoderKind.Nvenc:
                // p1 + ll: the lightest load on the NVENC block.
                codec.AddRange(["-preset", "p1", "-tune", "ll", "-rc", "cbr", "-no-scenecut", "1", "-forced-idr", "1"]);
                codec.AddRange(forceKey);
                break;
            case EncoderKind.Amf:
                codec.AddRange(["-usage", "lowlatency", "-quality", "speed", "-rc", "cbr", "-forced_idr", "1"]);
                // Only hevc_amf has this option; h264_amf ignores it with a warning.
                if (s.Codec == VideoCodec.Hevc) codec.AddRange(["-header_insertion_mode", "idr"]);
                // The GOP alone gave no keyframe at all on a Radeon RX 6600, so the segment muxer
                // never cut and the buffer was one ever-growing file: force them like the others.
                codec.AddRange(forceKey);
                break;
            case EncoderKind.Qsv:
                codec.AddRange(["-preset", "veryfast", "-forced_idr", "1", "-async_depth", Inv($"{s.QsvAsyncDepth}")]);
                if (s.Codec == VideoCodec.H264) codec.AddRange(["-look_ahead", "0"]);
                // low_power uses the fixed-function encoder (VDENC) instead of the
                // GPU's execution units, which an iGPU shares with the game.
                if (s.LowPower) codec.AddRange(["-low_power", "1"]);
                codec.AddRange(forceKey);
                break;
        }

        return (["-init_hw_device", "d3d11va=gc", "-filter_hw_device", "gc"], filter.ToString(), codec.ToArray());
    }

    /// <summary>Encodes a few captured frames into the null muxer. Nothing touches the disk.</summary>
    public static IReadOnlyList<string> Probe(CaptureSettings s, int frames)
    {
        var (init, filter, codec) = Video(s);
        return [
            "-hide_banner", "-nostdin", "-loglevel", "error", .. init,
            "-filter_complex", filter, "-frames:v", Inv($"{frames}"), .. codec,
            "-f", "null", "-",
        ];
    }

    /// <summary>
    /// The recorder: capture, encode, and 2 s MPEG-TS segments numbered from
    /// <paramref name="startNumber"/>. Progress goes to stdout as key=value lines.
    /// Each audio track (game or system audio, microphone) arrives as raw float
    /// PCM on its own named pipe and becomes its own AAC track.
    /// </summary>
    public static IReadOnlyList<string> Record(CaptureSettings s, string bufferDir, long startNumber, IReadOnlyList<string> audioPipes, int audioOffsetMs)
    {
        var (init, filter, codec) = Video(s);
        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "warning", "-nostats", "-progress", "pipe:1", "-stats_period", "1",
        };
        args.AddRange(init);
        foreach (var pipe in audioPipes)
        {
            args.AddRange(["-thread_queue_size", "512"]);
            if (audioOffsetMs != 0) args.AddRange(["-itsoffset", Inv($"{audioOffsetMs / 1000.0:0.000}")]);
            args.AddRange([
                "-f", "f32le", "-ar", Inv($"{AudioSampleRate}"), "-ac", Inv($"{AudioChannels}"), "-i", pipe,
            ]);
        }
        args.AddRange(["-filter_complex", filter + "[v]", "-map", "[v]"]);
        for (var i = 0; i < audioPipes.Count; i++)
        {
            args.AddRange(["-map", Inv($"{i}:a")]);
        }
        if (audioPipes.Count > 0)
        {
            args.AddRange(["-c:a", "aac", "-b:a", "160k"]);
        }
        args.AddRange(codec);
        // Half a frame of slack lets the cut land exactly on the forced keyframe.
        var delta = 1.0 / (2 * s.Fps);
        args.AddRange([
            "-f", "segment",
            "-segment_time", Inv($"{GhostclipConfig.SegmentSeconds}"),
            "-segment_time_delta", Inv($"{delta:0.00000}"),
            "-segment_format", "mpegts",
            "-segment_start_number", Inv($"{startNumber}"),
            "-reset_timestamps", "0",
            Path.Combine(bufferDir, SegmentRing.FfmpegPattern),
        ]);
        return args;
    }

    /// <summary>
    /// Joins a snapshot into an MP4 by stream copy. The concat demuxer (rather
    /// than the concat protocol) rebases each file's timestamps, so a clip that
    /// spans a worker restart still has monotonic timestamps. With an audio lead
    /// the list is read twice, video from one and audio shifted from the other
    /// (see <see cref="AudioSync"/>).
    /// </summary>
    public static IReadOnlyList<string> Remux(string concatListPath, string outputPath, int audioLeadMs = 0, IReadOnlyList<string>? audioTitles = null)
    {
        var args = new List<string> { "-hide_banner", "-nostdin", "-loglevel", "error", "-y" };
        if (audioLeadMs == 0)
        {
            args.AddRange(["-f", "concat", "-safe", "0", "-i", concatListPath, "-map", "0"]);
        }
        else
        {
            args.AddRange([
                "-f", "concat", "-safe", "0", "-i", concatListPath,
                "-itsoffset", Inv($"{-audioLeadMs / 1000.0:0.000}"),
                "-f", "concat", "-safe", "0", "-i", concatListPath,
                "-map", "0:v", "-map", "1:a?",
            ]);
        }
        args.AddRange(["-c", "copy", "-avoid_negative_ts", "make_zero"]);
        // Names the tracks, so a player shows "Game" and "Microphone" to pick from.
        // MP4 keeps the name in handler_name; title is for players that read it elsewhere.
        for (var i = 0; i < (audioTitles?.Count ?? 0); i++)
        {
            var key = Inv($"-metadata:s:a:{i}");
            args.AddRange([key, $"handler_name={audioTitles![i]}", key, $"title={audioTitles[i]}"]);
        }
        args.AddRange(["-f", "mp4", outputPath]);
        return args;
    }

    /// <summary>
    /// Cuts by stream copy: no re-encode, done in about the time it takes to
    /// copy the file. The cut starts at the keyframe at or before
    /// <paramref name="startSeconds"/>, so with 2 s GOPs it can start up to 2 s early.
    /// </summary>
    public static IReadOnlyList<string> Trim(string input, string output, double startSeconds, double endSeconds) =>
    [
        "-hide_banner", "-nostdin", "-loglevel", "error", "-y",
        // The start is a keyframe time from the library (8.233333 at 60 fps): rounded to
        // milliseconds it would fall just before the keyframe and cut from the one before.
        "-ss", Inv($"{startSeconds:0.000000}"), "-to", Inv($"{endSeconds:0.000}"), "-i", input,
        "-map", "0", "-c", "copy", "-avoid_negative_ts", "make_zero", "-movflags", "+faststart",
        "-f", "mp4", output,
    ];

    /// <summary>
    /// One frame of the monitor as a JPEG. Its own Desktop Duplication, beside the
    /// recorder's (Windows allows several), so the picture is the screen itself rather
    /// than a frame of the encoded clip. 4:4:4 at quality 2: small text stays sharp.
    /// The minimal FFmpeg has no PNG encoder.
    /// </summary>
    public static IReadOnlyList<string> Screenshot(int monitor, string output) =>
    [
        "-hide_banner", "-nostdin", "-loglevel", "error",
        "-init_hw_device", "d3d11va=gc", "-filter_hw_device", "gc",
        "-filter_complex", Inv($"ddagrab=output_idx={monitor}:framerate=30,hwdownload,format=bgra,format=yuvj444p"),
        "-frames:v", "1", "-c:v", "mjpeg", "-q:v", "2", "-f", "image2", "-update", "1", "-y", output,
    ];

    /// <summary>One frame as a small JPEG for the library. Seeking before the input decodes from the nearest keyframe only.</summary>
    public static IReadOnlyList<string> Thumbnail(string input, string output, double atSeconds) =>
    [
        "-hide_banner", "-nostdin", "-loglevel", "error", "-y",
        "-ss", Inv($"{atSeconds:0.000}"), "-i", input,
        "-frames:v", "1", "-vf", "scale=480:-2", "-q:v", "4", "-f", "image2", output,
    ];

    /// <summary>
    /// Prints the peak level of each bucket of the first audio track
    /// (<see cref="ClipMedia.ParsePeaks"/>). Audio only, resampled down: no video is decoded.
    /// </summary>
    public static IReadOnlyList<string> AudioPeaks(string input, int samplesPerPeak) =>
    [
        "-hide_banner", "-nostdin", "-loglevel", "info", "-i", input, "-map", "0:a:0",
        "-af", Inv($"aresample=8000,asetnsamples=n={samplesPerPeak}:p=0,astats=metadata=1:reset=1,ametadata=mode=print:key=lavfi.astats.Overall.Peak_level"),
        "-f", "null", "-",
    ];

    /// <summary>ffprobe arguments listing video packets and their flags; "K" marks keyframes. Decodes nothing, but reads all of the file (<see cref="ReadTimeout"/>).</summary>
    public static IReadOnlyList<string> Keyframes(string input) =>
    [
        "-v", "error", "-select_streams", "v:0", "-show_entries", "packet=pts_time,flags", "-of", "csv=p=0", input,
    ];

    /// <summary>
    /// Re-encodes a clip to fit a size limit, on the hardware encoder. Several
    /// audio tracks are mixed into one, since Discord plays only the first.
    /// </summary>
    /// <param name="keep">The audio tracks to take; null takes them all, and none makes a silent copy.</param>
    /// <param name="volumes">Each track's volume by track number, 1 being as recorded and 2 the most; a missing one is 1.</param>
    /// <param name="level">The mix evened out to one steady loudness.</param>
    /// <param name="length">With <paramref name="start"/>, the part of the clip to take; 0 takes all of it.</param>
    public static IReadOnlyList<string> Compress(string input, string output, CompressionPlan plan, string encoderName, int audioTracks, IReadOnlyList<int>? keep = null, IReadOnlyList<double>? volumes = null, IReadOnlyList<int>? denoise = null, double fadeFor = 0, bool level = false, double start = 0, double length = 0)
    {
        var args = GpuInput(input, start, length);
        AddOneAudioTrack(args, audioTracks, keep, volumes, denoise, fadeFor, level);

        var vf = new List<string>();
        if (plan.Height > 0) vf.Add(Inv($"scale=-2:{plan.Height}"));
        if (plan.Fps > 0) vf.Add(Inv($"fps={plan.Fps}"));
        if (fadeFor > 0) vf.Add(Fade("fade", fadeFor));
        vf.Add("format=nv12");
        var rate = Inv($"{plan.VideoKbps}k");
        var gop = Inv($"{(plan.Fps > 0 ? plan.Fps : 60) * 2}");
        args.AddRange([
            "-vf", string.Join(',', vf),
            "-c:v", encoderName, "-b:v", rate, "-maxrate", rate, "-bufsize", Inv($"{plan.VideoKbps * 2}k"), "-g", gop,
            "-c:a", "aac", "-b:a", Inv($"{plan.AudioKbps}k"),
            "-movflags", "+faststart", "-f", "mp4", output,
        ]);
        return args;
    }

    /// <summary>
    /// A 9:16 copy for Shorts, TikTok and Reels: a part of the picture at 1080x1920, on the hardware encoder, at no
    /// more than 60 fps and at a rate they keep. Several audio tracks are mixed into one, since they play only the first.
    /// </summary>
    /// <param name="keep">The audio tracks to take; null takes them all, and none makes a silent copy.</param>
    /// <param name="volumes">Each track's volume by track number, 1 being as recorded and 2 the most; a missing one is 1.</param>
    /// <param name="cropAt">Where the part kept sits across the room it has: 0 at the left, 0.5 in the middle, 1 at the right.</param>
    public static IReadOnlyList<string> Vertical(string input, string output, string encoderName, int audioTracks, double sourceFps, IReadOnlyList<int>? keep = null, IReadOnlyList<double>? volumes = null, double cropAt = 0.5, IReadOnlyList<int>? denoise = null, double fadeFor = 0, bool level = false, double start = 0, double length = 0)
    {
        const int MaxFps = 60;
        const int VideoKbps = 12000;
        var args = GpuInput(input, start, length);
        AddOneAudioTrack(args, audioTracks, keep, volumes, denoise, fadeFor, level);
        var capped = sourceFps > MaxFps;
        var fps = capped || sourceFps <= 0 ? MaxFps : (int)Math.Round(sourceFps);
        args.AddRange([
            "-vf", VerticalCrop(cropAt) + ",scale=1080:1920" + (capped ? Inv($",fps={MaxFps}") : "") + (fadeFor > 0 ? "," + Fade("fade", fadeFor) : "") + ",format=nv12",
            "-c:v", encoderName, "-b:v", Inv($"{VideoKbps}k"), "-maxrate", Inv($"{VideoKbps}k"), "-bufsize", Inv($"{VideoKbps * 2}k"), "-g", Inv($"{fps * 2}"),
            "-c:a", "aac", "-b:a", "192k",
            "-movflags", "+faststart", "-f", "mp4", output,
        ]);
        return args;
    }

    // Decoded on the GPU, from the part asked for: seeking before the input re-encodes from that frame on.
    private static List<string> GpuInput(string input, double start, double length)
    {
        var args = new List<string> { "-hide_banner", "-nostdin", "-loglevel", "error", "-y", "-hwaccel", "d3d11va" };
        if (length > 0) args.AddRange(["-ss", Inv($"{start}"), "-t", Inv($"{length}")]);
        args.AddRange(["-i", input]);
        return args;
    }

    /// <summary>
    /// The part of a clip between the trim marks, for the copies that take it. Null for the whole clip: marks
    /// around all of it, as a clip opens, or marks with nothing between them.
    /// </summary>
    public static (double Start, double Length)? MarkedPart(double start, double end, double duration)
    {
        start = Math.Max(0, start);
        end = Math.Min(end, duration);
        if (end - start < 0.1) return null;
        if (start <= 0.05 && end >= duration - 0.05) return null;
        return (start, end - start);
    }

    private static string VerticalCrop(double cropAt)
    {
        const string Size = "crop='trunc(min(iw,ih*9/16)/2)*2':'trunc(min(ih,iw*16/9)/2)*2'";
        var at = Math.Clamp(cropAt, 0, 1);
        return at == 0.5 ? Size : Size + Inv($":'trunc((iw-ow)*{at:0.###}/2)*2':'(ih-oh)/2'");
    }

    /// <summary>
    /// Time to read a clip through (<see cref="Keyframes"/>): a minute, or what a hard disk takes at 20 MB/s, busy with
    /// the recorder, for a session of hours.
    /// </summary>
    public static TimeSpan ReadTimeout(long bytes) => TimeSpan.FromSeconds(Math.Max(60, bytes / (20.0 * 1024 * 1024)));

    /// <summary>
    /// Time to copy this much of a clip, which goes at about the speed of the disk, and twice with faststart: half an
    /// hour, or as long as it plays for a session of hours.
    /// </summary>
    public static TimeSpan CopyTimeout(double durationSeconds) => TimeSpan.FromSeconds(Math.Max(30 * 60, durationSeconds));

    /// <summary>Time for a vertical copy: a long session takes a while on the GPU at below-normal priority, with a game open.</summary>
    public static TimeSpan VerticalTimeout(double durationSeconds) => TimeSpan.FromSeconds(Math.Max(15 * 60, durationSeconds * 3));

    private static double TrackVolume(IReadOnlyList<double>? volumes, int track) =>
        volumes is not null && track < volumes.Count ? Math.Clamp(volumes[track], 0, 2) : 1;

    // What a track goes through, in this order: noise comes out at the level it was recorded at. Empty for none.
    private static string TrackFilter(int track, IReadOnlyList<double>? volumes, IReadOnlyList<int>? denoise)
    {
        var volume = TrackVolume(volumes, track);
        var noise = denoise is not null && denoise.Contains(track) ? "afftdn=nf=-30" : "";
        var level = volume != 1 ? Inv($"volume={volume:0.##}") : "";
        return noise.Length > 0 && level.Length > 0 ? noise + "," + level : noise + level;
    }

    // In and out over half a second, or a quarter of a short clip each way. fade or afade: they take the same options.
    private static string Fade(string filter, double duration)
    {
        var seconds = Math.Min(0.5, duration / 4);
        return Inv($"{filter}=t=in:st=0:d={seconds:0.###},{filter}=t=out:st={duration - seconds:0.###}:d={seconds:0.###}");
    }

    // One steady loudness, in a single pass. loudnorm works at 192 kHz, so it comes back to 48 kHz after.
    private const string EvenLoudness = "loudnorm=I=-16:TP=-1.5:LRA=11,aresample=48000";

    // The tracks into one, labelled [a]: one or more, with something to do. Then, for the mix as a whole: the
    // loudness evened out, what the caller adds, and the fade last, so evening out doesn't lift a fading end.
    private static string MixGraph(IReadOnlyList<int> tracks, IReadOnlyList<double>? volumes, IReadOnlyList<int>? denoise, double fadeFor = 0, string? then = null, bool level = false)
    {
        var fade = string.Join(',', new[] { level ? EvenLoudness : "", then ?? "", fadeFor > 0 ? Fade("afade", fadeFor) : "" }.Where(f => f.Length > 0));
        if (tracks.Count == 1)
        {
            var filter = TrackFilter(tracks[0], volumes, denoise);
            return Inv($"[0:a:{tracks[0]}]{(filter.Length > 0 && fade.Length > 0 ? filter + "," + fade : filter + fade)}[a]");
        }
        // Only a track with something to go through gets a filter, under a label of its own.
        var changed = tracks.Where(i => TrackFilter(i, volumes, denoise).Length > 0).ToList();
        var filters = string.Concat(changed.Select(i => Inv($"[0:a:{i}]{TrackFilter(i, volumes, denoise)}[v{i}];")));
        var inputs = string.Concat(tracks.Select(i => changed.Contains(i) ? Inv($"[v{i}]") : Inv($"[0:a:{i}]")));
        var mix = Inv($"{filters}{inputs}amix=inputs={tracks.Count}:duration=first:normalize=0");
        return fade.Length > 0 ? $"{mix}[m];[m]{fade}[a]" : mix + "[a]";
    }

    private static void AddOneAudioTrack(List<string> args, int audioTracks, IReadOnlyList<int>? keep, IReadOnlyList<double>? volumes, IReadOnlyList<int>? denoise, double fadeFor, bool level)
    {
        var tracks = ClipMedia.TracksToKeep(audioTracks, keep);
        if (tracks.Count > 1 || (tracks.Count == 1 && (fadeFor > 0 || level || TrackFilter(tracks[0], volumes, denoise).Length > 0)))
        {
            args.AddRange(["-filter_complex", MixGraph(tracks, volumes, denoise, fadeFor, level: level), "-map", "0:v:0", "-map", "[a]"]);
        }
        else if (tracks.Count == 1)
        {
            args.AddRange(["-map", "0:v:0", "-map", Inv($"0:a:{tracks[0]}?")]);
        }
        else
        {
            args.AddRange(["-map", "0:v:0", "-an"]);
        }
    }

    /// <summary>
    /// Where to seek for the frame the player is showing at <paramref name="at"/>. FFmpeg drops everything
    /// before the time it's given and the player shows the frame it has reached, so this lands a little
    /// before that frame, which rounding can't push past it.
    /// </summary>
    public static double FrameSeek(double at, double fps)
    {
        if (fps <= 0) return at;
        return Math.Max(0, (Math.Floor(at * fps + 1e-6) - 0.25) / fps);
    }

    /// <summary>One frame of a clip as a JPEG at the screenshot hotkey's quality.</summary>
    public static IReadOnlyList<string> Frame(string input, string output, double seek) =>
    [
        "-hide_banner", "-nostdin", "-loglevel", "error", "-y",
        "-ss", Inv($"{seek:0.000000}"), "-i", input,
        "-frames:v", "1", "-c:v", "mjpeg", "-q:v", "2", "-f", "image2", "-update", "1", output,
    ];

    /// <summary>
    /// Only the sound of the trim marks, for an .m4a. A single track as it was recorded is copied, so it loses nothing;
    /// anything else is mixed or filtered as in the copies, and encoded.
    /// </summary>
    public static IReadOnlyList<string> AudioOnly(string input, string output, double start, double end, int audioTracks,
        IReadOnlyList<int>? keep = null, IReadOnlyList<double>? volumes = null, IReadOnlyList<int>? denoise = null, bool level = false)
    {
        var args = new List<string>
        {
            "-hide_banner", "-nostdin", "-loglevel", "error", "-y",
            "-ss", Inv($"{start:0.000000}"), "-to", Inv($"{end:0.000}"), "-i", input,
        };
        var tracks = ClipMedia.TracksToKeep(audioTracks, keep);
        if (tracks.Count == 1 && !level && TrackFilter(tracks[0], volumes, denoise).Length == 0)
        {
            args.AddRange(["-map", Inv($"0:a:{tracks[0]}"), "-c:a", "copy"]);
        }
        else
        {
            args.AddRange(["-filter_complex", MixGraph(tracks, volumes, denoise, level: level), "-map", "[a]", "-c:a", "aac", "-b:a", "192k"]);
        }
        args.AddRange(["-movflags", "+faststart", "-f", "mp4", output]);
        return args;
    }

    /// <summary>
    /// The self-test's own clip: three seconds of a plain color and two tones, on the GPU encoder, named as saving
    /// names its tracks. Made from nothing, so no screen is captured.
    /// </summary>
    public static IReadOnlyList<string> SelfTestClip(string output, string encoderName) =>
    [
        "-hide_banner", "-nostdin", "-loglevel", "error", "-y",
        "-filter_complex", "color=c=0x336699:s=1280x720:r=30:d=3,format=nv12[v];sine=f=440:d=3[a0];sine=f=880:d=3[a1]",
        "-map", "[v]", "-map", "[a0]", "-map", "[a1]",
        // A keyframe every second, made sure of as in the recordings: its cut-out step needs them at 1 and 2 s.
        "-c:v", encoderName, "-b:v", "4M", .. CopyKeyframes(encoderName, 30, every: 1),
        "-c:a", "aac", "-b:a", "128k",
        "-metadata:s:a:0", "handler_name=Game", "-metadata:s:a:1", "handler_name=Microphone",
        "-f", "mp4", output,
    ];

    /// <summary>The longest GIF: past this it's a big file nobody can send.</summary>
    public const double GifMaxSeconds = 15;

    /// <summary>
    /// What a GIF takes of a clip: the trim marks, cut down to their last <see cref="GifMaxSeconds"/>, since
    /// a replay is saved right after the moment it's for. Marks that make no sense count as the whole clip.
    /// </summary>
    public static (double Start, double Length) GifRange(double start, double end, double duration) =>
        LastOfMarks(start, end, duration, GifMaxSeconds);

    private static (double Start, double Length) LastOfMarks(double start, double end, double duration, double most)
    {
        start = Math.Max(0, start);
        end = Math.Min(end, duration);
        if (end <= start) (start, end) = (0, duration);
        start = Math.Max(start, end - most);
        return (start, end - start);
    }

    /// <summary>The most of a clip a slow-motion copy takes: at a quarter speed, it already plays for over a minute.</summary>
    public const double SlowMotionMaxSeconds = 20;

    /// <summary>What a slow-motion copy takes: the trim marks, cut down to their last <see cref="SlowMotionMaxSeconds"/>, as a GIF does.</summary>
    public static (double Start, double Length) SlowMotionRange(double start, double end, double duration) =>
        LastOfMarks(start, end, duration, SlowMotionMaxSeconds);

    /// <summary>
    /// A slowed-down copy of <paramref name="length"/> seconds from <paramref name="start"/>, on the hardware encoder:
    /// each frame stays on screen longer, so a 60 fps clip at half speed plays at 30. The sound is slowed without
    /// going deeper, after the tracks are mixed into one as in the other copies.
    /// </summary>
    /// <param name="speed">From 0.25 up to, but not including, 1.</param>
    /// <param name="fps">The clip's frame rate; 60 when not known.</param>
    public static IReadOnlyList<string> SlowMotion(string input, string output, string encoderName, double start, double length, double speed, int audioTracks,
        IReadOnlyList<int>? keep = null, IReadOnlyList<double>? volumes = null, IReadOnlyList<int>? denoise = null, bool level = false, double fps = 60)
    {
        if (!(speed >= 0.25 && speed < 1)) throw new ArgumentOutOfRangeException(nameof(speed), speed, "Slower than normal, down to a quarter.");
        const int VideoKbps = 12000;
        var args = new List<string>
        {
            "-hide_banner", "-nostdin", "-loglevel", "error", "-y", "-hwaccel", "d3d11va",
            "-ss", Inv($"{start}"), "-t", Inv($"{length}"), "-i", input,
        };
        var tracks = ClipMedia.TracksToKeep(audioTracks, keep);
        if (tracks.Count == 0) args.AddRange(["-map", "0:v:0", "-an"]);
        else args.AddRange(["-filter_complex", MixGraph(tracks, volumes, denoise, then: Tempo(speed), level: level), "-map", "0:v:0", "-map", "[a]"]);
        args.AddRange([
            "-vf", Inv($"setpts={1 / speed:0.###}*PTS") + ",format=nv12",
            "-c:v", encoderName, "-b:v", Inv($"{VideoKbps}k"), "-maxrate", Inv($"{VideoKbps}k"), "-bufsize", Inv($"{VideoKbps * 2}k"),
            // Each frame stays on screen longer: the encoder gets fewer a second.
            .. CopyKeyframes(encoderName, (fps > 0 ? fps : 60) * speed),
            "-c:a", "aac", "-b:a", "192k",
            "-movflags", "+faststart", "-f", "mp4", output,
        ]);
        return args;
    }

    /// <summary>
    /// For a copy that can be trimmed or cut again by stream copy, as the recordings: a keyframe every
    /// <paramref name="every"/> s and no B-frames, which would bring a frame of a part cut out back in. As in the
    /// recorder, the GOP, keyframes forced by the clock and IDRs forced: the GOP alone gave no keyframe on a Radeon, and
    /// QSV kept its own GOP when only forced.
    /// </summary>
    /// <param name="fps">The frames a second the encoder gets; 60 when not known.</param>
    private static string[] CopyKeyframes(string encoderName, double fps, int every = GhostclipConfig.SegmentSeconds)
    {
        if (!(fps > 0)) fps = 60;
        var args = new List<string>
        {
            "-g", Inv($"{Math.Max(1, Math.Round(fps * every))}"), "-bf", "0",
            "-force_key_frames", Inv($"expr:gte(t,n_forced*{every})"),
        };
        if (encoderName.Contains("nvenc", StringComparison.OrdinalIgnoreCase)) args.AddRange(["-forced-idr", "1"]);
        else if (encoderName.Contains("qsv", StringComparison.OrdinalIgnoreCase) || encoderName.Contains("amf", StringComparison.OrdinalIgnoreCase)) args.AddRange(["-forced_idr", "1"]);
        return [.. args];
    }

    // atempo goes from half to double in one go: a quarter is two halvings, four times two doublings.
    private static string Tempo(double speed)
    {
        var parts = new List<string>();
        for (; speed < 0.5 - 1e-9; speed /= 0.5) parts.Add("atempo=0.5");
        for (; speed > 2 + 1e-9; speed /= 2) parts.Add("atempo=2");
        parts.Add(Inv($"atempo={speed:0.###}"));
        return string.Join(',', parts);
    }

    /// <summary>The most of a clip a sped-up copy takes: at four times, a quarter of an hour still plays for over seven minutes.</summary>
    public const double FastForwardMaxSeconds = 30 * 60;

    /// <summary>
    /// What a sped-up copy takes: the trim marks, up to their first <see cref="FastForwardMaxSeconds"/>. Unlike a GIF
    /// or slow motion, it's for getting through a long stretch from where it starts, not for the moment at its end.
    /// Marks that make no sense count as the whole clip.
    /// </summary>
    public static (double Start, double Length) FastForwardRange(double start, double end, double duration)
    {
        start = Math.Max(0, start);
        end = Math.Min(end, duration);
        if (end <= start) (start, end) = (0, duration);
        return (start, Math.Min(end - start, FastForwardMaxSeconds));
    }

    /// <summary>
    /// A sped-up copy of <paramref name="length"/> seconds from <paramref name="start"/>, on the hardware encoder: frames
    /// are dropped to keep the clip's rate, so twice as fast at 60 fps shows every other one. The sound goes faster
    /// without going higher, after the tracks are mixed into one as in the other copies.
    /// </summary>
    /// <param name="speed">Above 1, up to 4.</param>
    /// <param name="fps">The clip's frame rate; 60 when not known.</param>
    public static IReadOnlyList<string> FastForward(string input, string output, string encoderName, double start, double length, double speed, double fps, int audioTracks,
        IReadOnlyList<int>? keep = null, IReadOnlyList<double>? volumes = null, IReadOnlyList<int>? denoise = null, bool level = false)
    {
        if (!(speed > 1 && speed <= 4)) throw new ArgumentOutOfRangeException(nameof(speed), speed, "Faster than normal, up to four times.");
        if (!(fps > 0)) fps = 60;
        const int VideoKbps = 12000;
        var args = new List<string>
        {
            "-hide_banner", "-nostdin", "-loglevel", "error", "-y", "-hwaccel", "d3d11va",
            "-ss", Inv($"{start}"), "-t", Inv($"{length}"), "-i", input,
        };
        var tracks = ClipMedia.TracksToKeep(audioTracks, keep);
        if (tracks.Count == 0) args.AddRange(["-map", "0:v:0", "-an"]);
        else args.AddRange(["-filter_complex", MixGraph(tracks, volumes, denoise, then: Tempo(speed), level: level), "-map", "0:v:0", "-map", "[a]"]);
        args.AddRange([
            "-vf", Inv($"setpts={1 / speed:0.###}*PTS,fps={fps:0.###}") + ",format=nv12",
            "-c:v", encoderName, "-b:v", Inv($"{VideoKbps}k"), "-maxrate", Inv($"{VideoKbps}k"), "-bufsize", Inv($"{VideoKbps * 2}k"),
            .. CopyKeyframes(encoderName, fps),
            "-c:a", "aac", "-b:a", "192k",
            "-movflags", "+faststart", "-f", "mp4", output,
        ]);
        return args;
    }

    /// <summary>
    /// A small looping GIF, with a palette made for this stretch. GIF has no GPU encoder, so this is the one
    /// export on the CPU: it runs at below-normal priority and only for as long as it takes.
    /// </summary>
    public static IReadOnlyList<string> Gif(string input, string output, double start, double length) =>
    [
        "-hide_banner", "-nostdin", "-loglevel", "error", "-y",
        "-ss", Inv($"{start}"), "-t", Inv($"{length}"), "-i", input,
        "-map", "0:v:0", "-an",
        "-vf", "fps=15,scale='min(480,iw)':-2:flags=lanczos,split[a][b];[a]palettegen=stats_mode=diff[p];[b][p]paletteuse=dither=bayer:bayer_scale=3:diff_mode=rectangle",
        "-loop", "0", "-f", "gif", output,
    ];

    /// <summary>
    /// A copy with the sound of every track taken out from <paramref name="start"/> to <paramref name="end"/>, to keep
    /// something said there from being shared. The picture is copied as it is; the sound is encoded again, each track
    /// on its own as in the clip.
    /// </summary>
    public static IReadOnlyList<string> MutePart(string input, string output, double start, double end)
    {
        start = Math.Max(0, start);
        if (!(end > start)) throw new ArgumentOutOfRangeException(nameof(end), end, "The marks take in nothing.");
        return
        [
            "-hide_banner", "-nostdin", "-loglevel", "error", "-y", "-i", input,
            "-map", "0", "-c:v", "copy", "-c:a", "aac", "-b:a", "192k",
            "-filter:a", Inv($"volume=enable='between(t,{start:0.###},{end:0.###})':volume=0"),
            "-movflags", "+faststart", "-f", "mp4", output,
        ];
    }

    /// <summary>
    /// One audio track of a clip on its own, by stream copy, for the player to play beside the video: it plays the
    /// first track only. About the time it takes to read the file.
    /// </summary>
    public static IReadOnlyList<string> ExtractTrack(string input, string output, int track) =>
    [
        "-hide_banner", "-nostdin", "-loglevel", "error", "-y", "-i", input,
        "-map", Inv($"0:a:{track}"), "-vn", "-c", "copy", "-f", "mp4", output,
    ];

    /// <summary>Several clips into one by stream copy, every track included. See <see cref="ClipJoiner"/>.</summary>
    public static IReadOnlyList<string> Join(string concatListPath, string outputPath) =>
    [
        "-hide_banner", "-nostdin", "-loglevel", "error", "-y", "-f", "concat", "-safe", "0", "-i", concatListPath,
        "-map", "0", "-c", "copy", "-avoid_negative_ts", "make_zero", "-movflags", "+faststart", "-f", "mp4", outputPath,
    ];

    /// <summary>An ffconcat list. Paths use forward slashes and single quotes are escaped.</summary>
    public static string ConcatList(IEnumerable<string> files)
    {
        var sb = new StringBuilder("ffconcat version 1.0\n");
        foreach (var file in files) sb.Append("file '").Append(ConcatPath(file)).Append("'\n");
        return sb.ToString();
    }

    /// <summary>
    /// The ffconcat list for <see cref="Join"/> that takes <paramref name="parts"/> of one clip, for cutting out what's
    /// between them. Each in point is a keyframe time from the library, kept to the microsecond as in <see cref="Trim"/>:
    /// rounded to milliseconds, 21.666667 would fall before the keyframe and the demuxer would seek back to the one before.
    /// </summary>
    /// <param name="outLead">How much earlier each out point goes (<see cref="CutOut.OutLead"/>).</param>
    public static string CutOutList(string clip, IReadOnlyList<CutOut.Part> parts, double outLead = 0)
    {
        var sb = new StringBuilder("ffconcat version 1.0\n");
        foreach (var part in parts)
        {
            sb.Append("file '").Append(ConcatPath(clip)).Append("'\n");
            if (part.In > 0) sb.Append(Inv($"inpoint {part.In:0.000000}\n"));
            if (part.Out is { } end) sb.Append(Inv($"outpoint {Math.Max(0, end - outLead):0.######}\n"));
        }
        return sb.ToString();
    }

    // Forward slashes, and single quotes escaped.
    private static string ConcatPath(string file) => file.Replace('\\', '/').Replace("'", @"'\''", StringComparison.Ordinal);

    private static string Inv(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);
}
