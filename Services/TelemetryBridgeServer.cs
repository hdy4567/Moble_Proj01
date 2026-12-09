using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Moble_Proj01.Services
{
    /// <summary>
    /// Lightweight local TCP/HTTP bridge exposing read-only telemetry to the Slow Loop (Chatbot)
    /// and accepting only validated (safety_km, mode) parameter updates.
    /// Uses TcpListener to avoid Windows HTTP.sys URL ACL / PID 4 conflicts.
    /// </summary>
    public sealed class TelemetryBridgeServer : IDisposable
    {
        private readonly AvoidanceEngine _engine;
        private readonly IPAddress _address;
        private readonly int _port;
        private TcpListener? _listener;
        private CancellationTokenSource? _cts;

        private readonly Func<object?>? _nearestProvider;
        private readonly Func<string, Task<string>>? _commandHandler;
        private readonly Func<string, object>? _sensorHandler;
        private readonly Func<object>? _webotsInputStats;

        /// <param name="nearestProvider">Returns the latest immutable nearest-K payload (read-only GET /aircraft/nearest).</param>
        /// <param name="commandHandler">POST /command {"text": "..."}: the same text commands as the chat box (flight
        /// commands go to ArduPilot). Loopback only, like the rest of the bridge. Null = route disabled (404).</param>
        public TelemetryBridgeServer(AvoidanceEngine engine, string prefix = "http://127.0.0.1:18080/", Func<object?>? nearestProvider = null,
            Func<string, Task<string>>? commandHandler = null, Func<string, object>? sensorHandler = null,
            Func<object>? webotsInputStats = null)
        {
            _webotsInputStats = webotsInputStats;
            _sensorHandler = sensorHandler;
            _engine = engine;
            _nearestProvider = nearestProvider;
            _commandHandler = commandHandler;
            var uri = new Uri(prefix);
            _address = IPAddress.TryParse(uri.Host, out var ip) ? ip : IPAddress.Loopback;
            _port = uri.Port > 0 ? uri.Port : 18080;
        }

        public void Start()
        {
            if (_listener != null) return;
            try
            {
                _listener = new TcpListener(_address, _port);
                _listener.Start();
                _cts = new CancellationTokenSource();
                _ = Task.Run(() => ListenLoopAsync(_cts.Token));
            }
            catch
            {
                _listener = null;
            }
        }

        private async Task ListenLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested && _listener != null)
            {
                try
                {
                    var client = await _listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                    _ = Task.Run(() => HandleClientAsync(client), token);
                }
                catch
                {
                    break;
                }
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);

                    string? requestLine = await reader.ReadLineAsync().ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(requestLine))
                        return;

                    string[] parts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    string method = parts.Length > 0 ? parts[0].ToUpperInvariant() : "GET";
                    string rawPath = parts.Length > 1 ? parts[1] : "/";
                    string path = rawPath.Split('?')[0];

                    int contentLength = 0;
                    string? line;
                    while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync().ConfigureAwait(false)))
                    {
                        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        {
                            int.TryParse(line.Substring("Content-Length:".Length).Trim(), out contentLength);
                        }
                    }

                    string body = string.Empty;
                    if (contentLength > 0)
                    {
                        // Content-Length counts BYTES; a UTF-8 body (e.g. Korean) has fewer chars than bytes, so count
                        // the bytes of what was read instead of waiting for contentLength chars (that never arrive).
                        var sb = new StringBuilder();
                        char[] buf = new char[Math.Min(contentLength, 8192)];
                        int bytesRead = 0;
                        while (bytesRead < contentLength)
                        {
                            int n = await reader.ReadAsync(buf, 0, Math.Min(buf.Length, contentLength - bytesRead)).ConfigureAwait(false);
                            if (n <= 0) break;
                            sb.Append(buf, 0, n);
                            bytesRead += Encoding.UTF8.GetByteCount(buf, 0, n);
                        }
                        body = sb.ToString();
                    }

                    if (method == "GET" && path == "/telemetry")
                    {
                        var snap = _engine.GetSnapshot();
                        await WriteHttpJsonAsync(stream, 200, "OK", snap).ConfigureAwait(false);
                        return;
                    }

                    if (method == "GET" && path == "/webots-in" && _webotsInputStats != null)
                    {
                        // read-only: Webots -> app shared-memory input path (event/poll wake-ups, latency)
                        await WriteHttpJsonAsync(stream, 200, "OK", _webotsInputStats()).ConfigureAwait(false);
                        return;
                    }

                    if (path == "/aircraft/nearest")
                    {
                        // read-only route: GET only, never mutates state
                        if (method != "GET")
                        {
                            await WriteHttpJsonAsync(stream, 405, "Method Not Allowed", new { error = "GET only (read-only route)" }).ConfigureAwait(false);
                            return;
                        }
                        object? payload = _nearestProvider?.Invoke();
                        if (payload == null)
                            await WriteHttpJsonAsync(stream, 503, "Service Unavailable", new { error = "nearest set not ready" }).ConfigureAwait(false);
                        else
                            await WriteHttpJsonAsync(stream, 200, "OK", payload).ConfigureAwait(false);
                        return;
                    }

                    if (path == "/command" && _commandHandler != null)
                    {
                        if (method != "POST")
                        {
                            await WriteHttpJsonAsync(stream, 405, "Method Not Allowed", new { error = "POST only" }).ConfigureAwait(false);
                            return;
                        }
                        using var cdoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
                        string? text = cdoc.RootElement.TryGetProperty("text", out var tProp) && tProp.ValueKind == JsonValueKind.String
                            ? tProp.GetString() : null;
                        if (string.IsNullOrWhiteSpace(text) || text.Length > 200)
                        {
                            await WriteHttpJsonAsync(stream, 400, "Bad Request", new { error = "body must be {\"text\": \"...\"} (1-200 chars)" }).ConfigureAwait(false);
                            return;
                        }
                        string reply = await _commandHandler(text).ConfigureAwait(false);
                        await WriteHttpJsonAsync(stream, 200, "OK", new { ok = true, reply }).ConfigureAwait(false);
                        return;
                    }

                    if (path == "/sensor" && _sensorHandler != null)
                    {
                        // POST /sensor: thermal-camera detections from the Webots supervisor (coredocs 12.5). The reply
                        // carries the app's classification (matched / unidentified / closing) so the HUD can colour boxes.
                        if (method != "POST")
                        {
                            await WriteHttpJsonAsync(stream, 405, "Method Not Allowed", new { error = "POST only" }).ConfigureAwait(false);
                            return;
                        }
                        if (contentLength > 65536)
                        {
                            await WriteHttpJsonAsync(stream, 413, "Payload Too Large", new { error = "max 64 KB" }).ConfigureAwait(false);
                            return;
                        }
                        object res;
                        try { res = _sensorHandler(body); }
                        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or KeyNotFoundException)
                        {
                            await WriteHttpJsonAsync(stream, 400, "Bad Request", new { error = ex.Message }).ConfigureAwait(false);
                            return;
                        }
                        await WriteHttpJsonAsync(stream, 200, "OK", res).ConfigureAwait(false);
                        return;
                    }

                    if (method == "POST" && path == "/params")
                    {
                        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
                        double? safetyKm = doc.RootElement.TryGetProperty("safety_km", out var sProp) && sProp.ValueKind == JsonValueKind.Number
                            ? sProp.GetDouble() : null;
                        double? targetLat = doc.RootElement.TryGetProperty("target_lat", out var tLatProp) && tLatProp.ValueKind == JsonValueKind.Number
                            ? tLatProp.GetDouble() : null;
                        double? targetLng = doc.RootElement.TryGetProperty("target_lng", out var tLngProp) && tLngProp.ValueKind == JsonValueKind.Number
                            ? tLngProp.GetDouble() : null;
                        bool clearTarget = doc.RootElement.TryGetProperty("clear_target", out var cProp) && cProp.ValueKind == JsonValueKind.True;
                        AvoidanceMode? mode = null;
                        if (doc.RootElement.TryGetProperty("mode", out var mProp) && mProp.ValueKind == JsonValueKind.String)
                        {
                            if (Enum.TryParse<AvoidanceMode>(mProp.GetString(), true, out var parsed))
                                mode = parsed;
                            else
                            {
                                await WriteHttpJsonAsync(stream, 400, "Bad Request", new { error = "Invalid mode" }).ConfigureAwait(false);
                                return;
                            }
                        }

                        bool ok = _engine.TryUpdateParams(safetyKm, mode, out string msg, targetLat, targetLng, clearTarget);
                        await WriteHttpJsonAsync(stream, ok ? 200 : 400, ok ? "OK" : "Bad Request", new { ok, message = msg }).ConfigureAwait(false);
                        return;
                    }

                    await WriteHttpJsonAsync(stream, 404, "Not Found", new { error = "Not found" }).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    try
                    {
                        await WriteHttpJsonAsync(client.GetStream(), 500, "Internal Server Error", new { error = ex.Message }).ConfigureAwait(false);
                    }
                    catch { }
                }
            }
        }

        private static async Task WriteHttpJsonAsync(NetworkStream stream, int statusCode, string reason, object payload)
        {
            byte[] jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
            string header =
                $"HTTP/1.1 {statusCode} {reason}\r\n" +
                "Content-Type: application/json; charset=utf-8\r\n" +
                $"Content-Length: {jsonBytes.Length}\r\n" +
                "Connection: close\r\n\r\n";
            byte[] headerBytes = Encoding.UTF8.GetBytes(header);
            await stream.WriteAsync(headerBytes).ConfigureAwait(false);
            await stream.WriteAsync(jsonBytes).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
        }

        public void Dispose()
        {
            _cts?.Cancel();
            try { _listener?.Stop(); } catch { }
            _listener = null;
            _cts?.Dispose();
        }
    }
}
