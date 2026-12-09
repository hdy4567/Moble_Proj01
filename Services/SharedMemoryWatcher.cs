using System;
using System.Threading;

namespace Moble_Proj01.Services
{
    /// <summary>
    /// Polling + event layer for a seqlock shared memory block.
    ///
    /// One background thread waits on the writer's named event (wakes within microseconds of a write) with a timeout
    /// (<see cref="PollInterval"/>): if the event is missed or the writer cannot signal, the timeout re-checks the
    /// sequence anyway, so a change is never lost for longer than one poll. A wake-up only calls
    /// <see cref="Changed"/> when the sequence moved to a new even value (a finished write), so the consumer never
    /// sees the same write twice and never a half-written one.
    /// </summary>
    public sealed class SharedMemoryWatcher : IDisposable
    {
        private readonly Func<uint> _readSequence;
        private readonly WaitHandle? _signal;
        private readonly Thread _thread;
        private readonly ManualResetEventSlim _stop = new(false);
        private uint _lastSeq;

        /// <param name="readSequence">Current seqlock value of the block.</param>
        /// <param name="signal">Writer's "data changed" event; null = poll only.</param>
        /// <param name="pollInterval">Re-check period when no event arrives.</param>
        public SharedMemoryWatcher(string name, Func<uint> readSequence, WaitHandle? signal, TimeSpan pollInterval)
        {
            _readSequence = readSequence;
            _signal = signal;
            PollInterval = pollInterval;
            _lastSeq = readSequence();
            _thread = new Thread(Run) { IsBackground = true, Name = $"shm-watch:{name}" };
        }

        public TimeSpan PollInterval { get; }

        /// <summary>Raised on the watcher thread for every new finished write.</summary>
        public event Action? Changed;

        /// <summary>Changes seen right after the event fired.</summary>
        public long EventWakeups => Interlocked.Read(ref _eventWakeups);

        /// <summary>Changes found only by the poll timeout (event missed or not signalled).</summary>
        public long PollWakeups => Interlocked.Read(ref _pollWakeups);

        private long _eventWakeups, _pollWakeups;

        public void Start() => _thread.Start();

        private void Run()
        {
            var handles = _signal != null ? new[] { _stop.WaitHandle, _signal } : new[] { _stop.WaitHandle };
            while (true)
            {
                int which = WaitHandle.WaitAny(handles, PollInterval);
                if (which == 0) return; // stop
                bool byEvent = which == 1;
                if (!CheckOnce()) continue;
                if (byEvent) Interlocked.Increment(ref _eventWakeups);
                else Interlocked.Increment(ref _pollWakeups);
            }
        }

        /// <summary>One check: raises <see cref="Changed"/> and returns true if a new finished write is there.</summary>
        public bool CheckOnce()
        {
            uint s = _readSequence();
            if ((s & 1) != 0 || s == _lastSeq) return false; // writing now (the next event/poll catches it) or no change
            _lastSeq = s;
            try { Changed?.Invoke(); } catch { /* a consumer error must not kill the watcher */ }
            return true;
        }

        public void Dispose()
        {
            _stop.Set();
            if (_thread.IsAlive) _thread.Join(1000);
            _stop.Dispose();
        }
    }
}
