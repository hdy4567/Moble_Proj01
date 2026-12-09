using Moble_Proj01.Data;
using Moble_Proj01.Services;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Moble_Proj01.Form
{
    /// <summary>
    /// VIRTUAL TESTBED glue (see Services/VirtualTestbed.cs). Removable: delete this file, VirtualTestbed.cs and the
    /// three lines marked "VIRTUAL TESTBED HOOK" in MapView.cs.
    /// Chat: "testbed headon" | "testbed crossing" | "testbed overtake" | "testbed mix" | "testbed off"
    /// Env : MOBLE_TESTBED=headon|crossing|overtake|mix  (starts on the first tick, anchored at the own drone)
    /// </summary>
    public partial class MapView
    {
        private readonly VirtualTestbed _testbed = new VirtualTestbed();
        private string? _testbedPending = Environment.GetEnvironmentVariable("MOBLE_TESTBED");

        /// <summary>Called every dead-reckoning tick: adds the virtual aircraft to the predicted set.</summary>
        private void MergeTestbed(Dictionary<string, DTO_flight> dict, double now)
        {
            if (!string.IsNullOrWhiteSpace(_testbedPending))
            {
                string s = _testbedPending!;
                _testbedPending = null;
                StartTestbed(s, now);
            }
            if (!_testbed.Active) return;
            foreach (var f in _testbed.Step(now))
            {
                if (destroyedFlights.Contains(f.icao24)) continue;
                dict[f.icao24] = f;
            }
        }

        private void StartTestbed(string scenario, double now)
        {
            try
            {
                // 이전 시나리오에서 충돌로 지워진 가상 기체도 다시 나오게 함
                destroyedFlights.RemoveWhere(VirtualTestbed.IsVirtual);
                _testbed.Start(scenario, gMapControl1.Position.Lat, gMapControl1.Position.Lng, _ownAltM, mainTrack, now);
                AppendChatLineSafe($"[TESTBED] '{_testbed.Scenario}' 시작: 가상 기체 {_testbed.Step(now).Count}대 (id tb-*, TEST*)");
            }
            catch (ArgumentException ex)
            {
                AppendChatLineSafe($"[TESTBED] {ex.Message}");
            }
        }

        /// <summary>
        /// The legacy collision check (Bumffercar) "eats" everything within 0.3 deg (~33 km), which would delete the
        /// virtual aircraft the moment they spawn. Virtual aircraft only collide inside VirtualTestbed.CollisionM.
        /// </summary>
        private static bool TestbedSurvivesCollision(DTO_flight f, double ownLat, double ownLng) =>
            VirtualTestbed.IsVirtual(f.icao24)
            && DeadReckoning.DistanceM(ownLat, ownLng, f.Latitude, f.Longitude) > VirtualTestbed.CollisionM;

        /// <summary>Chat / POST /command hook. Returns true when the text was a testbed command.</summary>
        private bool TryHandleTestbedCommand(string query)
        {
            var parts = query.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0 || !(parts[0].Equals("testbed", StringComparison.OrdinalIgnoreCase) || parts[0] == "테스트베드"))
                return false;
            string arg = parts.Length > 1 ? parts[1].ToLowerInvariant() : "";
            if (arg is "off" or "stop" or "끄기")
            {
                _testbed.Stop();
                AppendChatLineSafe("[TESTBED] 꺼짐: 가상 기체 제거");
            }
            else if (VirtualTestbed.Scenarios.Contains(arg))
            {
                StartTestbed(arg, NowUnix());
            }
            else
            {
                AppendChatLineSafe($"[TESTBED] 사용법: testbed {string.Join("|", VirtualTestbed.Scenarios)}|off");
            }
            return true;
        }
    }
}
