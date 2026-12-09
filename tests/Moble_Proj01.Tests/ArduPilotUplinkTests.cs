using System.Net;
using System.Net.Sockets;
using Moble_Proj01.Services;
using Xunit;

namespace Moble_Proj01.Tests;

/// <summary>App -> ArduPilot uplink: encoders vs pymavlink, feedback parsing, chat parser, RL mapping, UDP loopback.</summary>
public class ArduPilotUplinkTests
{
    private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();
    private static byte[] Bytes(string hex) => Convert.FromHexString(hex);

    // Reference frames produced by pymavlink 2.x (ardupilotmega dialect, srcSystem 255 / srcComponent 190, MAVLink 1)
    [Fact]
    public void Encoders_MatchPymavlinkBytes()
    {
        Assert.Equal("fe0600ffbe0b040000000101afeb", Hex(MavlinkCodec.SetMode(0, 1, CopterMode.Guided)));
        Assert.Equal("fe2101ffbe4c0000803f0000000000000000000000000000000000000000000000009001010100f1a0",
            Hex(MavlinkCodec.CommandLong(1, 1, 1, CopterMode.CmdArmDisarm, p1: 1)));
        Assert.Equal("fe2102ffbe4c0000000000000000000000000000000000000000000000000000f04116000101008a3e",
            Hex(MavlinkCodec.CommandLong(2, 1, 1, CopterMode.CmdNavTakeoff, p7: 30)));
        Assert.Equal("fe3503ffbe560000000068316416204eaf4b0000f0410000000000000000000000000000000000000000000000000000000000000000f80f0101061842",
            Hex(MavlinkCodec.PositionTargetGlobal(3, 1, 1, MavlinkCodec.MaskPositionOnly, 375665000, 1269780000, 30f)));
        Assert.Equal("fe3504ffbe560000000000000000000000000000000000006040000000c0000000000000000000000000000000000000a03f00000000c709010106f44d",
            Hex(MavlinkCodec.PositionTargetGlobal(4, 1, 1, MavlinkCodec.MaskVelocityYaw, 0, 0, 0f, vn: 3.5f, ve: -2.0f, vd: 0f, yawRad: 1.25f)));
        Assert.Equal("fe0905ffbe000000000006080000037bcf", Hex(MavlinkCodec.GcsHeartbeat(5)));
    }

    [Fact]
    public void CommandAckAndStatusText_FromArduPilotV2_RaiseEvents()
    {
        using var rx = new MavlinkOwnshipReceiver("127.0.0.1", 0);
        (ushort cmd, byte res)? ack = null;
        string? text = null;
        rx.CommandAcked += (c, r) => ack = (c, r);
        rx.StatusText += (_, t) => text = t;

        // pymavlink, srcSystem 1 / srcComponent 1, MAVLink 2 with trailing-zero truncation
        foreach (var fr in MavlinkCodec.ParseDatagram(Bytes("fd0100000701014d000016a2a2"))) rx.Apply(fr);
        foreach (var fr in MavlinkCodec.ParseDatagram(Bytes("fd0e0000080101fd00000641726d696e67206d6f746f72738eba"))) rx.Apply(fr);

        Assert.Equal(((ushort)22, (byte)0), ack);
        Assert.Equal("Arming motors", text);
    }

    [Theory]
    [InlineData("이륙", FlightCommandKind.Takeoff, null)]
    [InlineData("이륙 40m", FlightCommandKind.Takeoff, 40.0)]
    [InlineData("takeoff 25", FlightCommandKind.Takeoff, 25.0)]
    [InlineData("착륙해", FlightCommandKind.Land, null)]
    [InlineData("land now", FlightCommandKind.Land, null)]
    [InlineData("기지로 복귀", FlightCommandKind.Rtl, null)]
    [InlineData("RTL", FlightCommandKind.Rtl, null)]
    [InlineData("정지", FlightCommandKind.Hold, null)]
    [InlineData("hover", FlightCommandKind.Hold, null)]
    [InlineData("주변 상황 알려줘", FlightCommandKind.None, null)]
    [InlineData("island traffic", FlightCommandKind.None, null)] // "land" only as a word
    [InlineData("자동 모드", FlightCommandKind.None, null)]     // mode switch stays with the existing handler
    public void Parser_RecognisesFlightCommands(string q, FlightCommandKind kind, double? number)
    {
        Assert.Equal(kind, FlightCommandParser.Parse(q, out double? n, out _));
        Assert.Equal(number, n);
    }

