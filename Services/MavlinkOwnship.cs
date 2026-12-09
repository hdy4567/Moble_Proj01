using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Moble_Proj01.Services
{
    /// <summary>Latest own-aircraft state decoded from ArduPilot SITL MAVLink.</summary>
    public sealed record OwnshipState(
        double Lat, double Lng, double AltMslM, double RelAltM,
        double HeadingDeg, double GroundSpeedMps, double ClimbMps,
        double RollDeg, double PitchDeg, double YawDeg,
        double? BaroTempC, double? PressureHpa,
        double? BatteryV, int? BatteryRemainingPct, double? BatteryCurrentA,
        uint CustomMode, bool Armed,
        DateTime PositionUtc);

    /// <summary>
    /// Minimal MAVLink v1/v2 decoder (no generated library): only the messages the app needs.
    /// CRC = X.25 (CRC-16/MCRF4XX) over header (without STX) + payload + CRC_EXTRA.
    /// MAVLink 2 truncates trailing zero bytes of the payload; they are zero-padded back here.
    /// </summary>
    public static class MavlinkCodec
    {
        public const byte StxV1 = 0xFE;
        public const byte StxV2 = 0xFD;

        public const uint MsgHeartbeat = 0;
        public const uint MsgSysStatus = 1;
        public const uint MsgScaledPressure = 29;
        public const uint MsgAttitude = 30;
        public const uint MsgGlobalPositionInt = 33;
        public const uint MsgRequestDataStream = 66;
        public const uint MsgBatteryStatus = 147;
        // uplink (app -> autopilot) and its feedback
        public const uint MsgSetMode = 11;
        public const uint MsgCommandLong = 76;
        public const uint MsgCommandAck = 77;
        public const uint MsgSetPositionTargetGlobalInt = 86;
        public const uint MsgStatusText = 253;

        // GCS identity used for everything the app sends (same as pymavlink / Mission Planner defaults)
        public const byte GcsSysId = 255;
        public const byte GcsCompId = 190;

        // (crc_extra, full payload length of the base message, without MAVLink 2 extensions)
        private static readonly Dictionary<uint, (byte Extra, int Len)> Known = new()
        {
            [MsgHeartbeat] = (50, 9),
            [MsgSysStatus] = (124, 31),
            [MsgSetMode] = (89, 6),
            [MsgScaledPressure] = (115, 14),
            [MsgAttitude] = (39, 28),
            [MsgGlobalPositionInt] = (104, 28),
            [MsgRequestDataStream] = (148, 6),
            [MsgCommandLong] = (152, 33),
            [MsgCommandAck] = (143, 10),
            [MsgSetPositionTargetGlobalInt] = (5, 53),
            [MsgBatteryStatus] = (154, 36),
            [MsgStatusText] = (83, 54),
        };

        public static bool TryGetInfo(uint msgId, out byte crcExtra, out int len)
        {
            if (Known.TryGetValue(msgId, out var v)) { crcExtra = v.Extra; len = v.Len; return true; }
            crcExtra = 0; len = 0; return false;
        }

        public static ushort CrcAccumulate(byte b, ushort crc)
        {
            byte tmp = (byte)(b ^ (byte)(crc & 0xFF));
            tmp ^= (byte)(tmp << 4);
            return (ushort)((crc >> 8) ^ (tmp << 8) ^ (tmp << 3) ^ (tmp >> 4));
        }

        public static ushort Crc(ReadOnlySpan<byte> data, byte extra)
        {
            ushort crc = 0xFFFF;
            foreach (byte b in data) crc = CrcAccumulate(b, crc);
            return CrcAccumulate(extra, crc);
        }

        public readonly record struct Frame(uint MsgId, byte SysId, byte CompId, byte[] Payload);

        /// <summary>Parse all valid frames of known message ids in a datagram. Unknown ids / bad CRC are skipped.</summary>
        public static List<Frame> ParseDatagram(ReadOnlySpan<byte> d)
        {
            var frames = new List<Frame>();
            int i = 0;
            while (i < d.Length)
            {
                byte stx = d[i];
                if (stx == StxV1 && i + 8 <= d.Length)
                {
                    int len = d[i + 1];
                    int total = 6 + len + 2;
                    if (i + total > d.Length) { i++; continue; } // not a whole frame: resync
                    uint id = d[i + 5];
                    if (TryGetInfo(id, out byte extra, out int full))
                    {
                        ushort crc = Crc(d.Slice(i + 1, 5 + len), extra);
                        ushort got = (ushort)(d[i + 6 + len] | (d[i + 7 + len] << 8));
                        if (crc == got)
                        {
                            var payload = new byte[Math.Max(full, len)];
                            d.Slice(i + 6, len).CopyTo(payload);
                            frames.Add(new Frame(id, d[i + 3], d[i + 4], payload));
                            i += total;
                            continue;
                        }
                    }
                    else { i += total; continue; }
                    i++;
                }
                else if (stx == StxV2 && i + 12 <= d.Length)
                {
                    int len = d[i + 1];
                    byte incompat = d[i + 2];
                    int total = 10 + len + 2 + ((incompat & 0x01) != 0 ? 13 : 0);
                    if (i + total > d.Length) { i++; continue; } // not a whole frame: resync
                    uint id = (uint)(d[i + 7] | (d[i + 8] << 8) | (d[i + 9] << 16));
                    if (TryGetInfo(id, out byte extra, out int full))
                    {
                        ushort crc = Crc(d.Slice(i + 1, 9 + len), extra);
                        ushort got = (ushort)(d[i + 10 + len] | (d[i + 11 + len] << 8));
                        if (crc == got)
                        {
                            var payload = new byte[Math.Max(full, len)];
                            d.Slice(i + 10, len).CopyTo(payload);
                            frames.Add(new Frame(id, d[i + 5], d[i + 6], payload));
                            i += total;
                            continue;
                        }
                    }
                    else { i += total; continue; }
                    i++;
                }
                else i++;
            }
            return frames;
        }

        /// <summary>Encode a MAVLink v1 frame (used for REQUEST_DATA_STREAM and by unit tests).</summary>
        public static byte[] EncodeV1(uint msgId, byte seq, byte sysId, byte compId, ReadOnlySpan<byte> payload)
        {
            if (!TryGetInfo(msgId, out byte extra, out _)) throw new ArgumentException("unknown msg id");
            var f = new byte[6 + payload.Length + 2];
            f[0] = StxV1; f[1] = (byte)payload.Length; f[2] = seq; f[3] = sysId; f[4] = compId; f[5] = (byte)msgId;
            payload.CopyTo(f.AsSpan(6));
            ushort crc = Crc(f.AsSpan(1, 5 + payload.Length), extra);
            f[^2] = (byte)(crc & 0xFF); f[^1] = (byte)(crc >> 8);
            return f;
        }

        /// <summary>Encode a MAVLink v2 frame with trailing-zero truncation (tests use this to mimic ArduPilot).</summary>
        public static byte[] EncodeV2(uint msgId, byte seq, byte sysId, byte compId, ReadOnlySpan<byte> payload)
        {
            if (!TryGetInfo(msgId, out byte extra, out _)) throw new ArgumentException("unknown msg id");
            int len = payload.Length;
            while (len > 1 && payload[len - 1] == 0) len--;
            var f = new byte[10 + len + 2];
            f[0] = StxV2; f[1] = (byte)len; f[2] = 0; f[3] = 0; f[4] = seq; f[5] = sysId; f[6] = compId;
            f[7] = (byte)(msgId & 0xFF); f[8] = (byte)((msgId >> 8) & 0xFF); f[9] = (byte)((msgId >> 16) & 0xFF);
            payload.Slice(0, len).CopyTo(f.AsSpan(10));
            ushort crc = Crc(f.AsSpan(1, 9 + len), extra);
            f[^2] = (byte)(crc & 0xFF); f[^1] = (byte)(crc >> 8);
            return f;
        }

        public static byte[] RequestDataStream(byte targetSys, byte targetComp, byte streamId, ushort rateHz, bool start)
        {
            var p = new byte[6];
            BitConverter.TryWriteBytes(p.AsSpan(0), rateHz);
            p[2] = targetSys; p[3] = targetComp; p[4] = streamId; p[5] = (byte)(start ? 1 : 0);
            return EncodeV1(MsgRequestDataStream, 0, GcsSysId, GcsCompId, p);
        }

        // ---------------- uplink encoders (MAVLink 1 frames, GCS 255/190) ----------------

        /// <summary>HEARTBEAT of a ground station (type GCS, autopilot INVALID), sent at 1 Hz while linked.</summary>
        public static byte[] GcsHeartbeat(byte seq)
        {
            var p = new byte[9];
            p[4] = 6;  // MAV_TYPE_GCS
            p[5] = 8;  // MAV_AUTOPILOT_INVALID
            p[8] = 3;  // mavlink_version
            return EncodeV1(MsgHeartbeat, seq, GcsSysId, GcsCompId, p);
        }

        /// <summary>SET_MODE with base_mode = MAV_MODE_FLAG_CUSTOM_MODE_ENABLED and an ArduCopter custom mode.</summary>
        public static byte[] SetMode(byte seq, byte targetSys, uint customMode)
        {
            var p = new byte[6];
            BitConverter.TryWriteBytes(p.AsSpan(0), customMode);
            p[4] = targetSys;
            p[5] = 1;
            return EncodeV1(MsgSetMode, seq, GcsSysId, GcsCompId, p);
        }

        public static byte[] CommandLong(byte seq, byte targetSys, byte targetComp, ushort command,
            float p1 = 0, float p2 = 0, float p3 = 0, float p4 = 0, float p5 = 0, float p6 = 0, float p7 = 0)
        {
            var p = new byte[33];
            var s = p.AsSpan();
            BitConverter.TryWriteBytes(s.Slice(0), p1); BitConverter.TryWriteBytes(s.Slice(4), p2);
            BitConverter.TryWriteBytes(s.Slice(8), p3); BitConverter.TryWriteBytes(s.Slice(12), p4);
            BitConverter.TryWriteBytes(s.Slice(16), p5); BitConverter.TryWriteBytes(s.Slice(20), p6);
            BitConverter.TryWriteBytes(s.Slice(24), p7);
            BitConverter.TryWriteBytes(s.Slice(28), command);
            p[30] = targetSys; p[31] = targetComp; p[32] = 0; // confirmation
            return EncodeV1(MsgCommandLong, seq, GcsSysId, GcsCompId, p);
        }

        /// <summary>type_mask: use lat/lon/alt only (ignore velocity, acceleration, yaw, yaw rate).</summary>
        public const ushort MaskPositionOnly = 0x0FF8;
        /// <summary>type_mask: use vx/vy/vz and yaw (ignore position, acceleration, yaw rate).</summary>
        public const ushort MaskVelocityYaw = 0x09C7;
        public const byte FrameGlobalRelativeAltInt = 6;

        /// <summary>SET_POSITION_TARGET_GLOBAL_INT in MAV_FRAME_GLOBAL_RELATIVE_ALT_INT (GUIDED mode target).</summary>
        public static byte[] PositionTargetGlobal(byte seq, byte targetSys, byte targetComp, ushort typeMask,
            int latE7, int lonE7, float altRelM, float vn = 0, float ve = 0, float vd = 0, float yawRad = 0)
        {
            var p = new byte[53];
            var s = p.AsSpan();
            BitConverter.TryWriteBytes(s.Slice(4), latE7);
            BitConverter.TryWriteBytes(s.Slice(8), lonE7);
            BitConverter.TryWriteBytes(s.Slice(12), altRelM);
            BitConverter.TryWriteBytes(s.Slice(16), vn);
            BitConverter.TryWriteBytes(s.Slice(20), ve);
            BitConverter.TryWriteBytes(s.Slice(24), vd);
            BitConverter.TryWriteBytes(s.Slice(40), yawRad);
            BitConverter.TryWriteBytes(s.Slice(48), typeMask);
            p[50] = targetSys; p[51] = targetComp; p[52] = FrameGlobalRelativeAltInt;
            return EncodeV1(MsgSetPositionTargetGlobalInt, seq, GcsSysId, GcsCompId, p);
        }
    }

    /// <summary>ArduCopter custom modes and MAV_CMD ids used by the app.</summary>
    public static class CopterMode
    {
        public const uint Stabilize = 0, Guided = 4, Loiter = 5, Rtl = 6, Land = 9;

        public static string Name(uint mode) => mode switch
        {
            Stabilize => "STABILIZE", 2 => "ALT_HOLD", 3 => "AUTO", Guided => "GUIDED", Loiter => "LOITER",
            Rtl => "RTL", Land => "LAND", 16 => "POSHOLD", 17 => "BRAKE", _ => $"MODE{mode}",
        };

        public const ushort CmdNavTakeoff = 22;
        public const ushort CmdArmDisarm = 400;

        public static string ResultName(byte r) => r switch
        {
            0 => "ACCEPTED", 1 => "TEMPORARILY_REJECTED", 2 => "DENIED", 3 => "UNSUPPORTED", 4 => "FAILED",
            5 => "IN_PROGRESS", 6 => "CANCELLED", _ => $"RESULT{r}",
        };
    }

    /// <summary>
    /// Listens for ArduPilot SITL MAVLink on UDP (default 127.0.0.1:14550; set MOBLE_MAVLINK_BIND=0.0.0.0 for WSL2,
    /// whose traffic arrives from the WSL virtual adapter) and keeps the latest own-aircraft state.
    /// On the first HEARTBEAT it asks the autopilot for all streams at 10 Hz (REQUEST_DATA_STREAM) because a raw
    /// SITL serial port only sends HEARTBEAT until a GCS requests data.
    /// </summary>
    public sealed class MavlinkOwnshipReceiver : IDisposable
    {
        private readonly IPEndPoint _bind;
        private UdpClient? _udp;
        private CancellationTokenSource? _cts;
        private readonly object _lock = new();

        // mutable accumulators (guarded by _lock)
        private double _lat, _lng, _alt, _relAlt, _hdg, _gs, _climb, _roll, _pitch, _yaw;
        private double? _tempC, _pressHpa, _battV, _battA;
        private int? _battPct;
        private uint _customMode;
        private bool _armed;
        private DateTime _posUtc = DateTime.MinValue;
        private DateTime _lastStreamRequest = DateTime.MinValue;
        private long _framesDecoded;

        // uplink: where the autopilot talks from (we answer to the same endpoint) and its system id
        private IPEndPoint? _apRemote;
        private byte _apSysId;
        private DateTime _apHeartbeatUtc = DateTime.MinValue;
        private int _txSeq;
        private long _framesSent;

        /// <summary>COMMAND_ACK from the autopilot: (command id, MAV_RESULT). Raised on the receive thread.</summary>
        public event Action<ushort, byte>? CommandAcked;
        /// <summary>STATUSTEXT from the autopilot: (severity, text). Raised on the receive thread.</summary>
        public event Action<byte, string>? StatusText;

        public MavlinkOwnshipReceiver(string? bindAddress = null, int port = 14550)
        {
            string addr = bindAddress ?? Environment.GetEnvironmentVariable("MOBLE_MAVLINK_BIND") ?? "127.0.0.1";
            string? envPort = Environment.GetEnvironmentVariable("MOBLE_MAVLINK_PORT");
            if (int.TryParse(envPort, out int p)) port = p;
            _bind = new IPEndPoint(IPAddress.Parse(addr), port);
        }

        public double ConnectedTimeoutSec { get; set; } = 3.0;
        public long FramesDecoded => Interlocked.Read(ref _framesDecoded);
        public IPEndPoint BindEndPoint => _bind;

        public bool IsConnected
        {
            get { lock (_lock) return (DateTime.UtcNow - _posUtc).TotalSeconds < ConnectedTimeoutSec; }
        }

        public OwnshipState? Latest
        {
            get
            {
                lock (_lock)
                {
                    if (_posUtc == DateTime.MinValue) return null;
                    return new OwnshipState(_lat, _lng, _alt, _relAlt, _hdg, _gs, _climb, _roll, _pitch, _yaw,
                        _tempC, _pressHpa, _battV, _battPct, _battA, _customMode, _armed, _posUtc);
                }
            }
        }

        public void Start()
        {
            if (_udp != null) return;
            try
            {
                _udp = new UdpClient(_bind);
                _cts = new CancellationTokenSource();
                _ = Task.Run(() => LoopAsync(_cts.Token));
                _ = Task.Run(() => HeartbeatLoopAsync(_cts.Token));
            }
            catch
            {
                _udp = null; // port busy: keep running in keyboard mode
            }
        }

        public bool IsListening => _udp != null;
        public long FramesSent => Interlocked.Read(ref _framesSent);

        /// <summary>The autopilot's heartbeat is recent and we know where to send: commands can go out.</summary>
        public bool CanCommand
        {
            get { lock (_lock) return _apRemote != null && (DateTime.UtcNow - _apHeartbeatUtc).TotalSeconds < ConnectedTimeoutSec; }
        }

        public byte AutopilotSysId { get { lock (_lock) return _apSysId; } }

        /// <summary>Next MAVLink sequence number for frames we send.</summary>
        public byte NextSeq() => (byte)(Interlocked.Increment(ref _txSeq) & 0xFF);

        /// <summary>Send one encoded frame to the autopilot. False when the link is down (nothing is sent).</summary>
        public bool Send(byte[] frame)
        {
            IPEndPoint? remote;
            lock (_lock) remote = CanCommandUnlocked() ? _apRemote : null;
            if (remote == null || _udp == null) return false;
            try
            {
                _udp.Send(frame, frame.Length, remote);
                Interlocked.Increment(ref _framesSent);
                return true;
            }
            catch { return false; }
        }

        private bool CanCommandUnlocked() =>
            _apRemote != null && (DateTime.UtcNow - _apHeartbeatUtc).TotalSeconds < ConnectedTimeoutSec;

        /// <summary>GCS heartbeat at 1 Hz while the autopilot is heard (lets ArduPilot see a live ground station).</summary>
        private async Task HeartbeatLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try { await Task.Delay(1000, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                if (CanCommand) Send(MavlinkCodec.GcsHeartbeat(NextSeq()));
            }
        }

        private async Task LoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested && _udp != null)
            {
                UdpReceiveResult res;
                try { res = await _udp.ReceiveAsync(token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (SocketException) { continue; } // ICMP port unreachable etc.

                foreach (var fr in MavlinkCodec.ParseDatagram(res.Buffer))
                {
                    Interlocked.Increment(ref _framesDecoded);
                    if (fr.MsgId == MavlinkCodec.MsgHeartbeat && fr.CompId == 1)
                    {
                        lock (_lock)
                        {
                            _apRemote = res.RemoteEndPoint;
                            _apSysId = fr.SysId;
                            _apHeartbeatUtc = DateTime.UtcNow;
                        }
                        MaybeRequestStreams(res.RemoteEndPoint, fr.SysId);
                    }
                    Apply(fr);
                }
            }
        }

        private void MaybeRequestStreams(IPEndPoint remote, byte sysId)
        {
            bool needData;
            lock (_lock) needData = (DateTime.UtcNow - _posUtc).TotalSeconds > 2.0;
            if (!needData || (DateTime.UtcNow - _lastStreamRequest).TotalSeconds < 2.0) return;
            _lastStreamRequest = DateTime.UtcNow;
            try
            {
                byte[] req = MavlinkCodec.RequestDataStream(sysId, 1, 0 /*MAV_DATA_STREAM_ALL*/, 10, true);
                _udp?.Send(req, req.Length, remote);
            }
            catch { }
        }

        /// <summary>Decode one frame into the state. Public for unit tests.</summary>
        public void Apply(MavlinkCodec.Frame fr)
        {
            var p = fr.Payload;
            // feedback messages: raised outside the state lock
            if (fr.MsgId == MavlinkCodec.MsgCommandAck)
            {
                CommandAcked?.Invoke(BitConverter.ToUInt16(p, 0), p[2]);
                return;
            }
            if (fr.MsgId == MavlinkCodec.MsgStatusText)
            {
                int n = 0;
                while (n < 50 && p[1 + n] != 0) n++;
                StatusText?.Invoke(p[0], System.Text.Encoding.ASCII.GetString(p, 1, n));
                return;
            }
            lock (_lock)
            {
                switch (fr.MsgId)
                {
                    case MavlinkCodec.MsgHeartbeat:
                        if (fr.CompId != 1) break; // ignore GCS heartbeats
                        _customMode = BitConverter.ToUInt32(p, 0);
                        _armed = (p[6] & 0x80) != 0; // MAV_MODE_FLAG_SAFETY_ARMED
                        break;
                    case MavlinkCodec.MsgGlobalPositionInt:
                        _lat = BitConverter.ToInt32(p, 4) / 1e7;
                        _lng = BitConverter.ToInt32(p, 8) / 1e7;
                        _alt = BitConverter.ToInt32(p, 12) / 1000.0;
                        _relAlt = BitConverter.ToInt32(p, 16) / 1000.0;
                        double vx = BitConverter.ToInt16(p, 20) / 100.0, vy = BitConverter.ToInt16(p, 22) / 100.0;
                        _climb = -BitConverter.ToInt16(p, 24) / 100.0;
                        _gs = Math.Sqrt(vx * vx + vy * vy);
                        ushort hdg = BitConverter.ToUInt16(p, 26);
                        _hdg = hdg == ushort.MaxValue ? (Math.Atan2(vy, vx) * 180 / Math.PI + 360) % 360 : hdg / 100.0;
                        _posUtc = DateTime.UtcNow;
                        break;
                    case MavlinkCodec.MsgAttitude:
                        _roll = BitConverter.ToSingle(p, 4) * 180 / Math.PI;
                        _pitch = BitConverter.ToSingle(p, 8) * 180 / Math.PI;
                        _yaw = BitConverter.ToSingle(p, 12) * 180 / Math.PI;
                        break;
                    case MavlinkCodec.MsgScaledPressure:
                        _pressHpa = BitConverter.ToSingle(p, 4);
                        _tempC = BitConverter.ToInt16(p, 12) / 100.0;
                        break;
                    case MavlinkCodec.MsgSysStatus:
                        ushort mv = BitConverter.ToUInt16(p, 14);
                        if (mv != ushort.MaxValue && mv != 0) _battV = mv / 1000.0;
                        short ca = BitConverter.ToInt16(p, 16);
                        if (ca != -1) _battA = ca / 100.0;
                        sbyte rem = unchecked((sbyte)p[30]);
                        if (rem >= 0) _battPct = rem;
                        break;
                    case MavlinkCodec.MsgBatteryStatus:
                        ushort cell0 = BitConverter.ToUInt16(p, 10);
                        if (cell0 != ushort.MaxValue && cell0 != 0) _battV = cell0 / 1000.0; // ArduPilot puts total voltage in cell 0 when cells unknown
                        short cb = BitConverter.ToInt16(p, 30);
                        if (cb != -1) _battA = cb / 100.0;
                        sbyte r2 = unchecked((sbyte)p[35]);
                        if (r2 >= 0) _battPct = r2;
                        break;
                }
            }
        }

        public void Dispose()
        {
            _cts?.Cancel();
            try { _udp?.Dispose(); } catch { }
            _udp = null;
            _cts?.Dispose();
        }
    }
}
