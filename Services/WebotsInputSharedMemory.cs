using System;
using System.IO.MemoryMappedFiles;
using System.Threading;

namespace Moble_Proj01.Services
{
    public sealed record WebotsInput(uint Sequence, ManualKeys HeldKeys, double TimestampUnix, uint WriteCounter, uint WriterPid);

    /// <summary>
    /// Webots -> app shared memory (the reverse of <see cref="NearestSharedMemory"/>): the manual stick keys held in the
    /// Webots 3D view. Replaces POST /command "keys:..." (TCP connect + JSON per key change).
    /// The Webots supervisor is the only writer (sim3d/webots_input_shm.py); the app only reads.
    ///
    /// Layout (little endian, 64 B, mirrored in sim3d/webots_input_shm.py):
    ///    0 u32 magic 'MBWI' (0x4957424D)   4 u32 version (1)   8 u32 seq (seqlock, odd = writing)
    ///   12 u32 heldKeys (ManualKeys flags: 1 up, 2 down, 4 fwd, 8 back, 16 yaw left, 32 yaw right)
    ///   16 f64 timestampUnix (writer clock; re-written every 0.3 s while keys are held = keepalive)
    ///   24 u32 writeCounter   28 u32 writerPid   32..63 reserved
    ///
    /// After every write the writer sets the named auto-reset event <see cref="SignalName"/>, so the reader wakes at
    /// once instead of waiting for its next poll (<see cref="SharedMemoryWatcher"/>).
    /// </summary>
    public sealed unsafe class WebotsInputSharedMemory : IDisposable
    {
        public const string DefaultName = "Moble_Proj01_WebotsIn";
        public const string SignalName = "Moble_Proj01_WebotsIn_Changed";
        public const uint Magic = 0x4957424D;
        public const uint Version = 1;
        public const int TotalSize = 64;

        private readonly MemoryMappedFile _mmf;
        private readonly MemoryMappedViewAccessor _view;
        private byte* _p;
        private uint _writeCounter;

        private WebotsInputSharedMemory(MemoryMappedFile mmf, string name)
        {
            _mmf = mmf;
            Name = name;
            _view = mmf.CreateViewAccessor(0, TotalSize, MemoryMappedFileAccess.ReadWrite);
            _view.SafeMemoryMappedViewHandle.AcquirePointer(ref _p);
            _p += _view.PointerOffset;
        }

        public string Name { get; }

        /// <summary>Create or open the block. Either side may start first: an unwritten block reads as magic 0 = no input.</summary>
        public static WebotsInputSharedMemory Open(string name = DefaultName)
            => new(MemoryMappedFile.CreateOrOpen(name, TotalSize, MemoryMappedFileAccess.ReadWrite), name);

        /// <summary>The wake-up signal (create or open). Auto-reset: one Set wakes the one waiting reader once.</summary>
        public static EventWaitHandle OpenSignal(string name = SignalName)
            => new(false, EventResetMode.AutoReset, name);

        private uint* Seq => (uint*)(_p + 8);

        public uint CurrentSequence => Volatile.Read(ref *Seq);

        /// <summary>Seqlock read: false when the block was never written or no consistent copy was obtained.</summary>
        public bool TryRead(out WebotsInput? input, int maxRetries = 100)
        {
            input = null;
            for (int attempt = 0; attempt < maxRetries; attempt++)
            {
                uint s1 = Volatile.Read(ref *Seq);
                if ((s1 & 1) != 0) { Thread.SpinWait(20); continue; }
                Thread.MemoryBarrier();
                uint magic = *(uint*)_p;
                uint keys = *(uint*)(_p + 12);
                double ts = *(double*)(_p + 16);
                uint counter = *(uint*)(_p + 24);
                uint pid = *(uint*)(_p + 28);
                Thread.MemoryBarrier();
                if (Volatile.Read(ref *Seq) != s1) continue;
                if (magic != Magic) return false;
                input = new WebotsInput(s1, (ManualKeys)keys & ManualKeysMask, ts, counter, pid);
                return true;
            }
            return false;
        }

        private const ManualKeys ManualKeysMask = ManualKeys.Up | ManualKeys.Down | ManualKeys.Forward | ManualKeys.Back
                                                  | ManualKeys.YawLeft | ManualKeys.YawRight;

        /// <summary>Writer side (tests and C# tools; the real writer is the Webots supervisor in Python).</summary>
        public void Write(ManualKeys keys, double timestampUnix, EventWaitHandle? signal = null)
        {
            uint s = Volatile.Read(ref *Seq);
            if ((s & 1) != 0) s++; // recover from a crashed writer
            Volatile.Write(ref *Seq, s + 1);
            Thread.MemoryBarrier();
            *(uint*)(_p + 4) = Version;
            *(uint*)(_p + 12) = (uint)keys;
            *(double*)(_p + 16) = timestampUnix;
            *(uint*)(_p + 24) = ++_writeCounter;
            *(uint*)(_p + 28) = (uint)Environment.ProcessId;
            *(uint*)_p = Magic;
            Thread.MemoryBarrier();
            Volatile.Write(ref *Seq, s + 2);
            signal?.Set();
        }

        public void Dispose()
        {
            if (_p != null)
            {
                _view.SafeMemoryMappedViewHandle.ReleasePointer();
                _p = null;
            }
            _view.Dispose();
            _mmf.Dispose();
        }
    }
}
