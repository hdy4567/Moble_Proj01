using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Tasks;

namespace Moble_Proj01.Services
{
    /// <summary>
    /// Guards every OpenSky call so the PC's quota is not burnt again:
    ///  1. 429 back-off: on HTTP 429 the wait the server sends (X-Rate-Limit-Retry-After-Seconds, else Retry-After)
    ///     is saved to a block file shared by every app instance on this PC (and survives restarts). No call is made
    ///     until that time has passed.
    ///  2. Account lock: by default only authenticated calls are made (OAuth2 client credentials from the environment:
    ///     OPENSKY_CLIENT_ID / OPENSKY_CLIENT_SECRET). Without them nothing is sent. MOBLE_OPENSKY_ALLOW_ANONYMOUS=1
    ///     turns the old anonymous polling back on.
    ///  3. One poller per PC: an exclusive lock file held open by the polling instance (released by the OS when the
    ///     process exits, not tied to a thread); a second app instance does not poll at all.
    /// Credentials are only read from environment variables; they are never written to the repo, the block file or logs.
    /// </summary>
    public sealed class OpenSkyGate : IDisposable
    {
        public const string TokenUrl = "https://auth.opensky-network.org/auth/realms/opensky-network/protocol/openid-connect/token";
        public static readonly TimeSpan DefaultBlock = TimeSpan.FromHours(1); // 429 without a retry header


        private readonly string _blockFile;
        private readonly string? _clientId;
        private readonly string? _clientSecret;
        private readonly string? _pollerLockFile;
        private FileStream? _pollerLock;
        private string? _token;
        private DateTime _tokenUntilUtc;

        public bool AccountOnly { get; }
        public bool HasCredentials => !string.IsNullOrEmpty(_clientId) && !string.IsNullOrEmpty(_clientSecret);

        public OpenSkyGate(string? blockFile = null, string? clientId = null, string? clientSecret = null, bool? accountOnly = null,
                           string? pollerLockFile = "")
        {
            _blockFile = blockFile ?? Environment.GetEnvironmentVariable("MOBLE_OPENSKY_BLOCK_FILE")
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Moble_Proj01", "opensky_block.json");
            _clientId = clientId ?? Environment.GetEnvironmentVariable("OPENSKY_CLIENT_ID");
            _clientSecret = clientSecret ?? Environment.GetEnvironmentVariable("OPENSKY_CLIENT_SECRET");
            AccountOnly = accountOnly ?? Environment.GetEnvironmentVariable("MOBLE_OPENSKY_ALLOW_ANONYMOUS") != "1";
            // "" = default next to the block file, null = no single-poller lock (tests)
            _pollerLockFile = pollerLockFile == "" ? Path.Combine(Path.GetDirectoryName(_blockFile)!, "opensky_poller.lock") : pollerLockFile;
        }

        /// <summary>The pure decision (unit tested). Null = allowed, otherwise the reason nothing is sent.</summary>
        public static string? Decide(DateTime nowUtc, DateTime? blockedUntilUtc, bool isPoller, bool accountOnly, bool hasCredentials)
        {
            if (!isPoller) return "another app instance is already polling OpenSky";
            if (blockedUntilUtc.HasValue && nowUtc < blockedUntilUtc.Value)
                return $"rate limited (429) until {blockedUntilUtc.Value.ToLocalTime():HH:mm:ss}, {(blockedUntilUtc.Value - nowUtc).TotalMinutes:F0} min left";
            if (accountOnly && !hasCredentials)
                return "account lock: set OPENSKY_CLIENT_ID / OPENSKY_CLIENT_SECRET (or MOBLE_OPENSKY_ALLOW_ANONYMOUS=1)";
            return null;
        }

        public bool IsPoller => _pollerLockFile == null || _pollerLock != null;

        /// <summary>Why nothing may be sent now (null = go). Tries to become the single poller first.</summary>
        public string? CheckNow(DateTime nowUtc)
        {
            if (_pollerLockFile != null && _pollerLock == null)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(_pollerLockFile)!);
                    _pollerLock = new FileStream(_pollerLockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                }
                catch (IOException) { }                  // another instance holds it
                catch (UnauthorizedAccessException) { }
            }
            return Decide(nowUtc, ReadBlockedUntil(), IsPoller, AccountOnly, HasCredentials);
        }

        /// <summary>Seconds to wait from a 429 response: OpenSky's X-Rate-Limit-Retry-After-Seconds, then Retry-After.</summary>
        public static TimeSpan RetryAfter(HttpResponseHeaders headers)
        {
            if (headers.TryGetValues("X-Rate-Limit-Retry-After-Seconds", out var v) &&
                long.TryParse(v.FirstOrDefault(), out long s) && s > 0)
                return TimeSpan.FromSeconds(s);
            if (headers.RetryAfter?.Delta is TimeSpan d && d > TimeSpan.Zero) return d;
            if (headers.RetryAfter?.Date is DateTimeOffset at && at > DateTimeOffset.UtcNow) return at - DateTimeOffset.UtcNow;
            return DefaultBlock;
        }

        public void Block(DateTime untilUtc)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_blockFile)!);
                File.WriteAllText(_blockFile, JsonSerializer.Serialize(new { blocked_until_utc = untilUtc.ToString("o") }));
            }
            catch (IOException) { } // another instance writing: the next 429 retries
            catch (UnauthorizedAccessException) { }
        }

        public DateTime? ReadBlockedUntil()
        {
            try
            {
                if (!File.Exists(_blockFile)) return null;
                using var doc = JsonDocument.Parse(File.ReadAllText(_blockFile));
                return doc.RootElement.TryGetProperty("blocked_until_utc", out var p) && DateTime.TryParse(p.GetString(), null,
                    System.Globalization.DateTimeStyles.RoundtripKind, out var t) ? t.ToUniversalTime() : null;
            }
            catch (Exception) { return null; } // corrupt / being written: treat as not blocked, a 429 will re-block
        }

        /// <summary>Bearer token (OAuth2 client credentials), cached until a minute before it expires.</summary>
        public async Task<string?> GetTokenAsync(HttpClient http)
        {
            if (!HasCredentials) return null;
            if (_token != null && DateTime.UtcNow < _tokenUntilUtc) return _token;
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials", ["client_id"] = _clientId!, ["client_secret"] = _clientSecret!,
            });
            using var resp = await http.PostAsync(TokenUrl, form).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"OpenSky token request failed: {(int)resp.StatusCode}");
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync().ConfigureAwait(false));
            _token = doc.RootElement.GetProperty("access_token").GetString();
            int expires = doc.RootElement.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out int x) ? x : 1800;
            _tokenUntilUtc = DateTime.UtcNow.AddSeconds(Math.Max(60, expires - 60));
            return _token;
        }

        public void Dispose()
        {
            _pollerLock?.Dispose();
            _pollerLock = null;
        }
    }
}
