using System;
using System.Linq;
using Moble_Proj01.Services;
using Xunit;

namespace Moble_Proj01.Tests;

/// <summary>Virtual test bed: scripted aircraft near the own drone (removable practice traffic).</summary>
public class VirtualTestbedTests
{
    private const double Lat = 37.5, Lng = 127.0, T0 = 1_000_000.0;

    [Fact]
    public void OffByDefault_EmitsNothing()
    {
        var tb = new VirtualTestbed();
        Assert.False(tb.Active);
        Assert.Empty(tb.Step(T0));
    }

    [Theory]
    [InlineData("headon", 1)]
    [InlineData("crossing", 1)]
    [InlineData("overtake", 1)]
    [InlineData("mix", 4)]
    public void Scenarios_SpawnWithin3KmAndAreMarkedVirtual(string scenario, int count)
    {
        var tb = new VirtualTestbed();
        tb.Start(scenario, Lat, Lng, 50, 90, T0);
        var list = tb.Step(T0);
        Assert.Equal(count, list.Count);
        foreach (var f in list)
        {
            Assert.True(VirtualTestbed.IsVirtual(f.icao24));
            Assert.StartsWith("TEST", f.Callsign);
            double d = DeadReckoning.DistanceM(Lat, Lng, f.Latitude, f.Longitude);
            Assert.InRange(d, 900, 3100);
        }
    }

    [Fact]
    public void HeadOn_StartsAheadAndCloses()
    {
        var tb = new VirtualTestbed();
        tb.Start("headon", Lat, Lng, 50, 90, T0);           // own drone heading east
        var a = tb.Step(T0).Single();
        Assert.True(a.Longitude > Lng);                      // ahead (east)
        Assert.Equal(270, a.TrueTrack, 6);                   // flying back toward us
        double d0 = DeadReckoning.DistanceM(Lat, Lng, a.Latitude, a.Longitude);
        var b = tb.Step(T0 + 20).Single();
        double d1 = DeadReckoning.DistanceM(Lat, Lng, b.Latitude, b.Longitude);
        Assert.Equal(d0 - 60 * 20, d1, 0);                   // 60 m/s for 20 s
    }

    [Fact]
    public void Stop_RemovesEverything_AndUnknownScenarioThrows()
    {
        var tb = new VirtualTestbed();
        tb.Start("mix", Lat, Lng, 0, 0, T0);
        Assert.Equal(30.0, tb.Step(T0).First(f => f.icao24 == "tb-head01").AltitudeM); // ground start -> 30 m floor
        tb.Stop();
        Assert.False(tb.Active);
        Assert.Empty(tb.Step(T0));
        Assert.Throws<ArgumentException>(() => tb.Start("nope", Lat, Lng, 0, 0, T0));
    }
}
