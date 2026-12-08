using System.Diagnostics;
using Moble_Proj01.Data;
using Moble_Proj01.Services;
using Xunit;

namespace Moble_Proj01.Tests;

public class SharedMemoryTests
{
    private static string UniqueName() => "Moble_Test_" + Guid.NewGuid().ToString("N");

    private static NearestEntry Entry(string id, double v, int slot, bool stale = false)
        => new(new DTO_flight
        {
            icao24 = id, Callsign = "CS" + id, Latitude = v, Longitude = v + 1, AltitudeM = v * 10,
            TrueTrack = v, Velocity = v, VerticalRate = v, SynthTempC = v, IsStale = stale
        }, v, 0, slot);

    [Fact]
    public void WriteRead_RoundTrip()
    {
        string name = UniqueName();
        using var w = NearestSharedMemory.CreateWriter(name);
        using var r = NearestSharedMemory.OpenExisting(name);
        var own = new OwnshipFrame(37.1, 127.2, 120.5, 270.0, 5.5, 1, 25.25f, 1.5f, -2.5f, 12.6f);
        w.Write(own, new[] { Entry("71c001", 1.5, 0), Entry("71c002", 2.5, 3, stale: true) }, 8, 1234.5);

        Assert.True(r.TryRead(out var snap));
        Assert.NotNull(snap);
        Assert.Equal(8, snap!.K);
        Assert.Equal(1234.5, snap.TimestampUnix);
        Assert.Equal(own, snap.Own);
        Assert.Equal(2, snap.Aircraft.Count);
        var a = snap.Aircraft[1];
        Assert.Equal("71c002", a.Icao24);
        Assert.Equal("CS71c002", a.Callsign);
        Assert.Equal(2.5, a.Lat);
        Assert.Equal(3.5, a.Lng);
        Assert.Equal(25f, a.AltM);
        Assert.Equal(2.5f, a.SynthTempC);
        Assert.Equal(3, a.Slot);
        Assert.Equal(NearestSharedMemory.FlagStale | NearestSharedMemory.FlagSynthTemp, a.Flags);
        Assert.Equal(NearestSharedMemory.FlagSynthTemp, snap.Aircraft[0].Flags);
        Assert.Equal(0u, snap.Sequence & 1);
    }

    [Fact]
    public void Seqlock_ReaderRejects_HalfWrittenBlock()
    {
        string name = UniqueName();
        using var w = NearestSharedMemory.CreateWriter(name);
        var own = new OwnshipFrame(0, 0, 0, 0, 0, 0);
        w.Write(own, new[] { Entry("a", 1, 0) }, 1, 1);

        w.BeginWrite(); // writer "crashed" or is mid-write → seq is odd
        w.WritePayload(own, new[] { Entry("b", 2, 0) }, 1, 2);
        Assert.False(w.TryRead(out _, maxRetries: 50));
        w.EndWrite();
        Assert.True(w.TryRead(out var snap));
        Assert.Equal("b", snap!.Aircraft[0].Icao24);
    }

    [Fact]
    public void Seqlock_ConcurrentWriterAndReader_NeverTorn()
    {
        string name = UniqueName();
        using var w = NearestSharedMemory.CreateWriter(name);
        using var r = NearestSharedMemory.OpenExisting(name);
        const int n = 16;
        var stop = false;
        var writer = Task.Run(() =>
        {
            for (int i = 1; i <= 20000 && !Volatile.Read(ref stop); i++)
            {
                var entries = Enumerable.Range(0, n).Select(s => Entry("x" + s, i, s)).ToArray();
                w.Write(new OwnshipFrame(i, i, i, i, i, 0), entries, n, i);
            }
        });

        int ok = 0;
        var sw = Stopwatch.StartNew();
        while (!writer.IsCompleted && sw.ElapsedMilliseconds < 20000)
        {
            if (!r.TryRead(out var s) || s!.Aircraft.Count == 0) continue;
            double v = s.Own.Lat;
            Assert.Equal(v, s.TimestampUnix);
            Assert.All(s.Aircraft, a => { Assert.Equal(v, a.Lat); Assert.Equal((float)v, a.SynthTempC); });
            ok++;
        }
        Volatile.Write(ref stop, true);
        writer.Wait();
        Assert.True(ok > 10, $"reader should get consistent copies (got {ok})");
    }

