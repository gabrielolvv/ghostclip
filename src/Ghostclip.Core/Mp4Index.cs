using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace Ghostclip.Core;

/// <summary>
/// A clip's keyframes from the index at the start or end of its MP4, a few MB for hours of session. FFmpeg lists them
/// by reading the whole file (<see cref="FfmpegArgs.Keyframes"/>), minutes on a hard disk.
///
/// A wrong time would cut in the wrong place, so this reads only what it fully understands, the way Ghostclip's own
/// clips are written: one video track, no B-frames, and an edit list that at most delays the start. For anything else
/// it says nothing, and FFmpeg is asked.
/// </summary>
public static class Mp4Index
{
    // Eight hours at 144 fps with three tracks is well under this.
    private const long MaxIndexBytes = 256L * 1024 * 1024;

    /// <summary>The keyframe times in seconds, ascending, as ffprobe gives them; null when they must be asked of it.</summary>
    public static IReadOnlyList<double>? Keyframes(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Keyframes(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static IReadOnlyList<double>? Keyframes(Stream file)
    {
        try
        {
            return ReadMoov(file) is { } moov ? Read(moov) : null;
        }
        // Cut short or damaged: a box that says it holds more than it does.
        catch (Exception ex) when (ex is IOException or ArgumentOutOfRangeException or OverflowException)
        {
            return null;
        }
    }

    // The boxes one after another, by their headers alone. All of them: with the index at the start and the file cut
    // short, it would name keyframes that aren't there.
    private static byte[]? ReadMoov(Stream file)
    {
        byte[]? moov = null;
        var data = false;
        var header = new byte[16];
        long at = 0;
        while (at + 8 <= file.Length)
        {
            file.Position = at;
            file.ReadExactly(header, 0, 8);
            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            var type = Encoding.ASCII.GetString(header, 4, 4);
            var skip = 8;
            if (size == 1)
            {
                file.ReadExactly(header, 8, 8);
                size = checked((long)BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(8)));
                skip = 16;
            }
            else if (size == 0)
            {
                size = file.Length - at;
            }
            if (size < skip || at + size > file.Length) return null;
            // In fragments, the times are spread through the file.
            if (type == "moof") return null;
            if (type == "mdat") data = true;
            if (type == "moov")
            {
                if (moov is not null || size - skip > MaxIndexBytes) return null;
                moov = new byte[size - skip];
                file.ReadExactly(moov);
            }
            at += size;
        }
        return data && at == file.Length ? moov : null;
    }

    private static List<double>? Read(ReadOnlySpan<byte> moov)
    {
        if (Has(moov, "mvex")) return null;
        var movieScale = TimeScale(Find(moov, "mvhd"));
        List<double>? found = null;
        var videos = 0;
        for (var at = 0; Next(moov, ref at, out var type, out var body);)
        {
            if (type != "trak") continue;
            var trak = moov[body];
            var mdia = Find(trak, "mdia");
            var handler = Find(mdia, "hdlr");
            if (handler.Length < 12 || !handler.Slice(8, 4).SequenceEqual("vide"u8)) continue;
            if (++videos > 1) return null;
            found = ReadTrack(Find(Find(trak, "edts"), "elst"), TimeScale(Find(mdia, "mdhd")), movieScale, Find(Find(mdia, "minf"), "stbl"));
        }
        return found;
    }

    private static List<double>? ReadTrack(ReadOnlySpan<byte> elst, uint scale, uint movieScale, ReadOnlySpan<byte> stbl)
    {
        var stts = Find(stbl, "stts");
        var stss = Find(stbl, "stss");
        // Without a list of keyframes every frame is one: not how clips are recorded. The others name more of them.
        if (scale == 0 || movieScale == 0 || stts.Length < 8 || stss.Length < 8 || Has(stbl, "stps") || Has(stbl, "sbgp")) return null;
        if (!AllZero(Find(stbl, "ctts"))) return null;
        if (!ReadEdits(elst, scale, movieScale, out var delay, out var from, out var until)) return null;

        var keys = new List<double>();
        // Frames come in runs of the same length: where the run at hand starts, how many it has and how long each lasts.
        var runs = U32(stts, 4);
        uint run = 0;
        long firstOfRun = 1, timeOfRun = 0, inRun = 0, step = 0;
        if (runs > 0) (inRun, step) = (U32(stts, 8), U32(stts, 12));
        var previous = 0L;
        var count = U32(stss, 4);
        for (var i = 0; i < count; i++)
        {
            long sample = U32(stss, checked(8 + i * 4));
            if (sample <= previous) return null;
            previous = sample;
            while (sample >= firstOfRun + inRun)
            {
                firstOfRun += inRun;
                timeOfRun = checked(timeOfRun + inRun * step);
                if (++run >= runs) return null;
                (inRun, step) = (U32(stts, checked((int)(8 + run * 8))), U32(stts, checked((int)(12 + run * 8))));
            }
            // More than this is a negative step in disguise, which FFmpeg mends in its own way.
            if (step > int.MaxValue) return null;
            var time = checked(timeOfRun + (sample - firstOfRun) * step);
            if (time < from || time >= until) return null;
            keys.Add(Seconds(delay + time - from, scale));
        }
        return keys.Count > 0 ? keys : null;
    }

    // At most a wait before the track starts and then all of it: what Ghostclip's saves and copies have. Several parts,
    // or one that leaves keyframes out, are left to FFmpeg.
    private static bool ReadEdits(ReadOnlySpan<byte> elst, uint scale, uint movieScale, out long delay, out long from, out long until)
    {
        (delay, from, until) = (0, 0, long.MaxValue);
        if (elst.Length == 0) return true;
        var wide = elst[0] == 1;
        var size = wide ? 20 : 12;
        var count = U32(elst, 4);
        if (count is 0 or > 2) return false;
        for (var i = 0; i < count; i++)
        {
            var entry = elst.Slice(8 + i * size, size);
            var duration = wide ? checked((long)BinaryPrimitives.ReadUInt64BigEndian(entry)) : BinaryPrimitives.ReadUInt32BigEndian(entry);
            var start = wide ? BinaryPrimitives.ReadInt64BigEndian(entry[8..]) : BinaryPrimitives.ReadInt32BigEndian(entry[4..]);
            // Played at its own speed.
            if (BinaryPrimitives.ReadInt32BigEndian(entry[(size - 4)..]) != 0x10000) return false;
            var last = i == count - 1;
            if (start == -1)
            {
                if (last) return false;
                delay = (long)Math.Round((decimal)duration * scale / movieScale, MidpointRounding.AwayFromZero);
            }
            else
            {
                if (!last || start < 0 || duration == 0) return false;
                from = start;
                until = checked(start + (long)Math.Floor((decimal)duration * scale / movieScale));
            }
        }
        return true;
    }

    // To the microsecond, as ffprobe prints them and the trim takes them: its own sum, and C's rounding, which takes
    // an exact half to the even digit.
    private static double Seconds(long time, uint scale)
    {
        var exact = decimal.Parse((time * (1.0 / scale)).ToString("F22", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        return (double)Math.Round(exact, 6, MidpointRounding.ToEven);
    }

    private static bool AllZero(ReadOnlySpan<byte> ctts)
    {
        if (ctts.Length == 0) return true;
        var count = U32(ctts, 4);
        for (var i = 0; i < count; i++)
        {
            if (U32(ctts, checked(12 + i * 8)) != 0) return false;
        }
        return true;
    }

    private static uint TimeScale(ReadOnlySpan<byte> header) =>
        header.Length == 0 ? 0 : U32(header, header[0] == 1 ? 20 : 12);

    private static uint U32(ReadOnlySpan<byte> box, int at) => BinaryPrimitives.ReadUInt32BigEndian(box.Slice(at, 4));

    private static bool Has(ReadOnlySpan<byte> boxes, string type)
    {
        for (var at = 0; Next(boxes, ref at, out var t, out _);)
        {
            if (t == type) return true;
        }
        return false;
    }

    private static ReadOnlySpan<byte> Find(ReadOnlySpan<byte> boxes, string type)
    {
        for (var at = 0; Next(boxes, ref at, out var t, out var body);)
        {
            if (t == type) return boxes[body];
        }
        return [];
    }

    private static bool Next(ReadOnlySpan<byte> boxes, ref int at, out string type, out Range body)
    {
        (type, body) = ("", default);
        var left = (uint)(boxes.Length - at);
        if (left < 8) return false;
        var size = U32(boxes, at);
        type = Encoding.ASCII.GetString(boxes.Slice(at + 4, 4));
        if (size == 0) size = left;
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 8u);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(size, left);
        body = (at + 8)..(at + (int)size);
        at += (int)size;
        return true;
    }
}
