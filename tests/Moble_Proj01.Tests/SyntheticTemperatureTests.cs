using Moble_Proj01.Data;
using Moble_Proj01.Services;
using Xunit;

namespace Moble_Proj01.Tests;

public class SyntheticTemperatureTests
{
    [Theory]
    [InlineData(0, 15.0)]
    [InlineData(5000, -17.5)]
    [InlineData(11000, -56.5)]
    [InlineData(12000, -56.5)] // constant above the tropopause
    [InlineData(-200, 15.0)]   // below sea level clamps
    public void Isa_KnownValues(double altM, double expectedC)
        => Assert.Equal(expectedC, SyntheticTemperature.IsaC(altM), 9);

    [Fact]
    public void Deterministic_PerIcao24_AcrossCalls_AndCase()
    {
        double a = SyntheticTemperature.Compute("71c123", 9000, 1_700_000_000.2);
        double b = SyntheticTemperature.Compute("71c123", 9000, 1_700_000_000.9); // same 1 s bucket
        double c = SyntheticTemperature.Compute("71C123", 9000, 1_700_000_000.5);
        Assert.Equal(a, b);
        Assert.Equal(a, c);
        Assert.Equal(SyntheticTemperature.HotSpotC("71c123"), SyntheticTemperature.HotSpotC("71c123"));
    }

    [Fact]
    public void Fnv1a_IsStable_KnownVector()
    {
        // FNV-1a 32 of "a" = 0xE40C292C (reference value)
        Assert.Equal(0xE40C292Cu, SyntheticTemperature.Fnv1a("a"));
    }

    [Fact]
    public void HotSpot_And_Noise_InRange_AndVaryBetweenAircraft()
    {
        var ids = Enumerable.Range(0, 200).Select(i => i.ToString("x6")).ToList();
        var hs = ids.Select(SyntheticTemperature.HotSpotC).ToList();
        Assert.All(hs, h => Assert.InRange(h, SyntheticTemperature.HotSpotMinC, SyntheticTemperature.HotSpotMaxC));
        Assert.True(hs.Distinct().Count() > 150, "hot spots should differ between aircraft");
        for (int t = 0; t < 50; t++)
            Assert.InRange(SyntheticTemperature.NoiseC("abc", 1000 + t), -0.5, 0.5);
    }

    [Fact]
    public void Compute_IsIsaPlusHotSpotPlusNoise()
    {
        double t = 1234.5;
        double v = SyntheticTemperature.Compute("beef01", 5000, t);
        Assert.Equal(-17.5 + SyntheticTemperature.HotSpotC("beef01") + SyntheticTemperature.NoiseC("beef01", t), v, 9);
    }

    [Fact]
    public void Tracker_FillsSynthTemp_FromPredictedAltitude()
    {
        var tr = new FlightTracker();
        tr.ApplyFixes(new[] { new DTO_flight { icao24 = "beef01", AltitudeM = 11000, TimePositionUnix = 100 } }, 100);
        var s = tr.Step(100).Single();
        Assert.Equal(SyntheticTemperature.Compute("beef01", 11000, 100), s.SynthTempC, 9);
        Assert.Equal("SYNTH", s.SynthTempLabel);
    }
}
