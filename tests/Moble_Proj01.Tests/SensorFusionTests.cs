using System.Net;
using Moble_Proj01.Data;
using Moble_Proj01.Services;
using Xunit;

namespace Moble_Proj01.Tests;

/// <summary>coredocs 12.5 step 6: thermal tracks x data aircraft -> matched / unidentified / data-only.</summary>
public class SensorFusionTests
{
    private const double OwnLat = 37.5665, OwnLng = 126.978, OwnAlt = 130.0;

    [Fact]
    public void Expected_MatchesPythonWorldCompression()
    {
        // reference from sim3d/scaling.py + render_logic.py (origin z 30, camera z 30.4)
        var (b, e) = SensorFusion.Expected(OwnLat, OwnLng, OwnAlt, 37.60, 127.02, 3130.0, camZ: 30.4, originZ: 30.0);
        Assert.Equal(44.820835, b, 4);
        Assert.Equal(21.277736, e, 4);
    }

    private static DTO_flight Ac(string id, double lat, double lng, double alt) =>
        new() { icao24 = id, Callsign = id.ToUpperInvariant(), Latitude = lat, Longitude = lng, AltitudeM = alt };

    private static SensorFrame Frame(params SensorTrack[] t) => new(0, 45.0, 70.0, 30.4, 30.0, t, false);

    [Fact]
    public void Classify_MatchedUnidentifiedAndDataOnly()
    {
        var a = Ac("aaa111", 37.60, 127.02, 3130.0);   // NE, in the camera FOV (heading 45)
        var b = Ac("bbb222", 37.50, 126.978, 3130.0);  // south: behind the camera
        var (ab, ae) = SensorFusion.Expected(OwnLat, OwnLng, OwnAlt, a.Latitude, a.Longitude, a.AltitudeM, 30.4, 30.0);
        var f = Frame(new SensorTrack(1, ab + 1.0, ae - 1.0, 2, false, null),     // within 3 / 4 deg -> a
                      new SensorTrack(2, 20.0, 5.0, 2, true, 12.0));               // nothing there -> unidentified, closing
        var pic = SensorFusion.Classify(f, OwnLat, OwnLng, OwnAlt, new[] { a, b }, DateTime.UtcNow);

        Assert.Equal(SensorFusion.Matched, pic.Tracks[0].Class);
        Assert.Equal("aaa111", pic.Tracks[0].Icao24);
        Assert.Equal(SensorFusion.Unidentified, pic.Tracks[1].Class);
        Assert.True(pic.Tracks[1].Closing);
        Assert.Equal((1, 1, 1), (pic.Matched, pic.Unidentified, pic.Closing));
        var only = Assert.Single(pic.DataOnly);
        Assert.Equal("bbb222", only.Icao24);
        Assert.False(only.InFov);
    }

    [Fact]
    public void Classify_OutsideToleranceIsUnidentified_AndEachAircraftMatchedOnce()
    {
        var a = Ac("aaa111", 37.60, 127.02, 3130.0);
        var (ab, ae) = SensorFusion.Expected(OwnLat, OwnLng, OwnAlt, a.Latitude, a.Longitude, a.AltitudeM, 30.4, 30.0);
        var pic = SensorFusion.Classify(Frame(
            new SensorTrack(1, ab + 3.5, ae, 2, false, null),   // bearing off by 3.5 > 3
            new SensorTrack(2, ab, ae, 2, false, null),          // exact
            new SensorTrack(3, ab + 0.5, ae, 2, false, null)),   // also close, but a is taken
            OwnLat, OwnLng, OwnAlt, new[] { a }, DateTime.UtcNow);
        Assert.Equal(new[] { "unidentified", "matched", "unidentified" }, pic.Tracks.Select(t => t.Class));
        Assert.Empty(pic.DataOnly);
    }

    [Fact]
    public void Parse_ReadsSupervisorPayload()
    {
        var f = SensorFusion.Parse("{\"t\":1.5,\"testbed\":true,\"cam\":{\"heading_deg\":90,\"fov_deg\":70,\"z\":31},\"origin_z\":30," +
                                   "\"own\":{\"lat\":37.5,\"lng\":127.0,\"alt_m\":120}," +
                                   "\"tracks\":[{\"id\":7,\"bearing\":91.5,\"elev\":2.0,\"size_deg\":1.2,\"closing\":true,\"ttc_s\":9.5}]}");
        Assert.True(f.TestBed);
        Assert.Equal(37.5, f.OwnLat);
        var t = Assert.Single(f.Tracks);
        Assert.Equal((7, 91.5, true, 9.5), (t.Id, t.BearingDeg, t.Closing, t.TtcS!.Value));
    }

    [Fact]
    public async Task Bridge_SensorRoute_PostOnly_BadJsonIs400()
    {
        int port;
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start(); port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop();
        using var engine = new AvoidanceEngine("no-model.onnx");
        using var bridge = new TelemetryBridgeServer(engine, $"http://127.0.0.1:{port}/",
            sensorHandler: body => new { n = SensorFusion.Parse(body).Tracks.Count });
        bridge.Start();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        string url = $"http://127.0.0.1:{port}/sensor";
        var ok = await http.PostAsync(url, new StringContent("{\"cam\":{\"heading_deg\":0,\"fov_deg\":70,\"z\":30},\"tracks\":[{\"id\":1,\"bearing\":1,\"elev\":0}]}"));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Contains("\"n\":1", await ok.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await http.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsync(url, new StringContent("{\"tracks\":[]}"))).StatusCode);
    }
}
