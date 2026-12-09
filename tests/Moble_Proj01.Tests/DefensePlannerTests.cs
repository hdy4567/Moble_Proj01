using System;
using System.Collections.Generic;
using Moble_Proj01.Data;
using Moble_Proj01.Services;
using Xunit;

namespace Moble_Proj01.Tests
{
    public class DefensePlannerTests
    {
        private static DTO_flight MakeFlight(string id, double lat, double lng, double altM = 50.0) =>
            new DTO_flight { icao24 = id, Callsign = id, Latitude = lat, Longitude = lng, AltitudeM = altM };

        [Fact]
        public void Step_PicksNearestTestbedAircraft_IgnoresRealAndDestroyed()
        {
            var planner = new DefensePlanner();
            var destroyed = new HashSet<string> { "tb-dead" };
            var flights = new List<DTO_flight>
            {
                MakeFlight("real01", 37.5665, 126.9781), // closest overall, but NOT testbed
                MakeFlight("tb-dead", 37.5666, 126.9782), // testbed, but already destroyed
                MakeFlight("tb-far",  37.5900, 126.9780), // ~2.6 km north
                MakeFlight("tb-near", 37.5755, 126.9780), // ~1.0 km north
            };

            var res = planner.Step(37.5665, 126.9780, 30.0, 220.0, flights, destroyed);

            Assert.True(res.HasTarget);
            Assert.Equal("tb-near", res.TargetId);
            Assert.Null(res.InterceptedTargetId);
            Assert.False(res.ShouldHold);
        }

        [Fact]
        public void Step_ProducesParabolicArc_WithVerticalAndLateralOffset()
        {
            var planner = new DefensePlanner();
            var destroyed = new HashSet<string>();
            // Target 2 km due north (bearing 0 deg)
            var flights = new List<DTO_flight>
            {
                MakeFlight("tb-01", 37.5845, 126.9780, altM: 30.0)
            };

            // Initial step: starts arc at (37.5665, 126.9780), alt 30 m
            var resStart = planner.Step(37.5665, 126.9780, 30.0, 220.0, flights, destroyed);
            Assert.True(resStart.WaypointAltM > 30.0); // parabolic climb above 30 m chord
            Assert.True(resStart.WaypointLng > 126.9780); // lateral parabolic bow east of due-north line

            // Midpoint step (~1 km north): still arches above chord
            var resMid = planner.Step(37.5755, 126.9780, 30.0, 220.0, flights, destroyed);
            Assert.True(resMid.WaypointAltM > 30.0);
        }

        [Fact]
        public void Step_InterceptsWithinRadius_AndHoldsInPlace()
        {
            var planner = new DefensePlanner();
            var destroyed = new HashSet<string>();
            var flights = new List<DTO_flight>
            {
                MakeFlight("tb-01", 37.5666, 126.9780) // ~11 m away (< 50 m CollisionM)
            };

            var res = planner.Step(37.5665, 126.9780, 30.0, 220.0, flights, destroyed);

            Assert.True(res.HasTarget);
            Assert.Equal("tb-01", res.InterceptedTargetId);
            Assert.True(res.ShouldHold);
        }

        [Fact]
        public void Step_HoldsInPlace_WhenNoTestbedTargetsRemain()
        {
            var planner = new DefensePlanner();
            var destroyed = new HashSet<string> { "tb-01" };
            var flights = new List<DTO_flight>
            {
                MakeFlight("tb-01", 37.5700, 126.9780),
                MakeFlight("real01", 37.5670, 126.9780),
            };

            var res = planner.Step(37.5665, 126.9780, 30.0, 220.0, flights, destroyed);

            Assert.False(res.HasTarget);
            Assert.Null(res.InterceptedTargetId);
            Assert.True(res.ShouldHold);
        }
    }
}
