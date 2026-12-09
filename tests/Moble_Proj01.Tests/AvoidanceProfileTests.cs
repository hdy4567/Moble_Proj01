using Moble_Proj01.Data;
using Moble_Proj01.Form;
using Moble_Proj01.Services;
using Xunit;

namespace Moble_Proj01.Tests;

/// <summary>Section 9 follow-up: drone values for the RL engine come from config, not from aircraft constants.</summary>
public class AvoidanceProfileTests
{
    private static string RepoConfig()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !File.Exists(Path.Combine(d.FullName, "Moble_Proj01.csproj"))) d = d.Parent;
        return Path.Combine(d!.FullName, "assets", "config", "avoidance_profiles.json");
    }

    [Fact]
    public void ConfigFile_LoadsDroneAndAircraftValues()
    {
        var (air, drone) = AvoidanceProfile.Load(RepoConfig());
        Assert.Equal("aircraft", air.Name);
        Assert.Equal(2.0, air.GoalReachedKm);
        Assert.Equal("drone", drone.Name);
        Assert.Equal(0.015, drone.GoalReachedKm);
        Assert.Equal(15.0, drone.MaxOwnSpeedMps);
        Assert.Equal(3.0, drone.MaxDeltaSpeedMps);
        Assert.Equal(0.3, drone.DefaultSafetyKm);
    }

    [Fact]
    public void ConfigFile_IsCopiedNextToTheExe()
    {
        Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, "assets", "config", "avoidance_profiles.json")));
    }

    [Fact]
    public void MissingOrInvalidConfig_FallsBackToDefaults()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"moble_profile_{Guid.NewGuid():N}.json");
        File.WriteAllText(tmp, "{\"drone\":{\"Name\":\"drone\",\"GoalReachedKm\":-1}}");
        try
        {
            var (air, drone) = AvoidanceProfile.Load(tmp);
            Assert.Same(AvoidanceProfile.AircraftDefault, air);
            Assert.Same(AvoidanceProfile.DroneDefault, drone);
        }
        finally { File.Delete(tmp); }
        Assert.Same(AvoidanceProfile.DroneDefault, AvoidanceProfile.Load(tmp + ".missing").Drone);
    }

    [Theory]
    [InlineData(0.0, 60.0 / 350.0)]
    [InlineData(7.5, 205.0 / 350.0)]
    [InlineData(15.0, 1.0)]
    [InlineData(40.0, 1.0)]
    public void DroneSpeed_MapsOntoTheModelsTrainingRange(double droneMps, double expectedObs)
    {
        Assert.Equal(expectedObs, AvoidanceProfile.DroneDefault.ObsOwnSpeed(droneMps), 6);
    }

    [Fact]
    public void AircraftProfile_KeepsTheOriginalObservation()
    {
        Assert.Equal(220.0 / 350.0, AvoidanceProfile.AircraftDefault.ObsOwnSpeed(220.0), 6);
    }

    private static AvoidanceEngine EngineAt(double lat, double lng, double spd, AvoidanceProfile p)
    {
        var e = new AvoidanceEngine(); // committed ONNX model next to the test dll
        e.Profile = p;
        e.TryUpdateParams(null, AvoidanceMode.Auto, out _); // the engine starts in MANUAL; these tests exercise AUTO
        e.UpdateWorldState(lat, lng, 90.0, spd, new RTreeNode(new RTreeRect(-90, 90, -180, 180)));
        return e;
    }

    [Fact]
    public void Drone_GoalReachedOnlyWithin15m()
    {
        using var e = EngineAt(37.5665, 126.9780, 8.0, AvoidanceProfile.DroneDefault);
        Assert.True(e.TryUpdateParams(null, null, out _, 37.5665, 126.9780 + 100.0 / 88_000.0)); // ~100 m east
        Assert.NotEqual("GOAL_REACHED", e.StepOnce().ActiveSource);
        Assert.True(e.TryUpdateParams(null, null, out _, 37.5665, 126.9780 + 10.0 / 88_000.0)); // ~10 m east
        Assert.Equal("GOAL_REACHED", e.StepOnce().ActiveSource);
    }

    [Fact]
    public void Aircraft_GoalReachedWithin2km_DroneIsNot()
    {
        double lngGoal = 126.9780 + 1000.0 / 88_000.0; // ~1 km east
        using var air = EngineAt(37.5665, 126.9780, 220.0, AvoidanceProfile.AircraftDefault);
        air.TryUpdateParams(null, null, out _, 37.5665, lngGoal);
        Assert.Equal("GOAL_REACHED", air.StepOnce().ActiveSource);
        using var drone = EngineAt(37.5665, 126.9780, 8.0, AvoidanceProfile.DroneDefault);
        drone.TryUpdateParams(null, null, out _, 37.5665, lngGoal);
        Assert.NotEqual("GOAL_REACHED", drone.StepOnce().ActiveSource);
    }

    [Fact]
    public void Drone_SpeedDeltaBoundedByProfile_AndSafetyRadiusFollows()
    {
        using var e = EngineAt(37.5665, 126.9780, 8.0, AvoidanceProfile.DroneDefault);
        e.TryUpdateParams(null, null, out _, 37.60, 126.9780);
        var cmd = e.StepOnce();
        Assert.InRange(cmd.DeltaSpeedMps, -3.0, 3.0);
        Assert.Equal(0.3, e.GetSnapshot().SafetyKm, 6);
        Assert.True(e.TryUpdateParams(0.1, null, out _));   // drone allows 100 m
        e.Profile = AvoidanceProfile.AircraftDefault;
        Assert.False(e.TryUpdateParams(0.1, null, out _));  // aircraft minimum is 1 km
    }

    [Fact]
    public void Commander_ApplyProfile_UsesDroneNumbers()
    {
        using var rx = new MavlinkOwnshipReceiver("127.0.0.1", 0);
        var c = new ArduPilotCommander(rx);
        c.ApplyProfile(AvoidanceProfile.DroneDefault);
        if (Environment.GetEnvironmentVariable("MOBLE_SITL_GOAL_REACHED_M") == null) Assert.Equal(15.0, c.GoalReachedM, 6);
        Assert.Equal(3.0, c.MaxDeltaSpeedMps);
        // +3 m/s from the RL = the top of the drone range -> x1.5 cruise
        var (_, spd) = ArduPilotCommander.GoalVelocity(90, 1000, 0, 3.0, 8.0, 15.0, c.MaxDeltaSpeedMps);
        Assert.Equal(12.0, spd, 6);
    }

    [Fact]
    public void DefaultMode_IsManual_AppAndEngine()
    {
        Assert.False(Moble_Proj01.Form.MapView.StartInAutoMode);
        using var e = new AvoidanceEngine();
        Assert.Equal(AvoidanceMode.Manual, e.GetSnapshot().Mode);
        e.TryUpdateParams(null, null, out _, 37.60, 126.978); // a goal alone must not start AUTO
        Assert.Equal("MANUAL", e.StepOnce().ActiveSource);
    }
}