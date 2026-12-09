using Moble_Proj01.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Moble_Proj01.Form
{
    /// <summary>
    /// Webots 3D view -> app over shared memory (Moble_Proj01_WebotsIn) instead of POST /command "keys:...":
    ///   Webots writes the held stick set (seqlock) and sets the named event
    ///   -> SharedMemoryWatcher thread wakes (event, or the 50 ms poll as a safety net)
    ///   -> BeginInvoke -> SetWebotsKeys -> ManualTick (sends to ArduPilot at once on a change).
    /// One-shot hotkeys ("key:auto" …) and the thermal sensor stay on HTTP: they need a reply.
    /// Latency = app UI-thread receive time − Webots write time (same PC clock), kept for GET /webots-in.
    /// </summary>
    public partial class MapView
    {
        private static readonly TimeSpan WebotsInputPoll = TimeSpan.FromMilliseconds(50);
        private const int LatencySamples = 512;

        private WebotsInputSharedMemory? _webotsIn;
        private EventWaitHandle? _webotsInSignal;
        private SharedMemoryWatcher? _webotsInWatcher;
        private readonly Queue<double> _webotsInLatencyMs = new();
        private readonly object _webotsInLock = new();
        private long _webotsInUpdates;

        private void StartWebotsInput()
        {
            try
            {
                _webotsIn = WebotsInputSharedMemory.Open();
                _webotsInSignal = WebotsInputSharedMemory.OpenSignal();
                _webotsInWatcher = new SharedMemoryWatcher("webots-in", () => _webotsIn.CurrentSequence, _webotsInSignal, WebotsInputPoll);
                _webotsInWatcher.Changed += OnWebotsInputChanged;
                _webotsInWatcher.Start();
            }
            catch
            {
                StopWebotsInput(); // no shared memory: Webots falls back to HTTP "keys:" by itself
            }
            this.FormClosing += (s, e) => StopWebotsInput();
        }

        private void StopWebotsInput()
        {
            _webotsInWatcher?.Dispose();
            _webotsInWatcher = null;
            _webotsInSignal?.Dispose();
            _webotsInSignal = null;
            _webotsIn?.Dispose();
            _webotsIn = null;
        }

        /// <summary>Watcher thread: read the block and hand the keys to the UI thread (all flight state lives there).</summary>
        private void OnWebotsInputChanged()
        {
            var shm = _webotsIn;
            if (shm == null || !shm.TryRead(out var input) || input == null) return;
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                BeginInvoke(new Action(() =>
                {
                    RecordWebotsInputLatency(input.TimestampUnix);
                    SetWebotsKeys(input.HeldKeys);
                }));
            }
            catch (InvalidOperationException) { /* closing */ }
        }

        private void RecordWebotsInputLatency(double writtenUnix)
        {
            double ms = ((DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds - writtenUnix) * 1000.0;
            if (ms < 0 || ms > 5000) return; // clock jump or a stale block from an earlier run
            lock (_webotsInLock)
            {
                _webotsInUpdates++;
                _webotsInLatencyMs.Enqueue(ms);
                while (_webotsInLatencyMs.Count > LatencySamples) _webotsInLatencyMs.Dequeue();
            }
        }

        /// <summary>GET /webots-in: shared-memory input path status and latency (ms) of the last samples.</summary>
        private object WebotsInputStats()
        {
            double[] xs;
            long n;
            lock (_webotsInLock) { xs = _webotsInLatencyMs.ToArray(); n = _webotsInUpdates; }
            return new
            {
                shm = _webotsIn != null,
                name = WebotsInputSharedMemory.DefaultName,
                poll_ms = WebotsInputPoll.TotalMilliseconds,
                updates = n,
                event_wakeups = _webotsInWatcher?.EventWakeups ?? 0,
                poll_wakeups = _webotsInWatcher?.PollWakeups ?? 0,
                latency_ms = LatencySummary(xs),
            };
        }

        public static object? LatencySummary(IReadOnlyList<double> xs)
        {
            if (xs.Count == 0) return null;
            var s = xs.OrderBy(x => x).ToArray();
            double P(double q) => s[Math.Min(s.Length - 1, (int)Math.Floor(q * (s.Length - 1) + 0.5))];
            return new { n = s.Length, p50 = Math.Round(P(0.50), 3), p95 = Math.Round(P(0.95), 3), max = Math.Round(s[^1], 3) };
        }
    }
}
