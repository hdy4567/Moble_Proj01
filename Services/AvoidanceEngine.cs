using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Moble_Proj01.Data;
using Moble_Proj01.Form;

namespace Moble_Proj01.Services
{
    public enum AvoidanceMode
    {
        Auto,
        Manual,
        RuleOnly,
        RlAssisted
    }

    public sealed record AvoidanceCommand(
        double DeltaHeadingDeg,
        double DeltaSpeedMps,
        bool HardInterlockActive,
        bool UsedOnnxFallback,
        double InferenceMs,
        string ActiveSource);

    public sealed record CpaAlertInfo(
        string Icao24,
        string Callsign,
        double CurrentDistKm,
        double CpaDistKm,
        double TimeToCpaSec,
        bool InterlockTriggered);

    public sealed record TelemetrySnapshot(
        double OwnLat,
        double OwnLng,
        double OwnHeadingDeg,
        double OwnSpeedMps,
        double SafetyKm,
        AvoidanceMode Mode,
        AvoidanceCommand LastCommand,
        IReadOnlyList<DTO_flight> NearbyAircraft,
        IReadOnlyList<CpaAlertInfo> CpaAlerts,
        DateTime TimestampUtc,
        double? TargetLat = null,
        double? TargetLng = null);

    /// <summary>
    /// 100ms Fast Loop collision avoidance engine for WinForms.
    /// Runs OnnxRuntime (&lt;5ms) with Hard Interlock &amp; rule fallback.
    /// </summary>
    public sealed class AvoidanceEngine : IDisposable
    {
        public const int KNearest = 5;
        public const int FeaturesPerAircraft = 5;
        public const int OwnshipFeatures = 3;
        public const int ObsDim = KNearest * FeaturesPerAircraft + OwnshipFeatures; // 28

        public const double MaxRangeKm = 50.0;
        public const double MaxRelSpeedMps = 500.0;
        public const double MinOwnSpeedMps = 60.0;
        public const double MaxOwnSpeedMps = 350.0;
        public const double MaxDeltaHeadingDeg = 15.0;
        public const double MaxDeltaSpeedMps = 10.0;
        public const double CpaLookaheadSec = 60.0;
        public const double MinSafetyKm = 1.0;
        public const double MaxSafetyKm = 50.0;

        private readonly object _lock = new();
        private readonly InferenceSession? _session;
        private readonly string? _inputName;
        private CancellationTokenSource? _cts;
        private Task? _loopTask;

        private double _ownLat = 37.5665;
        private double _ownLng = 126.9780;
        private double _ownHeadingDeg = 0.0;
        private double _ownSpeedMps = 220.0;
        private double _safetyKm = 5.0;
        private double? _targetLat;
        private double? _targetLng;
        private AvoidanceMode _mode = AvoidanceMode.Manual; // MANUAL by default; AUTO only when the owner switches it on
        private AvoidanceProfile _profile = AvoidanceProfile.AircraftDefault;

        /// <summary>Vehicle scale (aircraft / drone). Setting it also resets the safety radius to the profile default.</summary>
        public AvoidanceProfile Profile
        {
            get { lock (_lock) return _profile; }
            set
            {
                if (value == null) return;
                lock (_lock)
                {
                    if (ReferenceEquals(_profile, value)) return;
                    _profile = value;
                    _safetyKm = value.DefaultSafetyKm;
                }
            }
        }
        private RTreeNode _spatialTree = new(new RTreeRect(-90, 90, -180, 180));
        private TelemetrySnapshot _latestSnapshot;

        public event EventHandler<AvoidanceCommand>? OnCommandComputed;

        public AvoidanceEngine(string? onnxModelPath = null)
        {
            string resolvedPath = onnxModelPath ?? Path.Combine(
                AppContext.BaseDirectory, "assets", "models", "avoidance_policy.onnx");

            if (File.Exists(resolvedPath))
            {
                try
                {
                    var opts = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
                    _session = new InferenceSession(resolvedPath, opts);
                    _inputName = _session.InputMetadata.Keys.FirstOrDefault() ?? "obs";
                }
                catch
                {
                    _session = null;
                }
            }

            _latestSnapshot = new TelemetrySnapshot(
                _ownLat, _ownLng, _ownHeadingDeg, _ownSpeedMps,
                _safetyKm, _mode,
                new AvoidanceCommand(0, 0, false, _session == null, 0, "INIT"),
                Array.Empty<DTO_flight>(),
                Array.Empty<CpaAlertInfo>(),
                DateTime.UtcNow);
        }

