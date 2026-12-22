using System.Runtime.InteropServices;
using System.Text;
using Ghostclip.Core;

namespace Ghostclip.Core.Tests;

// What must not end recording: sound Windows won't give, a recorder it won't start for once, and one that died in the
// middle of a message.
public class RecorderSurvivesTests
{
    // Each of these is another type of exception in .NET. On the thread that captures sound, one it doesn't expect ends
    // the whole process, and the picture with it.
    [Theory]
    [InlineData(0x80070005)] // Access denied: the microphone is off for desktop apps in Windows' privacy settings.
    [InlineData(0x80070057)] // Invalid argument: capturing one program's sound on a Windows that can't.
    [InlineData(0x80004001)] // Not implemented.
    [InlineData(0x8007000E)] // Out of memory.
    [InlineData(0x80004003)] // Null pointer.
    [InlineData(0x80070002)] // File not found.
    [InlineData(0x88890004)] // The device is gone.
    public void Sound_that_fails_is_always_the_same_kind_of_error(uint code)
    {
        var hr = unchecked((int)code);
        var ex = Assert.Throws<COMException>(() => HResult.Check(hr));
        Assert.Equal(hr, ex.HResult);
        Assert.NotEmpty(ex.Message);
    }

    [Fact]
    public void Success_is_not_an_error()
    {
        HResult.Check(0);
        HResult.Check(1);
    }

    [Fact]
    public async Task A_recorder_that_wont_start_once_is_started_again()
    {
        using var stop = new CancellationTokenSource();
        var ms = TimeSpan.FromMilliseconds(5);
        var runs = 0;
        var ended = new List<(string? Error, double Wait)>();
        await Supervision.KeepRunningAsync(async () =>
        {
            runs++;
            await Task.Yield();
            // An antivirus holding the file, and then a recorder that ends by itself.
            if (runs == 2) throw new InvalidOperationException("Access is denied.");
            if (runs == 5) await stop.CancelAsync();
        }, ms, 4 * ms, TimeSpan.FromMinutes(1), (ex, wait) => ended.Add((ex?.Message, wait.TotalMilliseconds)), stop.Token)
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(5, runs);
        // Longer each time, up to a limit.
        Assert.Equal([(null, 5), ("Access is denied.", 10), (null, 20), (null, 20)], ended);
    }

    [Fact]
    public async Task One_that_ran_for_a_while_is_started_again_soon()
    {
        using var stop = new CancellationTokenSource();
        var ms = TimeSpan.FromMilliseconds(1);
        var runs = 0;
        var waits = new List<double>();
        await Supervision.KeepRunningAsync(async () =>
        {
            if (++runs == 4) await stop.CancelAsync();
            else if (runs == 3) await Task.Delay(60, CancellationToken.None);
        }, ms, 100 * ms, 40 * ms, (_, wait) => waits.Add(wait.TotalMilliseconds), stop.Token)
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal([1, 2, 1], waits);
    }

    [Theory]
    [InlineData("{\"type\":\"sta")]
    [InlineData("null")]
    public async Task A_message_cut_off_as_the_other_side_died_is_a_broken_pipe(string last)
    {
        await using var channel = new IpcChannel(new MemoryStream(Encoding.UTF8.GetBytes("{\"type\":\"shutdown\"}\n" + last)));
        Assert.Equal(IpcType.Shutdown, (await channel.ReceiveAsync(TestContext.Current.CancellationToken))?.Type);
        // What both sides already take as the other one being gone.
        await Assert.ThrowsAnyAsync<IOException>(() => channel.ReceiveAsync(TestContext.Current.CancellationToken));
    }
}
