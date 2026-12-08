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

        // (crc_extra, minimum full payload length of the base message)
        private static readonly Dictionary<uint, (byte Extra, int Len)> Known = new()
        {
            [MsgHeartbeat] = (50, 9),
            [MsgSysStatus] = (124, 31),
            [MsgScaledPressure] = (115, 14),
            [MsgAttitude] = (39, 28),
            [MsgGlobalPositionInt] = (104, 28),
            [MsgRequestDataStream] = (148, 6),
            [MsgBatteryStatus] = (154, 36),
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
            return EncodeV1(MsgRequestDataStream, 0, 255, 190, p);
        }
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
            }
            catch
            {
                _udp = null; // port busy: keep running in keyboard mode
            }
        }

        public bool IsListening => _udp != null;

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
                        MaybeRequestStreams(res.RemoteEndPoint, fr.SysId);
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