        public void Start()
        {
            if (_loopTask != null) return;
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _loopTask = Task.Run(async () =>
            {
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
                while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                {
                    var cmd = StepOnce();
                    OnCommandComputed?.Invoke(this, cmd);
                }
            }, token);
        }

        public void Stop()
        {
            _cts?.Cancel();
            _loopTask = null;
        }

        public void UpdateWorldState(double ownLat, double ownLng, double ownHeadingDeg, double ownSpeedMps, RTreeNode spatialTree)
        {
            lock (_lock)
            {
                _ownLat = ownLat;
                _ownLng = ownLng;
                _ownHeadingDeg = ownHeadingDeg;
                _ownSpeedMps = ownSpeedMps;
                _spatialTree = spatialTree;
            }
        }

        public bool TryUpdateParams(
            double? safetyKm,
            AvoidanceMode? mode,
            out string message,
            double? targetLat = null,
            double? targetLng = null,
            bool clearTarget = false)
        {
            lock (_lock)
            {
                if (safetyKm.HasValue && (safetyKm.Value < _profile.MinSafetyKm || safetyKm.Value > MaxSafetyKm))
                {
                    message = $"safety_km must be between {_profile.MinSafetyKm} and {MaxSafetyKm}.";
                    return false;
                }
                if (clearTarget)
                {
                    _targetLat = null;
                    _targetLng = null;
                }
                else if (targetLat.HasValue && targetLng.HasValue)
                {
                    _targetLat = Math.Clamp(targetLat.Value, -89.9, 89.9);
                    _targetLng = Math.Clamp(targetLng.Value, -180.0, 180.0);
                }
                if (safetyKm.HasValue) _safetyKm = safetyKm.Value;
                if (mode.HasValue) _mode = mode.Value;
                string tgt = _targetLat.HasValue && _targetLng.HasValue
                    ? $", target=({_targetLat.Value:F4}, {_targetLng.Value:F4})"
                    : ", target=none";
                message = $"Updated safety_km={_safetyKm:F1}, mode={_mode}{tgt}";
                return true;
            }
        }

        public TelemetrySnapshot GetSnapshot()
        {
            lock (_lock)
            {
                return _latestSnapshot;
            }
        }

