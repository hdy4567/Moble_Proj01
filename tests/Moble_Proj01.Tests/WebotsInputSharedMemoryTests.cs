using System;
using System.Diagnostics;
using System.Threading;
using Moble_Proj01.Form;
using Moble_Proj01.Services;
using Xunit;
using Xunit.Abstractions;

namespace Moble_Proj01.Tests;

/// <summary>Webots -> app held keys: shared memory block (seqlock) + the polling/event watcher.</summary>
public class WebotsInputSharedMemoryTests
{
    private readonly ITestOutputHelper _out;
    public WebotsInputSharedMemoryTests(ITestOutputHelper output) => _out = output;

    private static (string Block, string Signal) Names()
    {
        string tag = Guid.NewGuid().ToString("N")[..8];
        return ($"Moble_Test_WebotsIn_{tag}", $"Moble_Test_WebotsIn_{tag}_evt");
    }

    private static double NowUnix() => (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds;

    [Fact]
    public void UnwrittenBlock_ReadsAsNoInput()
    {
        var (block, _) = Names();
        using var shm = WebotsInputSharedMemory.Open(block);
        Assert.False(shm.TryRead(out var input));
        Assert.Null(input);
    }

    [Fact]
    public void WriteRead_RoundTrip_SeqEvenAndCounting()
    {
        var (block, _) = Names();
        using var writer = WebotsInputSharedMemory.Open(block);
        using var reader = WebotsInputSharedMemory.Open(block); // second view = the other process
        writer.Write(ManualKeys.Up | ManualKeys.Forward, 1234.5);
        Assert.True(reader.TryRead(out var a));
        Assert.Equal(ManualKeys.Up | ManualKeys.Forward, a!.HeldKeys);
        Assert.Equal(1234.5, a.TimestampUnix);
        Assert.Equal(1u, a.WriteCounter);
        Assert.Equal(0u, a.Sequence % 2);

        writer.Write(ManualKeys.None, 1235.0);
        Assert.True(reader.TryRead(out var b));
        Assert.Equal(ManualKeys.None, b!.HeldKeys);
        Assert.Equal(a.Sequence + 2, b.Sequence);
        Assert.Equal(2u, b.WriteCounter);
    }

    [Fact]
    public void Watcher_EventWakesAtOnce_EachWriteOnce()
    {
        var (block, signal) = Names();
        using var writer = WebotsInputSharedMemory.Open(block);
        using var reader = WebotsInputSharedMemory.Open(block);
        using var writerSignal = WebotsInputSharedMemory.OpenSignal(signal);
        using var readerSignal = WebotsInputSharedMemory.OpenSignal(signal);
        // long poll: any wake-up within the test window must come from the event
        using var w = new SharedMemoryWatcher("t", () => reader.CurrentSequence, readerSignal, TimeSpan.FromSeconds(10));
        using var got = new AutoResetEvent(false);
        int changes = 0;
        w.Changed += () => { Interlocked.Increment(ref changes); got.Set(); };
        w.Start();

        var lat = new double[20];
        for (int i = 0; i < lat.Length; i++)
        {
            var sw = Stopwatch.StartNew();
            writer.Write(i % 2 == 0 ? ManualKeys.Up : ManualKeys.None, NowUnix(), writerSignal);
            Assert.True(got.WaitOne(1000), $"write {i} not seen");
            lat[i] = sw.Elapsed.TotalMilliseconds;
        }
        Assert.Equal(lat.Length, changes);
        Assert.Equal(lat.Length, w.EventWakeups);
        Assert.Equal(0, w.PollWakeups);
        Array.Sort(lat);
        _out.WriteLine($"write -> Changed (event): p50 {lat[lat.Length / 2]:F3} ms, max {lat[^1]:F3} ms");
        Assert.True(lat[lat.Length / 2] < 50, "event path should be far below the 50 ms poll");
    }

    [Fact]
    public void Watcher_PollCatchesAWriteWithoutEvent()
    {
        var (block, _) = Names();
        using var writer = WebotsInputSharedMemory.Open(block);
        using var reader = WebotsInputSharedMemory.Open(block);
        using var w = new SharedMemoryWatcher("t", () => reader.CurrentSequence, signal: null, TimeSpan.FromMilliseconds(20));
        using var got = new AutoResetEvent(false);
        w.Changed += () => got.Set();
        w.Start();

        writer.Write(ManualKeys.Down, NowUnix()); // no signal: e.g. an old writer, or the event was missed
        Assert.True(got.WaitOne(1000));
        Assert.Equal(1, w.PollWakeups);
        Assert.Equal(0, w.EventWakeups);
        Assert.False(got.WaitOne(100)); // nothing new -> no repeat
    }

    [Fact]
    public void Watcher_IgnoresOddSequence_AndRepeats()
    {
        uint seq = 4;
        var w = new SharedMemoryWatcher("t", () => seq, signal: null, TimeSpan.FromSeconds(10));
        int n = 0;
        w.Changed += () => n++;
        Assert.False(w.CheckOnce()); // unchanged
        seq = 5;                     // writer busy
        Assert.False(w.CheckOnce());
        seq = 6;
        Assert.True(w.CheckOnce());
        Assert.False(w.CheckOnce()); // the same write is delivered once
        Assert.Equal(1, n);
        w.Dispose();
    }

    [Fact]
    public void LatencySummary_Percentiles()
    {
        Assert.Null(MapView.LatencySummary(Array.Empty<double>()));
        var s = MapView.LatencySummary(new double[] { 5, 1, 3, 2, 4 })!;
        var t = s.GetType();
        Assert.Equal(5, (int)t.GetProperty("n")!.GetValue(s)!);
        Assert.Equal(3.0, (double)t.GetProperty("p50")!.GetValue(s)!);
        Assert.Equal(5.0, (double)t.GetProperty("max")!.GetValue(s)!);
    }
}