    [Fact]
    public void Parser_GotoTargets()
    {
        Assert.Equal(FlightCommandKind.Goto, FlightCommandParser.Parse("이동 37.5670 126.9790 50", out var alt, out var t));
        Assert.Equal((37.5670, 126.9790), t);
        Assert.Equal(50.0, alt);

        Assert.Equal(FlightCommandKind.Goto, FlightCommandParser.Parse("서울로 이동", out _, out var t2));
        Assert.Equal((37.5665, 126.9780), t2);

        Assert.Equal(FlightCommandKind.Goto, FlightCommandParser.Parse("이동", out _, out var t3));
        Assert.Null(t3); // caller explains the format
    }

    [Theory]
    [InlineData(350, 15, 0, 5, 8)]      // heading wraps, cruise speed unchanged
    [InlineData(90, -15, -10, 75, 4)]   // full slow-down -> x0.5
    [InlineData(10, 0, 10, 10, 12)]     // full speed-up -> x1.5 = 12 (also the cap)
    [InlineData(10, 0, 50, 10, 12)]     // delta beyond range is clamped
    public void AvoidanceToVelocity(double hdg, double dh, double ds, double wantHdg, double wantSpd)
    {
        var (h, s) = ArduPilotCommander.VelocityFromAvoidance(hdg, dh, ds, 8.0, 12.0);
        Assert.Equal(wantHdg, h, 6);
        Assert.Equal(wantSpd, s, 6);
    }

    // ---------------------------------------------------------------- 18080 POST /command