        public AvoidanceCommand StepOnce()
        {
            double ownLat, ownLng, ownHdg, ownSpd, safetyKm;
            double? targetLat, targetLng;
            AvoidanceMode mode;
            RTreeNode tree;
            AvoidanceProfile profile;

            lock (_lock)
            {
                profile = _profile;
                ownLat = _ownLat;
                ownLng = _ownLng;
                ownHdg = _ownHeadingDeg;
                ownSpd = _ownSpeedMps;
                safetyKm = _safetyKm;
                targetLat = _targetLat;
                targetLng = _targetLng;
                mode = _mode;
                tree = _spatialTree;
            }

            double rangeDeg = 0.5;
            var candidates = new List<DTO_flight>();
            tree.Query(new RTreeRect(ownLat - rangeDeg, ownLat + rangeDeg, ownLng - rangeDeg, ownLng + rangeDeg), candidates);

            double cosLat = Math.Max(0.1, Math.Cos(ownLat * Math.PI / 180.0));
            var nearby = new List<(double DistKm, double DxKm, double DyKm, DTO_flight Flight)>(candidates.Count);
            foreach (var f in candidates)
            {
                double dyKm = (f.Latitude - ownLat) * 111.0;
                double dxKm = (f.Longitude - ownLng) * 111.0 * cosLat;
                double distKm = Math.Sqrt(dxKm * dxKm + dyKm * dyKm);
                nearby.Add((distKm, dxKm, dyKm, f));
            }
            nearby.Sort((a, b) => a.DistKm.CompareTo(b.DistKm));

            var cpaAlerts = new List<CpaAlertInfo>();
            bool interlockTriggered = false;
            double bestRuleDh = 0.0;
            double bestRuleDs = 0.0;
            double minCritScore = double.MaxValue;

            double ownRad = ownHdg * Math.PI / 180.0;
            double ovxKmS = (ownSpd / 1000.0) * Math.Sin(ownRad);
            double ovyKmS = (ownSpd / 1000.0) * Math.Cos(ownRad);

            foreach (var item in nearby.Take(KNearest))
            {
                double irad = item.Flight.TrueTrack * Math.PI / 180.0;
                double ivxKmS = (item.Flight.Velocity / 1000.0) * Math.Sin(irad);
                double ivyKmS = (item.Flight.Velocity / 1000.0) * Math.Cos(irad);

                double rvx = ivxKmS - ovxKmS;
                double rvy = ivyKmS - ovyKmS;
                double rvSq = rvx * rvx + rvy * rvy;
                double tcpa = rvSq < 1e-12 ? 0.0 : -(item.DxKm * rvx + item.DyKm * rvy) / rvSq;
                double tcpaClamped = Math.Clamp(tcpa, 0.0, CpaLookaheadSec);
                double cpaDist = Math.Sqrt(
                    Math.Pow(item.DxKm + rvx * tcpaClamped, 2) +
                    Math.Pow(item.DyKm + rvy * tcpaClamped, 2));

                bool triggered = item.DistKm < safetyKm || (tcpa >= 0.0 && tcpa <= CpaLookaheadSec && cpaDist < safetyKm);
                if (triggered || cpaDist < safetyKm * 1.5)
                {
                    cpaAlerts.Add(new CpaAlertInfo(item.Flight.icao24, item.Flight.Callsign, item.DistKm, cpaDist, tcpa, triggered));
                }

                if (triggered)
                {
                    interlockTriggered = true;
                    double score = Math.Min(item.DistKm, cpaDist);
                    if (score < minCritScore)
                    {
                        minCritScore = score;
                        double bearing = (Math.Atan2(item.DxKm, item.DyKm) * 180.0 / Math.PI + 360.0) % 360.0;
                        double relBearing = ((bearing - ownHdg + 540.0) % 360.0) - 180.0;
                        bestRuleDh = Math.Abs(relBearing) < 15.0 ? MaxDeltaHeadingDeg : (relBearing >= 0.0 ? -MaxDeltaHeadingDeg : MaxDeltaHeadingDeg);
                        bestRuleDs = -profile.MaxDeltaSpeedMps * 0.5;
                    }
                }
            }

            double? goalBearingDeg = null;
            double goalDistKm = double.MaxValue;
            if (targetLat.HasValue && targetLng.HasValue)
            {
                double gdyKm = (targetLat.Value - ownLat) * 111.0;
                double gdxKm = (targetLng.Value - ownLng) * 111.0 * cosLat;
                goalDistKm = Math.Sqrt(gdxKm * gdxKm + gdyKm * gdyKm);
                goalBearingDeg = (Math.Atan2(gdxKm, gdyKm) * 180.0 / Math.PI + 360.0) % 360.0;
            }

            AvoidanceCommand cmd;
            if (interlockTriggered)
            {
                cmd = new AvoidanceCommand(
                    Math.Clamp(bestRuleDh, -MaxDeltaHeadingDeg, MaxDeltaHeadingDeg),
                    Math.Clamp(bestRuleDs, -profile.MaxDeltaSpeedMps, profile.MaxDeltaSpeedMps),
                    HardInterlockActive: true,
                    UsedOnnxFallback: false,
                    InferenceMs: 0.0,
                    ActiveSource: "HARD_INTERLOCK");
            }
            else if (mode == AvoidanceMode.Manual || mode == AvoidanceMode.RuleOnly || _session == null || _inputName == null)
            {
                string src = mode == AvoidanceMode.Manual ? "MANUAL" : "RULE_NOMINAL";
                cmd = new AvoidanceCommand(0.0, 0.0, false, _session == null, 0.0, src);
            }
            else if (goalBearingDeg.HasValue && goalDistKm < profile.GoalReachedKm)
            {
                cmd = new AvoidanceCommand(0.0, 0.0, false, false, 0.0, "GOAL_REACHED");
            }
            else
            {
                cmd = RunOnnxWithFallback(nearby, ownHdg, ownSpd, ovxKmS * 1000.0, ovyKmS * 1000.0, goalBearingDeg, profile);
            }

            lock (_lock)
            {
                _latestSnapshot = new TelemetrySnapshot(
                    ownLat, ownLng, ownHdg, ownSpd, safetyKm, mode, cmd,
                    nearby.Take(KNearest).Select(x => x.Flight).ToList(),
                    cpaAlerts,
                    DateTime.UtcNow,
                    targetLat,
                    targetLng);
            }
            return cmd;
        }

