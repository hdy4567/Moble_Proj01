using System.Net.Http;
using Moble_Proj01.Services;
using Xunit;

namespace Moble_Proj01.Tests;

/// <summary>OpenSky quota guard: 429 back-off shared across instances, account lock, single poller.</summary>
public class OpenSkyGateTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "moble_gate_" + Guid.NewGuid().ToString("N"));
    private string BlockFile => Path.Combine(_dir, "block.json");
    private string LockFile => Path.Combine(_dir, "poller.lock");

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [Fact]
    public void Decide_OrderOfReasons()
    {
        var now = new DateTime(2026, 12, 9, 2, 0, 0, DateTimeKind.Utc);
        Assert.Null(OpenSkyGate.Decide(now, null, isPoller: true, accountOnly: true, hasCredentials: true));
        Assert.Null(OpenSkyGate.Decide(now, null, true, accountOnly: false, hasCredentials: false)); // anonymous opt-in
        Assert.Contains("account lock", OpenSkyGate.Decide(now, null, true, accountOnly: true, hasCredentials: false));
        Assert.Contains("429", OpenSkyGate.Decide(now, now.AddMinutes(30), true, true, true));
        Assert.Null(OpenSkyGate.Decide(now, now.AddSeconds(-1), true, true, true));                  // block expired
        Assert.Contains("another app instance", OpenSkyGate.Decide(now, null, isPoller: false, true, true));
    }

    [Fact]
    public void RetryAfter_PrefersOpenSkyHeader()
    {
        using var r1 = new HttpResponseMessage((System.Net.HttpStatusCode)429);
        r1.Headers.TryAddWithoutValidation("X-Rate-Limit-Retry-After-Seconds", "26413");
        Assert.Equal(TimeSpan.FromSeconds(26413), OpenSkyGate.RetryAfter(r1.Headers));

        using var r2 = new HttpResponseMessage((System.Net.HttpStatusCode)429);
        r2.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(90));
        Assert.Equal(TimeSpan.FromSeconds(90), OpenSkyGate.RetryAfter(r2.Headers));

        using var r3 = new HttpResponseMessage((System.Net.HttpStatusCode)429);
        Assert.Equal(OpenSkyGate.DefaultBlock, OpenSkyGate.RetryAfter(r3.Headers));
    }

    [Fact]
    public void Block_IsSharedByEveryInstanceAndSurvivesRestart()
    {
        var until = DateTime.UtcNow.AddHours(2);
        using (var a = new OpenSkyGate(BlockFile, "id", "secret", accountOnly: true, pollerLockFile: null))
            a.Block(until);
        using var b = new OpenSkyGate(BlockFile, "id", "secret", accountOnly: true, pollerLockFile: null); // "restarted"
        Assert.Equal(until, b.ReadBlockedUntil()!.Value, TimeSpan.FromSeconds(1));
        Assert.Contains("429", b.CheckNow(DateTime.UtcNow));
        Assert.Null(b.CheckNow(until.AddSeconds(1)));
    }

    [Fact]
    public void AccountLock_NoCredentials_NothingSent()
    {
        using var g = new OpenSkyGate(BlockFile, clientId: "", clientSecret: "", accountOnly: true, pollerLockFile: null);
        Assert.False(g.HasCredentials);
        Assert.Contains("OPENSKY_CLIENT_ID", g.CheckNow(DateTime.UtcNow));
    }

    [Fact]
    public async Task NoCredentials_NoTokenRequest()
    {
        using var g = new OpenSkyGate(BlockFile, clientId: "", clientSecret: "", accountOnly: false, pollerLockFile: null);
        using var http = new HttpClient(new ThrowingHandler());
        Assert.Null(await g.GetTokenAsync(http)); // anonymous: no call to the auth server either
    }

    [Fact]
    public void SinglePoller_SecondInstanceDoesNotPoll()
    {
        using var first = new OpenSkyGate(BlockFile, "id", "secret", true, LockFile);
        Assert.Null(first.CheckNow(DateTime.UtcNow));
        using (var second = new OpenSkyGate(BlockFile, "id", "secret", true, LockFile))
        {
            Assert.Contains("another app instance", second.CheckNow(DateTime.UtcNow));
            Assert.False(second.IsPoller);
        }
        first.Dispose(); // first app exits -> the lock is free
        using var third = new OpenSkyGate(BlockFile, "id", "secret", true, LockFile);
        Assert.Null(third.CheckNow(DateTime.UtcNow));
    }

    [Fact]
    public void CorruptBlockFile_IsNotABlock()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(BlockFile, "{not json");
        using var g = new OpenSkyGate(BlockFile, "id", "secret", true, pollerLockFile: null);
        Assert.Null(g.ReadBlockedUntil());
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => throw new InvalidOperationException("no network call expected");
    }
}