    private static int FreeTcpPort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    [Fact]
    public async Task Bridge_CommandRoute_KoreanBody_MethodAndValidation()
    {
        int port = FreeTcpPort();
        string? got = null;
        using var engine = new AvoidanceEngine("no-model.onnx");
        using var bridge = new TelemetryBridgeServer(engine, $"http://127.0.0.1:{port}/",
            commandHandler: t => { got = t; return Task.FromResult("ok:" + t); });
        bridge.Start();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        string url = $"http://127.0.0.1:{port}/command";

        // UTF-8 Korean: Content-Length (bytes) > chars; this used to hang the bridge
        var resp = await http.PostAsync(url, new StringContent("{\"text\":\"이륙 40m\"}", System.Text.Encoding.UTF8, "application/json"));
        string body = await resp.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("이륙 40m", got);
        Assert.Contains("ok:이륙 40m", System.Text.Json.JsonDocument.Parse(body).RootElement.GetProperty("reply").GetString());

        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await http.GetAsync(url)).StatusCode);
        var bad = await http.PostAsync(url, new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    // ---------------------------------------------------------------- UDP loopback with a fake autopilot

    private sealed class FakeAutopilot : IDisposable
    {
        public readonly UdpClient Udp = new(new IPEndPoint(IPAddress.Loopback, 0));
        private readonly IPEndPoint _app;
        public uint Mode;
        public bool Armed;
        public int RelAltMm;
        private byte _seq;

        public FakeAutopilot(int appPort) { _app = new IPEndPoint(IPAddress.Loopback, appPort); }

        public void Heartbeat()
        {
            var p = new byte[9];
            BitConverter.TryWriteBytes(p.AsSpan(0), Mode);
            p[4] = 2; p[5] = 3; p[6] = (byte)(1 | (Armed ? 0x80 : 0)); p[7] = 4; p[8] = 3;
            Send(MavlinkCodec.EncodeV1(MavlinkCodec.MsgHeartbeat, _seq++, 1, 1, p));
        }

        public void Position()
        {
            var p = new byte[28];
            BitConverter.TryWriteBytes(p.AsSpan(4), 375665000);
            BitConverter.TryWriteBytes(p.AsSpan(8), 1269780000);
            BitConverter.TryWriteBytes(p.AsSpan(12), 30000 + RelAltMm);
            BitConverter.TryWriteBytes(p.AsSpan(16), RelAltMm);
            BitConverter.TryWriteBytes(p.AsSpan(26), (ushort)9000);
            Send(MavlinkCodec.EncodeV1(MavlinkCodec.MsgGlobalPositionInt, _seq++, 1, 1, p));
        }

        public void Ack(ushort cmd, byte result)
        {
            var p = new byte[10];
            BitConverter.TryWriteBytes(p.AsSpan(0), cmd);
            p[2] = result;
            Send(MavlinkCodec.EncodeV1(MavlinkCodec.MsgCommandAck, _seq++, 1, 1, p));
        }

        private void Send(byte[] f) => Udp.Send(f, f.Length, _app);

        /// <summary>Next frame from the app with the given id (skips GCS heartbeats / stream requests).</summary>
        public async Task<MavlinkCodec.Frame?> Expect(uint msgId, int timeoutMs = 3000)
        {
            var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < until)
            {
                var recv = Udp.ReceiveAsync();
                var done = await Task.WhenAny(recv, Task.Delay(until - DateTime.UtcNow));
                if (done != recv) break;
                foreach (var fr in MavlinkCodec.ParseDatagram(recv.Result.Buffer))
                    if (fr.MsgId == msgId) return fr;
            }
            return null;
        }

        public void Dispose() => Udp.Dispose();
    }

    private static int FreePort()
    {
        using var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)u.Client.LocalEndPoint!).Port;
    }

    private static async Task WaitUntil(Func<bool> cond, int ms = 3000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        while (!cond() && DateTime.UtcNow < until) await Task.Delay(20);
        Assert.True(cond());
    }

    [Fact]
    public async Task Loopback_NoLink_NothingSent()
    {
        using var rx = new MavlinkOwnshipReceiver("127.0.0.1", FreePort());
        rx.Start();
        var cmd = new ArduPilotCommander(rx);
        Assert.False(cmd.CanCommand);
        Assert.Contains("미연결", await cmd.TakeoffAsync(30));
        Assert.Equal("link", cmd.TrySendAvoidance(new AvoidanceCommand(5, 0, false, false, 1, "RL"), DateTime.UtcNow));
        Assert.Equal(0, rx.FramesSent);
    }

    [Fact]
    public async Task Loopback_SetModeAndArmAck()
    {
        int port = FreePort();
        using var rx = new MavlinkOwnshipReceiver("127.0.0.1", port);
        rx.Start();
        using var ap = new FakeAutopilot(port);
        var cmd = new ArduPilotCommander(rx) { ModeTimeout = TimeSpan.FromSeconds(3) };

        ap.Heartbeat();
        ap.Position();
        await WaitUntil(() => cmd.CanCommand && rx.Latest != null);

        // SET_MODE GUIDED: the fake applies it and reports it in its next heartbeat
        var modeTask = cmd.SetModeAsync(CopterMode.Guided);
        var setMode = await ap.Expect(MavlinkCodec.MsgSetMode);
        Assert.NotNull(setMode);
        Assert.Equal(CopterMode.Guided, BitConverter.ToUInt32(setMode!.Value.Payload, 0));
        Assert.Equal(1, setMode.Value.Payload[4]); // target system
        ap.Mode = CopterMode.Guided;
        ap.Heartbeat();
        Assert.True(await modeTask);

        // ARM: COMMAND_LONG 400 answered with COMMAND_ACK ACCEPTED
        var armTask = cmd.CommandAsync(CopterMode.CmdArmDisarm, p1: 1);
        var arm = await ap.Expect(MavlinkCodec.MsgCommandLong);
        Assert.NotNull(arm);
        Assert.Equal(CopterMode.CmdArmDisarm, BitConverter.ToUInt16(arm!.Value.Payload, 28));
        Assert.Equal(1f, BitConverter.ToSingle(arm.Value.Payload, 0));
        ap.Ack(CopterMode.CmdArmDisarm, 0);
        Assert.Equal((byte?)0, await armTask);
    }

    [Fact]
    public async Task Loopback_AvoidanceOnlyWhenAirborneAndGuided()
    {
        int port = FreePort();
        using var rx = new MavlinkOwnshipReceiver("127.0.0.1", port);
        rx.Start();
        using var ap = new FakeAutopilot(port);
        var cmd = new ArduPilotCommander(rx);
        var rl = new AvoidanceCommand(15, 0, false, false, 1, "RL");

        ap.Mode = CopterMode.Guided; ap.Heartbeat(); ap.Position();
        await WaitUntil(() => cmd.CanCommand && rx.Latest != null);
        Assert.Equal("not airborne", cmd.TrySendAvoidance(rl, DateTime.UtcNow)); // on the ground, disarmed

        ap.Armed = true; ap.RelAltMm = 30000; ap.Mode = CopterMode.Loiter; ap.Heartbeat(); ap.Position();
        await WaitUntil(() => rx.Latest?.Armed == true && rx.Latest.RelAltM > 29);
        Assert.Equal("not GUIDED", cmd.TrySendAvoidance(rl, DateTime.UtcNow)); // never overrides another mode

        ap.Mode = CopterMode.Guided; ap.Heartbeat();
        await WaitUntil(() => rx.Latest?.CustomMode == CopterMode.Guided);

        // take-off guard: climbing to 50 m, now at 30 m (< 90 %) -> RL must not stop the climb
        cmd.BeginTakeoffGuard(50, DateTime.UtcNow);
        Assert.Equal("taking off", cmd.TrySendAvoidance(rl, DateTime.UtcNow));
        cmd.BeginTakeoffGuard(30, DateTime.UtcNow); // 30 m reached -> guard released
        // no goal and no threat: a drone hovers instead of cruising like an aircraft
        Assert.Equal("no goal", cmd.TrySendAvoidance(rl, DateTime.UtcNow, hasGoal: false));

        var now = DateTime.UtcNow;
        Assert.Null(cmd.TrySendAvoidance(rl, now));
        Assert.Equal("rate", cmd.TrySendAvoidance(rl, now.AddMilliseconds(100))); // 2 Hz limit

        var vel = await ap.Expect(MavlinkCodec.MsgSetPositionTargetGlobalInt);
        Assert.NotNull(vel);
        var p = vel!.Value.Payload;
        Assert.Equal(MavlinkCodec.MaskVelocityYaw, BitConverter.ToUInt16(p, 48));
        double vn = BitConverter.ToSingle(p, 16), ve = BitConverter.ToSingle(p, 20);
        // heading 90 (east) + 15 = 105 deg at cruise 8 m/s
        Assert.Equal(8.0, Math.Sqrt(vn * vn + ve * ve), 3);
        Assert.Equal(105.0, (Math.Atan2(ve, vn) * 180 / Math.PI + 360) % 360, 3);

        // hard interlock still acts without a goal (avoidance first)
        var threat = new AvoidanceCommand(-15, -5, true, false, 1, "HARD_INTERLOCK");
        Assert.Null(cmd.TrySendAvoidance(threat, now.AddSeconds(1), hasGoal: false));
    }

    [Fact]
    public async Task Loopback_GotoRefusesBeyondLimit()
    {
        int port = FreePort();
        using var rx = new MavlinkOwnshipReceiver("127.0.0.1", port);
        rx.Start();
        using var ap = new FakeAutopilot(port);
        var cmd = new ArduPilotCommander(rx) { MaxGotoKm = 50 };
        ap.Mode = CopterMode.Guided; ap.Armed = true; ap.RelAltMm = 30000; ap.Heartbeat(); ap.Position();
        await WaitUntil(() => rx.Latest?.Armed == true);

        string busan = await cmd.GotoAsync(35.1796, 129.0756); // ~325 km from Seoul
        Assert.Contains("이동 거부", busan);

        string near = await cmd.GotoAsync(37.5700, 126.9800, 40);
        Assert.StartsWith("이동:", near);
        var pos = await ap.Expect(MavlinkCodec.MsgSetPositionTargetGlobalInt);
        Assert.NotNull(pos);
        Assert.Equal(375700000, BitConverter.ToInt32(pos!.Value.Payload, 4));
        Assert.Equal(40f, BitConverter.ToSingle(pos.Value.Payload, 12));
    }
    // ------------------------------------------------------------------ Space bar / hotkeys

    private static OwnshipState State(bool armed, double relAlt, uint mode) =>
        new(37.5, 127.0, 50 + relAlt, relAlt, 0, 0, 0, 0, 0, 0, null, null, null, null, null, mode, armed, DateTime.UtcNow);

    [Fact]
    public void SpaceAction_TogglesTakeoffAndLand()
    {
        Assert.Equal(FlightCommandKind.Takeoff, ArduPilotCommander.SpaceAction(null));                        // no SITL state yet
        Assert.Equal(FlightCommandKind.Takeoff, ArduPilotCommander.SpaceAction(State(false, 0, CopterMode.Stabilize)));
        Assert.Equal(FlightCommandKind.Takeoff, ArduPilotCommander.SpaceAction(State(true, 0.3, CopterMode.Guided))); // armed on the pad
        Assert.Equal(FlightCommandKind.Land, ArduPilotCommander.SpaceAction(State(true, 30, CopterMode.Guided)));
        Assert.Equal(FlightCommandKind.Land, ArduPilotCommander.SpaceAction(State(true, 30, CopterMode.Rtl)));
        Assert.Equal(FlightCommandKind.Takeoff, ArduPilotCommander.SpaceAction(State(true, 12, CopterMode.Land))); // abort landing
    }

    [Theory]
    [InlineData(System.Windows.Forms.Keys.Space, "space")]
    [InlineData(System.Windows.Forms.Keys.A, "auto")]
    [InlineData(System.Windows.Forms.Keys.H, "hold")]
    [InlineData(System.Windows.Forms.Keys.R, "rtl")]
    [InlineData(System.Windows.Forms.Keys.F2, "expand")]
    [InlineData(System.Windows.Forms.Keys.M, "expand")]
    [InlineData(System.Windows.Forms.Keys.C, "chat")]
    [InlineData(System.Windows.Forms.Keys.Z, null)]
    [InlineData(System.Windows.Forms.Keys.Up, null)] // arrows keep their old meaning (keyboard own-ship without SITL)
    public void Hotkeys_SameNamesAsWebotsKeymap(System.Windows.Forms.Keys key, string? name)
        => Assert.Equal(name, Moble_Proj01.Form.MapView.HotkeyName(key));
}
