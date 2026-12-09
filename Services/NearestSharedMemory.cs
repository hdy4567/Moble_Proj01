using System;
using System.Collections.Generic;
using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;

namespace Moble_Proj01.Services
{
    public sealed record OwnshipFrame(
        double Lat, double Lng, double AltM, double HeadingDeg, double SpeedMps,
        int Source,               // 0 = keyboard / RL (no SITL), 1 = ArduPilot SITL
        float TempC = float.NaN,  // SITL SCALED_PRESSURE temperature (real sim value, not synthetic)
        float RollDeg = 0, float PitchDeg = 0, float BatteryV = float.NaN);

    public sealed record SharedAircraft(
        string Icao24, string Callsign, double Lat, double Lng, float AltM, float TrackDeg, float SpeedMps,
        float VerticalRateMps, float SynthTempC, float DistKm, int Slot, uint Flags);

    public sealed record SharedSnapshot(
        uint Sequence, uint FrameCounter, int K, double TimestampUnix, OwnshipFrame Own, IReadOnlyList<SharedAircraft> Aircraft);

    /// <summary>
    /// Named Windows shared memory block carrying the nearest-K set for other processes (Webots supervisor).
    ///
    /// Layout (little endian, see docs/shared_memory_layout.md, mirrored in sim3d/shm_reader.py):
    ///   header 128 B
    ///     0 u32 magic 'MBNK' (0x4B4E424D)   4 u32 version (1)   8 u32 seq (seqlock, odd = writing)
    ///    12 u32 count   16 u32 capacity   20 u32 recordSize   24 u32 k   28 u32 ownSource
    ///    32 f64 timestampUnix  40 f64 ownLat  48 f64 ownLng  56 f64 ownAltM  64 f64 ownHeadingDeg  72 f64 ownSpeedMps
    ///    80 f32 ownTempC  84 f32 ownRollDeg  88 f32 ownPitchDeg  92 f32 ownBatteryV  96 u32 frameCounter  100..127 reserved
    ///   record 64 B × capacity
    ///     0 char[8] icao24   8 char[8] callsign   16 f64 lat   24 f64 lng   32 f32 altM   36 f32 trackDeg
    ///    40 f32 speedMps   44 f32 vrateMps   48 f32 synthTempC (SYNTHETIC)   52 f32 distKm   56 i32 slot   60 u32 flags
    ///   flags: bit0 = stale (no fix for &gt; cutoff), bit1 = temperature is synthetic (always set)
    ///
    /// Seqlock: the writer makes seq odd, writes, then makes it even again. A reader copies the block and accepts
    /// it only if seq was even and unchanged before and after the copy, so it never sees half-written data.
    /// </summary>
    public sealed unsafe class NearestSharedMemory : IDisposable
    {
        public const string DefaultName = "Moble_Proj01_NearestK";
        public const uint Magic = 0x4B4E424D;
        public const uint Version = 1;
        public const int HeaderSize = 128;
        public const int RecordSize = 64;
        public const int Capacity = 256;
        public const int TotalSize = HeaderSize + RecordSize * Capacity;
        public const uint FlagStale = 1;
        public const uint FlagSynthTemp = 2;

        private readonly MemoryMappedFile _mmf;
        private readonly MemoryMappedViewAccessor _view;
        private byte* _p;
        private uint _frameCounter;

        private NearestSharedMemory(MemoryMappedFile mmf)
        {
            _mmf = mmf;
            _view = mmf.CreateViewAccessor(0, TotalSize, MemoryMappedFileAccess.ReadWrite);
            _view.SafeMemoryMappedViewHandle.AcquirePointer(ref _p);
            _p += _view.PointerOffset;
        }

        public string Name { get; private set; } = DefaultName;

        /// <summary>Create (or open) the block for writing and stamp the static header fields.</summary>
        public static NearestSharedMemory CreateWriter(string name = DefaultName)
        {
            var shm = new NearestSharedMemory(MemoryMappedFile.CreateOrOpen(name, TotalSize, MemoryMappedFileAccess.ReadWrite)) { Name = name };
            var p = shm._p;
            *(uint*)(p + 4) = Version;
            *(uint*)(p + 16) = Capacity;
            *(uint*)(p + 20) = RecordSize;
            Thread.MemoryBarrier();
            *(uint*)(p + 0) = Magic;
            return shm;
        }

        /// <summary>Open an existing block (for tests / other C# readers).</summary>
        public static NearestSharedMemory OpenExisting(string name = DefaultName)
            => new(MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.ReadWrite)) { Name = name };

        private uint* Seq => (uint*)(_p + 8);

        internal void BeginWrite()
        {
            uint s = Volatile.Read(ref *Seq);
            if ((s & 1) != 0) s++; // recover from a crashed writer
            Volatile.Write(ref *Seq, s + 1);
            Thread.MemoryBarrier();
        }

        internal void EndWrite()
        {
            Thread.MemoryBarrier();
            uint s = Volatile.Read(ref *Seq);
            Volatile.Write(ref *Seq, s + 1);
        }

