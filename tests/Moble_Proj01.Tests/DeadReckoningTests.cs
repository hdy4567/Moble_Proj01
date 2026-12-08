using Moble_Proj01.Data;
using Moble_Proj01.Services;
using Xunit;

namespace Moble_Proj01.Tests;

public class DeadReckoningTests
{
    private const double MPerDegEquator = DeadReckoning.EarthRadiusM * Math.PI / 180.0; // 111 195 m

    [Fact]
    public void Destination_EastAlongEquator_MatchesArcLength()
    {
        // 250 m/s heading 090 for 10 s from (0,0) → 2 500 m east
        var p = DeadReckoning.Predict(0, 0, 1000, 250, 90, 0, 10);
        Assert.Equal(0.0, p.Lat, 9);
        Assert.Equal(2500.0 / MPerDegEquator, p.Lng, 9);
        Assert.Equal(1000.0, p.AltM, 9);
    }

    [Fact]
    public void Destination_North_OneDegree()
    {
        var (lat, lng) = DeadReckoning.Destination(10, 20, 0, MPerDegEquator);
        Assert.Equal(11.0, lat, 9);
        Assert.Equal(20.0, lng, 9);
    }

    [Fact]
    public void Predict_DiagonalKnownCase_DistanceAndBearingRoundTrip()
    {
        // Seoul area, 200 m/s on track 045 for 60 s → 12 km at bearing 45°
        var p = DeadReckoning.Predict(37.5, 127.0, 0, 200, 45, 0, 60);
        Assert.Equal(12000.0, DeadReckoning.DistanceM(37.5, 127.0, p.Lat, p.Lng), 3);
        Assert.Equal(45.0, NearestKSelector.BearingDeg(37.5, 127.0, p.Lat, p.Lng), 1);
        Assert.True(p.Lat > 37.5 && p.Lng > 127.0);
    }

    [Fact]
    public void Predict_VerticalRate_ChangesAltitude_AndClampsAtZero()
    {
        Assert.Equal(3300.0, DeadReckoning.Predict(0, 0, 3000, 0, 0, 10, 30).AltM, 9);
        Assert.Equal(0.0, DeadReckoning.Predict(0, 0, 100, 0, 0, -10, 30).AltM, 9);
    }

    [Fact]
    public void Destination_WrapsDateLine()
    {
        var (_, lng) = DeadReckoning.Destination(0, 179.99, 90, 5000);
        Assert.InRange(lng, -180.0, -179.9);
    }

    private static DTO_flight Fix(string id, double lat, double lng, double t, double speed = 100, double track = 0, double vr = 0, double alt = 5000)
        => new() { icao24 = id, Callsign = "T" + id, Latitude = lat, Longitude = lng, Velocity = speed, TrueTrack = track, VerticalRate = vr, AltitudeM = alt, TimePositionUnix = t };

    [Fact]
    public void Tracker_UsesFixTimestamp_NotArrivalTime()
    {
        var tr = new FlightTracker();
        // position valid at t=1000 but arrives at t=1008 → already 8 s of travel (800 m north)
        tr.ApplyFixes(new[] { Fix("a", 0, 0, 1000) }, 1008);
        var s = tr.Step(1008).Single();
        Assert.Equal(800.0, DeadReckoning.DistanceM(0, 0, s.Latitude, s.Longitude), 3);
    }

    [Fact]
    public void Tracker_FallsBackToArrivalTime_WhenNoTimestamp()
    {
        var tr = new FlightTracker();
        var f = Fix("a", 0, 0, 0); f.TimePositionUnix = null;
        tr.ApplyFixes(new[] { f }, 500);
        Assert.Equal(0.0, tr.Step(500).Single().Latitude, 12);
        Assert.Equal(100.0, DeadReckoning.DistanceM(0, 0, tr.Step(501).Single().Latitude, 0), 3);
    }

