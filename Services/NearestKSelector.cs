using System;
using System.Collections.Generic;
using System.Linq;
using Moble_Proj01.Data;
using Moble_Proj01.Form;

namespace Moble_Proj01.Services
{
    public sealed record NearestEntry(DTO_flight Flight, double DistanceKm, double BearingDeg, int Slot);

    /// <summary>
    /// Picks the K nearest aircraft around the own aircraft for the 3D view.
    ///  1. Query the existing RTree with an expanding box (doubling radius) until ≥ K candidates are found,
    ///     then query once more with the K-th distance so the box covers the true K nearest (a box can miss
    ///     closer aircraft just outside its inscribed circle otherwise).
    ///  2. Hysteresis: members of the current set stay unless a challenger is closer than
    ///     (1 − HysteresisRatio) × the worst member's distance. Two aircraft swapping ranks K and K+1 therefore
    ///     do not make the set flicker.
    ///  3. Stable slots: a member keeps its slot index for as long as it stays in the set (the Webots side uses
    ///     the slot to reuse pooled nodes).
    /// Not thread-safe; call from one thread.
    /// </summary>
    public sealed class NearestKSelector
    {
        private int _k;
        private readonly Dictionary<string, int> _slotOf = new();

        public NearestKSelector(int k = 8, int maxK = NearestSharedMemory.Capacity)
        {
            MaxK = maxK;
            K = k;
        }

        public int MaxK { get; }
        public int K
        {
            get => _k;
            set => _k = Math.Clamp(value, 1, MaxK);
        }

        /// <summary>A challenger must be this fraction closer than the worst member to replace it.</summary>
        public double HysteresisRatio { get; set; } = 0.15;
        public double InitialRadiusDeg { get; set; } = 0.25;
        public double MaxRadiusDeg { get; set; } = 40.0;

        public IReadOnlyCollection<string> CurrentIds => _slotOf.Keys;

        public static double BearingDeg(double lat1, double lng1, double lat2, double lng2)
        {
            double p1 = lat1 * Math.PI / 180.0, p2 = lat2 * Math.PI / 180.0, dl = (lng2 - lng1) * Math.PI / 180.0;
            double y = Math.Sin(dl) * Math.Cos(p2);
            double x = Math.Cos(p1) * Math.Sin(p2) - Math.Sin(p1) * Math.Cos(p2) * Math.Cos(dl);
            return (Math.Atan2(y, x) * 180.0 / Math.PI + 360.0) % 360.0;
        }

        private static RTreeRect Box(double lat, double lng, double rDeg)
        {
            double cosLat = Math.Max(0.05, Math.Cos(lat * Math.PI / 180.0));
            double rLng = Math.Min(180.0, rDeg / cosLat);
            return new RTreeRect(lat - rDeg, lat + rDeg, lng - rLng, lng + rLng);
        }

        /// <summary>Candidates (deduplicated, with distance) from an expanding RTree query.</summary>
        public List<(DTO_flight F, double DistKm)> QueryCandidates(RTreeNode root, double ownLat, double ownLng, int want)
        {
            var found = new List<DTO_flight>();
            double r = InitialRadiusDeg;
            while (true)
            {
                found.Clear();
                root.Query(Box(ownLat, ownLng, r), found);
                if (found.Count >= want || r >= MaxRadiusDeg) break;
                r = Math.Min(MaxRadiusDeg, r * 2);
            }

            var withDist = found
                .GroupBy(f => f.icao24).Select(g => g.First())
                .Select(f => (F: f, DistKm: DeadReckoning.DistanceM(ownLat, ownLng, f.Latitude, f.Longitude) / 1000.0))
                .OrderBy(x => x.DistKm).ToList();

            // Second pass: make the box cover the K-th distance (box corners vs. inscribed circle).
            if (withDist.Count >= want)
            {
                double needDeg = withDist[want - 1].DistKm / 111.0 * 1.05;
                if (needDeg > r)
                {
                    found.Clear();
                    root.Query(Box(ownLat, ownLng, Math.Min(MaxRadiusDeg, needDeg)), found);
                    withDist = found
                        .GroupBy(f => f.icao24).Select(g => g.First())
                        .Select(f => (F: f, DistKm: DeadReckoning.DistanceM(ownLat, ownLng, f.Latitude, f.Longitude) / 1000.0))
                        .OrderBy(x => x.DistKm).ToList();
                }
            }
            return withDist;
        }

        /// <summary>
        /// Select the nearest K with hysteresis. lookup (optional) resolves current members that fell outside the
        /// query box so they can still be compared fairly.
        /// </summary>
        public IReadOnlyList<NearestEntry> Select(RTreeNode root, double ownLat, double ownLng, Func<string, DTO_flight?>? lookup = null)
        {
            // Ask for a few more than K so a challenger set exists.
            var cands = QueryCandidates(root, ownLat, ownLng, K + 2);
            var byId = cands.ToDictionary(c => c.F.icao24, c => c);

            // Current members still alive.
            var members = new List<(DTO_flight F, double DistKm)>();
            foreach (var id in _slotOf.Keys.ToList())
            {
                if (byId.TryGetValue(id, out var c)) { members.Add(c); continue; }
                var f = lookup?.Invoke(id);
                if (f != null)
                    members.Add((f, DeadReckoning.DistanceM(ownLat, ownLng, f.Latitude, f.Longitude) / 1000.0));
                else
                    _slotOf.Remove(id); // aircraft vanished
            }

            // K shrank: drop the farthest members.
            members.Sort((a, b) => a.DistKm.CompareTo(b.DistKm));
            while (members.Count > K)
            {
                _slotOf.Remove(members[^1].F.icao24);
                members.RemoveAt(members.Count - 1);
            }

            var memberIds = new HashSet<string>(members.Select(m => m.F.icao24));
            var challengers = cands.Where(c => !memberIds.Contains(c.F.icao24)).ToList(); // already sorted

            // Fill empty places with the closest challengers.
            int ci = 0;
            while (members.Count < K && ci < challengers.Count)
            {
                members.Add(challengers[ci]);
                memberIds.Add(challengers[ci].F.icao24);
                ci++;
            }

            // Swap with hysteresis.
            while (ci < challengers.Count)
            {
                members.Sort((a, b) => a.DistKm.CompareTo(b.DistKm));
                var worst = members[^1];
                var best = challengers[ci];
                if (best.DistKm < worst.DistKm * (1.0 - HysteresisRatio))
                {
                    _slotOf.Remove(worst.F.icao24);
                    members[^1] = best;
                    ci++;
                }
                else break;
            }

            // Stable slot assignment.
            var keep = new HashSet<string>(members.Select(m => m.F.icao24));
            foreach (var id in _slotOf.Keys.Where(id => !keep.Contains(id) || _slotOf[id] >= K).ToList())
                _slotOf.Remove(id);
            var used = new HashSet<int>(_slotOf.Values);
            int next = 0;
            foreach (var m in members.OrderBy(m => m.DistKm))
            {
                if (_slotOf.ContainsKey(m.F.icao24)) continue;
                while (used.Contains(next)) next++;
                _slotOf[m.F.icao24] = next;
                used.Add(next);
            }

            return members
                .OrderBy(m => m.DistKm)
                .Select(m => new NearestEntry(m.F, m.DistKm, BearingDeg(ownLat, ownLng, m.F.Latitude, m.F.Longitude), _slotOf[m.F.icao24]))
                .ToList();
        }

        public void Reset() => _slotOf.Clear();
    }
}