    [Fact]
    public void PythonReader_ReadsCSharpBlock_IfPythonAvailable()
    {
        string? repo = FindRepoRoot();
        if (repo == null) return;
        string name = UniqueName();
        using var w = NearestSharedMemory.CreateWriter(name);
        w.Write(new OwnshipFrame(37.5, 127.0, 50, 90, 3, 1, 21.5f), new[] { Entry("abc123", 4.25, 2) }, 5, 99.0);

        var psi = new ProcessStartInfo("python",
            $"-c \"import sys; sys.path.insert(0, r'{repo}'); from sim3d.shm_reader import SharedMemoryReader as R; s=R(r'{name}').read(); print(s.k, s.own.source, s.aircraft[0].icao24, s.aircraft[0].synth_temp_c, s.aircraft[0].slot)\"")
        { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        Process? p;
        try { p = Process.Start(psi); } catch { return; } // python not installed: skip
        if (p == null) return;
        string output = p.StandardOutput.ReadToEnd().Trim();
        string err = p.StandardError.ReadToEnd();
        p.WaitForExit(20000);
        Assert.True(p.ExitCode == 0, err);
        Assert.Equal("5 1 abc123 4.25 2", output);
    }

    private static string? FindRepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !File.Exists(Path.Combine(d.FullName, "sim3d", "shm_reader.py"))) d = d.Parent;
        return d?.FullName;
    }
}

public class MavlinkTests
{
    private static byte[] Hex(string h) => Convert.FromHexString(h);

    // Reference frames produced by pymavlink 2.x (ardupilotmega dialect, MAVLink 2, sys 1 comp 1).
    private const string HeartbeatV2 = "fd090000000101000000040000000203590303a6c7";
    private const string GlobalPosV2 = "fd1c000000010121000040e2010068316416204eaf4bc4fd01009a8701002c0170fe6affaa6981e5";
    private const string ScaledPressureV2 = "fd0e00000001011d0000e803000000607a4400000000e609daf8"; // truncated payload

    [Fact]
    public void Parses_PymavlinkReferenceFrames()
    {
        var all = Hex(HeartbeatV2).Concat(Hex(GlobalPosV2)).Concat(Hex(ScaledPressureV2)).ToArray();
        var frames = MavlinkCodec.ParseDatagram(all);
        Assert.Equal(new uint[] { 0, 33, 29 }, frames.Select(f => f.MsgId));

        var rx = new MavlinkOwnshipReceiver("127.0.0.1", 0);
        foreach (var f in frames) rx.Apply(f);
        var s = rx.Latest!;
        Assert.Equal(37.5665, s.Lat, 7);
        Assert.Equal(126.978, s.Lng, 7);
        Assert.Equal(130.5, s.AltMslM, 3);
        Assert.Equal(100.25, s.RelAltM, 3);
        Assert.Equal(5.0, s.GroundSpeedMps, 6);   // vx 3 m/s, vy -4 m/s
        Assert.Equal(1.5, s.ClimbMps, 6);          // vz -1.5 m/s (down positive)
        Assert.Equal(270.5, s.HeadingDeg, 6);
        Assert.Equal(25.34, s.BaroTempC!.Value, 6);
        Assert.Equal(1001.5, s.PressureHpa!.Value, 3);
        Assert.Equal(4u, s.CustomMode);
        Assert.False(s.Armed); // base_mode 0x59 has no SAFETY_ARMED bit
        Assert.True(rx.IsConnected);
    }