    [Fact]
    public void Tracker_NewFix_BlendsSmoothly_InsteadOfSnapping()
    {
        var tr = new FlightTracker { BlendSeconds = 2.0 };
        tr.ApplyFixes(new[] { Fix("a", 0, 0, 0) }, 0);
        var before = tr.Step(10).Single(); // predicted 1 000 m north

        // New fix says the aircraft is 300 m further east than predicted.
        double eastDeg = 300.0 / MPerDegEquator;
        var predictedLat = before.Latitude;
        tr.ApplyFixes(new[] { Fix("a", predictedLat, eastDeg, 10) }, 10);

        var atFix = tr.Step(10).Single();
        Assert.True(DeadReckoning.DistanceM(before.Latitude, before.Longitude, atFix.Latitude, atFix.Longitude) < 0.01, "must not snap at the fix");

        var mid = tr.Step(11).Single();     // half way through the blend
        Assert.Equal(150.0 / MPerDegEquator, mid.Longitude, 6);

        var after = tr.Step(12.5).Single(); // blend finished → pure new-track prediction
        Assert.Equal(eastDeg, after.Longitude, 9);
        var raw = DeadReckoning.Predict(predictedLat, eastDeg, 5000, 100, 0, 0, 2.5);
        Assert.Equal(raw.Lat, after.Latitude, 9);
    }

    [Fact]
    public void Tracker_HugeCorrection_Snaps()
    {
        var tr = new FlightTracker { SnapDistanceM = 5000 };
        tr.ApplyFixes(new[] { Fix("a", 0, 0, 0) }, 0);
        tr.ApplyFixes(new[] { Fix("a", 1.0, 1.0, 10) }, 10); // ~157 km away
        var s = tr.Step(10).Single();
        Assert.Equal(1.0, s.Latitude, 9);
        Assert.Equal(1.0, s.Longitude, 9);
    }

    [Fact]
    public void Tracker_OlderOrSameFix_IsIgnored()
    {
        var tr = new FlightTracker();
        tr.ApplyFixes(new[] { Fix("a", 0, 0, 100) }, 100);
        Assert.Equal(0, tr.ApplyFixes(new[] { Fix("a", 5, 5, 100) }, 105));
        Assert.Equal(0, tr.ApplyFixes(new[] { Fix("a", 5, 5, 90) }, 106));
        var s = tr.Step(106).Single();
        Assert.True(s.Latitude < 0.01);
    }

    [Fact]
    public void Tracker_StopsPredictingAfterStaleCutoff_AndMarksStale()
    {
        var tr = new FlightTracker { StaleAfterSec = 30, RemoveAfterSec = 90 };
        tr.ApplyFixes(new[] { Fix("a", 0, 0, 0) }, 0);
        var fresh = tr.Step(29).Single();
        Assert.False(fresh.IsStale);
        var s31 = tr.Step(31).Single();
        var s60 = tr.Step(60).Single();
        Assert.True(s31.IsStale);
        Assert.Equal(s31.Latitude, s60.Latitude, 12); // frozen at the 30 s prediction
        Assert.Equal(3000.0, DeadReckoning.DistanceM(0, 0, s60.Latitude, s60.Longitude), 3);
    }

    [Fact]
    public void Tracker_RemovesTrack_AfterRemoveCutoff()
    {
        var tr = new FlightTracker { RemoveAfterSec = 90 };
        tr.ApplyFixes(new[] { Fix("a", 0, 0, 0) }, 0);
        Assert.Single(tr.Step(89));
        Assert.Empty(tr.Step(91));
        Assert.Equal(0, tr.Count);
    }

    [Fact]
    public void Tracker_ExcludesDestroyed_AndOnGroundDoesNotMove()
    {
        var tr = new FlightTracker();
        var g = Fix("g", 1, 1, 0); g.OnGround = true;
        tr.ApplyFixes(new[] { Fix("x", 0, 0, 0), g }, 0, new HashSet<string> { "x" });
        var s = tr.Step(20);
        Assert.Single(s);
        Assert.Equal(1.0, s[0].Latitude, 12);
    }

    [Fact]
    public void Tracker_Step_ReturnsNewObjects_EachTick()
    {
        var tr = new FlightTracker();
        tr.ApplyFixes(new[] { Fix("a", 0, 0, 0) }, 0);
        var a = tr.Step(1).Single();
        var b = tr.Step(2).Single();
        Assert.NotSame(a, b);
        Assert.True(b.Latitude > a.Latitude);
    }
}
