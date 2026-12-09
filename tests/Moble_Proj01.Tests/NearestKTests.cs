using Moble_Proj01.Data;
using Moble_Proj01.Form;
using Moble_Proj01.Services;
using Xunit;

namespace Moble_Proj01.Tests;

public class NearestKTests
{
    private const double OwnLat = 37.5, OwnLng = 127.0;

    /// <summary>Aircraft placed at distKm due north/east etc. of the own aircraft.</summary>
    private static DTO_flight At(string id, double distKm, double bearingDeg = 0)
    {
        var (lat, lng) = DeadReckoning.Destination(OwnLat, OwnLng, bearingDeg, distKm * 1000);
        return new DTO_flight { icao24 = id, Callsign = id.ToUpperInvariant(), Latitude = lat, Longitude = lng };
    }

    private static RTreeNode Tree(IEnumerable<DTO_flight> flights)
    {
        var root = new RTreeNode(new RTreeRect(-90, 90, -180, 180));
        foreach (var f in flights) root.Insert(f);
        return root;
    }

    [Fact]
    public void Selects_K_Nearest_Sorted_WithDistinctSlots()
    {
        var flights = new[] { At("a", 10), At("b", 50, 90), At("c", 5, 180), At("d", 30, 270), At("e", 80, 45) };
        var sel = new NearestKSelector(3);
        var r = sel.Select(Tree(flights), OwnLat, OwnLng);
        Assert.Equal(new[] { "c", "a", "d" }, r.Select(x => x.Flight.icao24));
        Assert.Equal(5.0, r[0].DistanceKm, 2);
        Assert.Equal(180.0, r[0].BearingDeg, 0);
        Assert.Equal(3, r.Select(x => x.Slot).Distinct().Count());
        Assert.All(r, x => Assert.InRange(x.Slot, 0, 2));
    }

    [Fact]
    public void ExpandingRadius_FindsFarAircraft()
    {
        var sel = new NearestKSelector(2);
        var r = sel.Select(Tree(new[] { At("far1", 600), At("far2", 900, 120) }), OwnLat, OwnLng);
        Assert.Equal(2, r.Count);
    }

    [Fact]
    public void MatchesBruteForce_OnRandomTraffic()
    {
        var rnd = new Random(42);
        var flights = Enumerable.Range(0, 300)
            .Select(i => At($"r{i}", rnd.NextDouble() * 400, rnd.NextDouble() * 360)).ToList();
        foreach (int k in new[] { 1, 5, 10 })
        {
            var sel = new NearestKSelector(k) { HysteresisRatio = 0 };
            var got = sel.Select(Tree(flights), OwnLat, OwnLng).Select(x => x.Flight.icao24).ToHashSet();
            var want = flights.OrderBy(f => DeadReckoning.DistanceM(OwnLat, OwnLng, f.Latitude, f.Longitude))
                .Take(k).Select(f => f.icao24).ToHashSet();
            Assert.Equal(want, got);
        }
    }

    [Fact]
    public void Hysteresis_SmallRankSwap_DoesNotFlicker_LargeOneDoes()
    {
        var sel = new NearestKSelector(2) { HysteresisRatio = 0.15 };
        var first = sel.Select(Tree(new[] { At("a", 10), At("b", 20, 90), At("c", 21, 180) }), OwnLat, OwnLng);
        Assert.Equal(new[] { "a", "b" }, first.Select(x => x.Flight.icao24));
        int slotB = first.Single(x => x.Flight.icao24 == "b").Slot;
        int slotA = first.Single(x => x.Flight.icao24 == "a").Slot;

        // c is now slightly closer than b (19.5 vs 20 km, 2.5 %) → the set must stay {a,b}
        var second = sel.Select(Tree(new[] { At("a", 10), At("b", 20, 90), At("c", 19.5, 180) }), OwnLat, OwnLng);
        Assert.Equal(new[] { "a", "b" }, second.Select(x => x.Flight.icao24).OrderBy(s => s));

        // back and forth several times: no change
        for (int i = 0; i < 5; i++)
        {
            double dc = i % 2 == 0 ? 19.0 : 20.5;
            var r = sel.Select(Tree(new[] { At("a", 10), At("b", 20, 90), At("c", dc, 180) }), OwnLat, OwnLng);
            Assert.DoesNotContain(r, x => x.Flight.icao24 == "c");
        }

        // c becomes much closer (15 km < 20 km × 0.85) → swap; c takes b's slot, a keeps its slot
        var third = sel.Select(Tree(new[] { At("a", 10), At("b", 20, 90), At("c", 15, 180) }), OwnLat, OwnLng);
        Assert.Equal(new[] { "a", "c" }, third.Select(x => x.Flight.icao24));
        Assert.Equal(slotB, third.Single(x => x.Flight.icao24 == "c").Slot);
        Assert.Equal(slotA, third.Single(x => x.Flight.icao24 == "a").Slot);
    }

    [Fact]
    public void Member_Vanishing_IsReplaced_AndKShrinkDropsFarthest()
    {
        var sel = new NearestKSelector(3);
        sel.Select(Tree(new[] { At("a", 1), At("b", 2), At("c", 3), At("d", 4) }), OwnLat, OwnLng);
        var r = sel.Select(Tree(new[] { At("a", 1), At("c", 3), At("d", 4) }), OwnLat, OwnLng); // b destroyed
        Assert.Equal(new[] { "a", "c", "d" }, r.Select(x => x.Flight.icao24));

        sel.K = 1;
        var r2 = sel.Select(Tree(new[] { At("a", 1), At("c", 3), At("d", 4) }), OwnLat, OwnLng);
        Assert.Equal("a", r2.Single().Flight.icao24);
        Assert.Equal(0, r2.Single().Slot); // a had slot 0 from the start and keeps it
    }

    [Fact]
    public void FewerAircraftThanK_ReturnsAll()
    {
        var sel = new NearestKSelector(10);
        Assert.Equal(2, sel.Select(Tree(new[] { At("a", 1), At("b", 2) }), OwnLat, OwnLng).Count);
        Assert.Empty(new NearestKSelector(5).Select(Tree(Array.Empty<DTO_flight>()), OwnLat, OwnLng));
    }
}