        private AvoidanceCommand RunOnnxWithFallback(
            List<(double DistKm, double DxKm, double DyKm, DTO_flight Flight)> nearby,
            double ownHdg,
            double ownSpd,
            double ovxMps,
            double ovyMps,
            double? goalBearingDeg,
            AvoidanceProfile profile)
        {
            // 목표 방위각만큼 좌표계를 회전시켜 기존 "북쪽(0°) 목표" 학습 모델이 임의의 목표 방향으로 피하면서 비행하도록 변환
            double frameAngleDeg = goalBearingDeg ?? 0.0;
            double frameRad = frameAngleDeg * Math.PI / 180.0;
            double cosF = Math.Cos(frameRad);
            double sinF = Math.Sin(frameRad);

            var obs = new float[ObsDim];
            int count = Math.Min(KNearest, nearby.Count);
            for (int i = 0; i < count; i++)
            {
                var item = nearby[i];
                double irad = item.Flight.TrueTrack * Math.PI / 180.0;
                double dvxMps = item.Flight.Velocity * Math.Sin(irad) - ovxMps;
                double dvyMps = item.Flight.Velocity * Math.Cos(irad) - ovyMps;

                // 시계방향 frameAngleDeg 회전의 역변환 (-frameAngleDeg 회전)
                double rotDx = item.DxKm * cosF - item.DyKm * sinF;
                double rotDy = item.DxKm * sinF + item.DyKm * cosF;
                double rotDvx = dvxMps * cosF - dvyMps * sinF;
                double rotDvy = dvxMps * sinF + dvyMps * cosF;

                int b = i * FeaturesPerAircraft;
                obs[b + 0] = (float)Math.Clamp(rotDx / MaxRangeKm, -1.0, 1.0);
                obs[b + 1] = (float)Math.Clamp(rotDy / MaxRangeKm, -1.0, 1.0);
                obs[b + 2] = (float)Math.Clamp(rotDvx / MaxRelSpeedMps, -1.0, 1.0);
                obs[b + 3] = (float)Math.Clamp(rotDvy / MaxRelSpeedMps, -1.0, 1.0);
                obs[b + 4] = (float)Math.Clamp(item.DistKm / MaxRangeKm, 0.0, 1.0);
            }

            int ownBase = KNearest * FeaturesPerAircraft;
            double relOwnHdgDeg = ownHdg - frameAngleDeg;
            double rad = relOwnHdgDeg * Math.PI / 180.0;
            obs[ownBase + 0] = (float)profile.ObsOwnSpeed(ownSpd); // drone 0..15 m/s -> model's 60..350 m/s range
            obs[ownBase + 1] = (float)Math.Sin(rad);
            obs[ownBase + 2] = (float)Math.Cos(rad);

            var sw = Stopwatch.StartNew();
            try
            {
                var tensor = new DenseTensor<float>(obs, new[] { 1, ObsDim });
                var inputs = new List<NamedOnnxValue> { NamedOnnxValue.CreateFromTensor(_inputName!, tensor) };
                using var results = _session!.Run(inputs);
                var output = results.First().AsEnumerable<float>().ToArray();
                sw.Stop();

                double dh = Math.Clamp(output[0] * MaxDeltaHeadingDeg, -MaxDeltaHeadingDeg, MaxDeltaHeadingDeg);
                if (goalBearingDeg.HasValue)
                {
                    double headingErr = ((goalBearingDeg.Value - ownHdg + 540.0) % 360.0) - 180.0;
                    double guidancePull = Math.Clamp(headingErr * 0.35, -10.0, 10.0);
                    dh = Math.Clamp(dh + guidancePull, -MaxDeltaHeadingDeg, MaxDeltaHeadingDeg);
                }
                double ds = Math.Clamp(output[1] * profile.MaxDeltaSpeedMps, -profile.MaxDeltaSpeedMps, profile.MaxDeltaSpeedMps);
                return new AvoidanceCommand(dh, ds, false, false, sw.Elapsed.TotalMilliseconds, goalBearingDeg.HasValue ? "ONNX_RL+GOAL" : "ONNX_RL");
            }
            catch
            {
                sw.Stop();
                return new AvoidanceCommand(0.0, 0.0, false, true, sw.Elapsed.TotalMilliseconds, "RULE_FALLBACK");
            }
        }

        public void Dispose()
        {
            Stop();
            _session?.Dispose();
            _cts?.Dispose();
        }
    }
}