    [Fact]
    public void Rejects_BadCrc()
    {
        var b = Hex(GlobalPosV2);
        b[^1] ^= 0xFF;
        Assert.Empty(MavlinkCodec.ParseDatagram(b));
    }

    [Fact]
    public void V1_And_V2_EncodeDecode_Attitude_Battery_SysStatus()
    {
        var att = new byte[28];
        BitConverter.TryWriteBytes(att.AsSpan(4), (float)(10 * Math.PI / 180));
        BitConverter.TryWriteBytes(att.AsSpan(8), (float)(-5 * Math.PI / 180));
        BitConverter.TryWriteBytes(att.AsSpan(12), (float)(90 * Math.PI / 180));

        var bat = new byte[36];
        BitConverter.TryWriteBytes(bat.AsSpan(10), (ushort)12600);
        BitConverter.TryWriteBytes(bat.AsSpan(30), (short)1520);
        bat[35] = 87;

        var sys = new byte[31];
        BitConverter.TryWriteBytes(sys.AsSpan(14), (ushort)12450);
        BitConverter.TryWriteBytes(sys.AsSpan(16), (short)-1);
        sys[30] = 90;

        var gp = new byte[28];
        BitConverter.TryWriteBytes(gp.AsSpan(4), 375000000);
        BitConverter.TryWriteBytes(gp.AsSpan(8), 1270000000);
        BitConverter.TryWriteBytes(gp.AsSpan(26), ushort.MaxValue); // unknown heading → from velocity
        BitConverter.TryWriteBytes(gp.AsSpan(20), (short)0);
        BitConverter.TryWriteBytes(gp.AsSpan(22), (short)200); // east 2 m/s → 90°

        var rx = new MavlinkOwnshipReceiver("127.0.0.1", 0);
        var data = MavlinkCodec.EncodeV1(MavlinkCodec.MsgSysStatus, 1, 1, 1, sys)
            .Concat(MavlinkCodec.EncodeV2(MavlinkCodec.MsgBatteryStatus, 2, 1, 1, bat))
            .Concat(MavlinkCodec.EncodeV2(MavlinkCodec.MsgAttitude, 3, 1, 1, att))
            .Concat(MavlinkCodec.EncodeV1(MavlinkCodec.MsgGlobalPositionInt, 4, 1, 1, gp)).ToArray();
        var frames = MavlinkCodec.ParseDatagram(data);
        Assert.Equal(4, frames.Count);
        frames.ForEach(rx.Apply);
        var s = rx.Latest!;
        Assert.Equal(10.0, s.RollDeg, 4);
        Assert.Equal(-5.0, s.PitchDeg, 4);
        Assert.Equal(90.0, s.YawDeg, 4);
        Assert.Equal(12.6, s.BatteryV!.Value, 6); // BATTERY_STATUS after SYS_STATUS wins
        Assert.Equal(15.2, s.BatteryCurrentA!.Value, 6);
        Assert.Equal(87, s.BatteryRemainingPct);
        Assert.Equal(90.0, s.HeadingDeg, 6);
    }

    [Fact]
    public void RequestDataStream_IsValidV1Frame()
    {
        var f = MavlinkCodec.RequestDataStream(1, 1, 0, 10, true);
        var parsed = MavlinkCodec.ParseDatagram(f).Single();
        Assert.Equal(MavlinkCodec.MsgRequestDataStream, parsed.MsgId);
        Assert.Equal(10, BitConverter.ToUInt16(parsed.Payload, 0));
        Assert.Equal(1, parsed.Payload[5]);
    }

    [Fact]
    public void GarbageBetweenFrames_IsSkipped()
    {
        var data = new byte[] { 0x00, 0x13, 0xFD }.Concat(Hex(HeartbeatV2)).Concat(new byte[] { 0xFE, 0x01 }).ToArray();
        Assert.Single(MavlinkCodec.ParseDatagram(data));
    }
}