        private static void WriteAscii(byte* dst, string? s, int len)
        {
            for (int i = 0; i < len; i++) dst[i] = 0;
            if (string.IsNullOrEmpty(s)) return;
            int n = Math.Min(len, s.Length);
            for (int i = 0; i < n; i++) dst[i] = s[i] < 128 ? (byte)s[i] : (byte)'?';
        }

        public void Write(OwnshipFrame own, IReadOnlyList<NearestEntry> entries, int k, double timestampUnix)
        {
            BeginWrite();
            try
            {
                WritePayload(own, entries, k, timestampUnix);
            }
            finally
            {
                EndWrite();
            }
        }

        internal void WritePayload(OwnshipFrame own, IReadOnlyList<NearestEntry> entries, int k, double timestampUnix)
        {
            var p = _p;
            int count = Math.Min(entries.Count, Capacity);
            *(uint*)(p + 12) = (uint)count;
            *(uint*)(p + 24) = (uint)k;
            *(uint*)(p + 28) = (uint)own.Source;
            *(double*)(p + 32) = timestampUnix;
            *(double*)(p + 40) = own.Lat;
            *(double*)(p + 48) = own.Lng;
            *(double*)(p + 56) = own.AltM;
            *(double*)(p + 64) = own.HeadingDeg;
            *(double*)(p + 72) = own.SpeedMps;
            *(float*)(p + 80) = own.TempC;
            *(float*)(p + 84) = own.RollDeg;
            *(float*)(p + 88) = own.PitchDeg;
            *(float*)(p + 92) = own.BatteryV;
            *(uint*)(p + 96) = ++_frameCounter;

            for (int i = 0; i < count; i++)
            {
                var e = entries[i];
                var f = e.Flight;
                byte* r = p + HeaderSize + i * RecordSize;
                WriteAscii(r, f.icao24, 8);
                WriteAscii(r + 8, f.Callsign, 8);
                *(double*)(r + 16) = f.Latitude;
                *(double*)(r + 24) = f.Longitude;
                *(float*)(r + 32) = (float)f.AltitudeM;
                *(float*)(r + 36) = (float)f.TrueTrack;
                *(float*)(r + 40) = (float)f.Velocity;
                *(float*)(r + 44) = (float)f.VerticalRate;
                *(float*)(r + 48) = (float)f.SynthTempC;
                *(float*)(r + 52) = (float)e.DistanceKm;
                *(int*)(r + 56) = e.Slot;
                *(uint*)(r + 60) = FlagSynthTemp | (f.IsStale ? FlagStale : 0u);
            }
        }

        /// <summary>Seqlock read. Returns false if no consistent copy was obtained within maxRetries or magic is missing.</summary>
        public bool TryRead(out SharedSnapshot? snapshot, int maxRetries = 1000)
        {
            snapshot = null;
            var buf = new byte[TotalSize];
            for (int attempt = 0; attempt < maxRetries; attempt++)
            {
                uint s1 = Volatile.Read(ref *Seq);
                if ((s1 & 1) != 0) { Thread.SpinWait(20); continue; }
                Thread.MemoryBarrier();
                fixed (byte* dst = buf) Buffer.MemoryCopy(_p, dst, TotalSize, TotalSize);
                Thread.MemoryBarrier();
                uint s2 = Volatile.Read(ref *Seq);
                if (s1 != s2) continue;
                snapshot = Parse(buf, s1);
                return snapshot != null;
            }
            return false;
        }

        public static SharedSnapshot? Parse(byte[] b, uint seq)
        {
            fixed (byte* p = b)
            {
                if (*(uint*)p != Magic) return null;
                int count = (int)Math.Min(*(uint*)(p + 12), (uint)Capacity);
                var own = new OwnshipFrame(*(double*)(p + 40), *(double*)(p + 48), *(double*)(p + 56), *(double*)(p + 64), *(double*)(p + 72),
                    (int)*(uint*)(p + 28), *(float*)(p + 80), *(float*)(p + 84), *(float*)(p + 88), *(float*)(p + 92));
                var list = new List<SharedAircraft>(count);
                for (int i = 0; i < count; i++)
                {
                    byte* r = p + HeaderSize + i * RecordSize;
                    list.Add(new SharedAircraft(
                        ReadAscii(r, 8), ReadAscii(r + 8, 8), *(double*)(r + 16), *(double*)(r + 24), *(float*)(r + 32), *(float*)(r + 36),
                        *(float*)(r + 40), *(float*)(r + 44), *(float*)(r + 48), *(float*)(r + 52), *(int*)(r + 56), *(uint*)(r + 60)));
                }
                return new SharedSnapshot(seq, *(uint*)(p + 96), (int)*(uint*)(p + 24), *(double*)(p + 32), own, list);
            }
        }

        private static string ReadAscii(byte* s, int len)
        {
            int n = 0;
            while (n < len && s[n] != 0) n++;
            return Encoding.ASCII.GetString(s, n);
        }

        public uint CurrentSequence => Volatile.Read(ref *Seq);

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
