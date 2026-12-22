using System.Buffers.Binary;
using System.Text;
using Ghostclip.Core;

namespace Ghostclip.Core.Tests;

// The keyframes read from a clip's own index, on made-up ones: the shape Ghostclip writes is read, and anything else is
// left to FFmpeg, since a wrong time would cut in the wrong place. Ghostclip.Integration.Tests compares real clips.
public class Mp4IndexTests
{
    private static byte[] U32(params uint[] values)
    {
        var bytes = new byte[values.Length * 4];
        for (var i = 0; i < values.Length; i++) BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(i * 4), values[i]);
        return bytes;
    }

    private static byte[] Box(string type, params byte[][] parts)
    {
        var body = parts.SelectMany(p => p).ToArray();
        return [.. U32((uint)(body.Length + 8)), .. Encoding.ASCII.GetBytes(type), .. body];
    }

    // 300 frames of 512 at 15360 a second (30 fps), a keyframe every 60: 0, 2, 4, 6 and 8 s.
    private static readonly byte[] Stts = Box("stts", U32(0, 1, 300, 512));
    private static readonly byte[] Stss = Box("stss", U32(0, 5, 1, 61, 121, 181, 241));

    private static byte[] Elst(params (uint Duration, int Start)[] edits) =>
        Box("edts", Box("elst", [U32(0, (uint)edits.Length), .. edits.Select(e => U32(e.Duration, unchecked((uint)e.Start), 0x10000))]));

    private static byte[] Track(string handler, byte[] edits, params byte[][] table) => Box("trak", edits, Box("mdia",
        Box("mdhd", U32(0, 0, 0, 15360, 153600, 0)),
        Box("hdlr", U32(0, 0), Encoding.ASCII.GetBytes(handler), new byte[13]),
        Box("minf", Box("stbl", table))));

    private static byte[] Moov(params byte[][] boxes) => Box("moov", [Box("mvhd", U32(0, 0, 0, 1000, 10000)), .. boxes]);

    private static readonly byte[] Whole = Elst((10000, 0));
    private static readonly byte[] Video = Track("vide", Whole, Stts, Stss);
    private static readonly byte[] Sound = Track("soun", Whole, Stts);
    private static readonly byte[] Ftyp = Box("ftyp", U32(1, 2));
    private static readonly byte[] Mdat = Box("mdat", new byte[5000]);

    private static IReadOnlyList<double>? Read(params byte[][] file) => Mp4Index.Keyframes(new MemoryStream([.. file.SelectMany(b => b)]));

    [Fact]
    public void Keyframes_come_from_the_index_wherever_it_is()
    {
        Assert.Equal([0, 2, 4, 6, 8], Read(Ftyp, Mdat, Moov(Sound, Video))!);
        Assert.Equal([0, 2, 4, 6, 8], Read(Ftyp, Moov(Video, Sound), Mdat)!);
        Assert.Equal([0, 2, 4, 6, 8], Read(Ftyp, Mdat, Moov(Track("vide", [], Stts, Stss)))!);
        // A session is over 4 GB: its data's size takes 64 bits.
        Assert.Equal([0, 2, 4, 6, 8], Read(Ftyp, [.. U32(1), .. "mdat"u8, .. U32(0, 5016), .. new byte[5000]], Moov(Video))!);
    }

    [Fact]
    public void A_wait_before_the_picture_and_a_change_of_pace_are_counted()
    {
        Assert.Equal([1.5, 3.5, 5.5, 7.5, 9.5], Read(Mdat, Moov(Track("vide", Elst((1500, -1), (10000, 0)), Stts, Stss)))!);
        // 100 frames, then 200 at half the pace: the third keyframe is 20 frames into the slow part.
        var paces = Box("stts", U32(0, 2, 100, 512, 200, 1024));
        Assert.Equal([0, 2, 4.666667, 8.666667, 12.666667], Read(Mdat, Moov(Track("vide", Elst((17000, 0)), paces, Stss)))!);
    }

    [Fact]
    public void Halves_of_a_microsecond_are_rounded_as_FFmpeg_rounds_them()
    {
        // 252.4484375 and 252.4453125 s: both exactly half way, and C goes to the even digit.
        IReadOnlyList<double> SecondAt(uint time) =>
            Read(Mdat, Moov(Track("vide", Elst((999999, 0)), Box("stts", U32(0, 1, 2, time)), Box("stss", U32(0, 2, 1, 2)))))!;
        Assert.Equal(252.448437, SecondAt(3877608)[1]);
        Assert.Equal(252.445312, SecondAt(3877560)[1]);
    }

    public static TheoryData<string, byte[][]> LeftToFfmpeg => new()
    {
        { "B-frames", [Mdat, Moov(Track("vide", Whole, Stts, Stss, Box("ctts", U32(0, 1, 300, 1024))))] },
        { "it starts inside the track", [Mdat, Moov(Track("vide", Elst((7000, 15360)), Stts, Stss))] },
        { "it ends before the last keyframe", [Mdat, Moov(Track("vide", Elst((7000, 0)), Stts, Stss))] },
        { "it is in several parts", [Mdat, Moov(Track("vide", Elst((3000, 0), (3000, 61440)), Stts, Stss))] },
        { "two pictures", [Mdat, Moov(Video, Video)] },
        { "no picture", [Mdat, Moov(Sound)] },
        { "every frame is a keyframe", [Mdat, Moov(Track("vide", Whole, Stts))] },
        { "more keyframes named elsewhere", [Mdat, Moov(Track("vide", Whole, Stts, Stss, Box("sbgp", U32(0, 0, 0))))] },
        { "in fragments", [Moov(Video, Box("mvex")), Mdat] },
        { "in fragments after an index", [Moov(Video), Box("moof"), Mdat] },
        { "a keyframe past the last frame", [Mdat, Moov(Track("vide", Elst((99000, 0)), Stts, Box("stss", U32(0, 2, 1, 301))))] },
        { "keyframes out of order", [Mdat, Moov(Track("vide", Whole, Stts, Box("stss", U32(0, 2, 61, 1))))] },
        { "a list longer than its box", [Mdat, Moov(Track("vide", Whole, Stts, Box("stss", U32(0, 900, 1, 61))))] },
        { "no time scale", [Mdat, Moov(Box("trak", Box("mdia", Box("hdlr", U32(0, 0), "vide"u8.ToArray(), new byte[13]), Box("minf", Box("stbl", Stts, Stss)))))] },
        { "no index", [Ftyp, Mdat] },
        { "nothing", [] },
    };

    [Theory]
    [MemberData(nameof(LeftToFfmpeg))]
    public void Anything_else_is_left_to_FFmpeg(string why, byte[][] file) => Assert.True(Read(file) is null, why);

    [Fact]
    public void A_file_cut_short_anywhere_is_left_to_FFmpeg()
    {
        byte[] file = [.. Ftyp, .. Moov(Video, Sound), .. Mdat];
        Assert.NotNull(Read(file));
        for (var length = 0; length < file.Length; length += 7) Assert.Null(Read(file[..length]));
    }

    [Fact]
    public void Garbage_is_never_an_error()
    {
        byte[] file = [.. Ftyp, .. Moov(Video, Sound), .. Mdat];
        var random = new Random(1);
        for (var i = 0; i < 3000; i++)
        {
            var broken = file.ToArray();
            for (var n = 0; n < 4; n++) broken[random.Next(700)] = (byte)random.Next(256);
            _ = Read(broken);
        }
        Assert.Null(Mp4Index.Keyframes(Path.Combine(Path.GetTempPath(), "no-such-clip.mp4")));
    }
}
