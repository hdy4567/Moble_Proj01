using System;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Moble_Proj01.Services
{
    /// <summary>
    /// Lightweight local HTTP bridge exposing read-only telemetry to the Slow Loop (Chatbot)
    /// and accepting only validated (safety_km, mode) parameter updates.
    /// </summary>
    public sealed class TelemetryBridgeServer : IDisposable
    {
        private readonly AvoidanceEngine _engine;
        private readonly HttpListener _listener = new();
        private CancellationTokenSource? _cts;

        public TelemetryBridgeServer(AvoidanceEngine engine, string prefix = "http://127.0.0.1:18080/")
        {
            _engine = engine;
            _listener.Prefixes.Add(prefix);
        }

        public void Start()
        {
            if (_listener.IsListening) return;
            try
            {
                _listener.Start();
                _cts = new CancellationTokenSource();
                _ = Task.Run(() => ListenLoopAsync(_cts.Token));
            }
            catch
            {
                // Port already in use or restricted; Fast Loop continues unaffected
            }
        }

        private async Task ListenLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested && _listener.IsListening)
            {
                try
                {
                    var ctx = await _listener.GetContextAsync().ConfigureAwait(false);
                    _ = Task.Run(() => HandleRequestAsync(ctx), token);
                }
                catch
                {
                    break;
                }
            }
        }

        private async Task HandleRequestAsync(HttpListenerContext ctx)
        {
            try
            {
                string path = ctx.Request.Url?.AbsolutePath ?? "/";
                if (ctx.Request.HttpMethod == "GET" && path == "/telemetry")
                {
                    var snap = _engine.GetSnapshot();
                    await WriteJsonAsync(ctx.Response, 200, snap);
                    return;
                }

                if (ctx.Request.HttpMethod == "POST" && path == "/params")
                {
                    using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                    string body = await reader.ReadToEndAsync();
                    using var doc = JsonDocument.Parse(body);
                    double? safetyKm = doc.RootElement.TryGetProperty("safety_km", out var sProp) && sProp.ValueKind == JsonValueKind.Number
                        ? sProp.GetDouble() : null;
                    AvoidanceMode? mode = null;
                    if (doc.RootElement.TryGetProperty("mode", out var mProp) && mProp.ValueKind == JsonValueKind.String)
                    {
                        if (Enum.TryParse<AvoidanceMode>(mProp.GetString(), true, out var parsed))
                            mode = parsed;
                        else
                        {
                            await WriteJsonAsync(ctx.Response, 400, new { error = "Invalid mode" });
                            return;
                        }
                    }

                    bool ok = _engine.TryUpdateParams(safetyKm, mode, out string msg);
                    await WriteJsonAsync(ctx.Response, ok ? 200 : 400, new { ok, message = msg });
                    return;
                }

                await WriteJsonAsync(ctx.Response, 404, new { error = "Not found" });
            }
            catch (Exception ex)
            {
                await WriteJsonAsync(ctx.Response, 500, new { error = ex.Message });
            }
        }

        private static async Task WriteJsonAsync(HttpListenerResponse resp, int statusCode, object payload)
        {
            resp.StatusCode = statusCode;
            resp.ContentType = "application/json; charset=utf-8";
            byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
            resp.ContentLength64 = bytes.Length;
            await resp.OutputStream.WriteAsync(bytes);
            resp.Close();
        }

        public void Dispose()
        {
            _cts?.Cancel();
            if (_listener.IsListening) _listener.Stop();
            _listener.Close();
            _cts?.Dispose();
        }
    }
}
