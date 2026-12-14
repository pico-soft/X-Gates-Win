using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using XGates.Core.Compat;
using XGates.Core.Libv2ray;
using XGates.Core.Net;
using XGates.Core.Platform;
using XGates.Core.Settings;
using XGates.Core.Xray.Link;
using L = XGates.Core.Libv2ray.Libv2ray;

namespace XGates.Core.Xray;

public sealed record ExitLocationResult(string countryCode, string countryName, string source, string? ip);

/// <summary>Страна фактического выхода: временный Xray на отдельном порту, HTTP только через его SOCKS.</summary>
public static class ExitLocationChecker
{
    private const int ENDPOINT_TIMEOUT_MS = 5_000;
    private const int MAX_BODY_BYTES = 16 * 1024;
    private static readonly (string url, string source)[] defaultEndpoints =
    [
        ("https://speed.cloudflare.com/meta", "cloudflare"),
        ("https://ipinfo.io/json", "ipinfo"),
    ];

    internal static (string url, string source)[]? endpointsOverrideForTest;
    internal static Func<HttpRoute, CancellationToken, ExitLocationResult?>? requestOverrideForTest;
    internal static Func<Context, ServerProfile, CancellationToken, ExitLocationResult?>? checkOverrideForTest;
    internal static string? lastErrorForTest;

    public static ExitLocationResult? check(Context context, ServerProfile profile, CancellationToken cancellationToken = default)
    {
        lastErrorForTest = null;
        if (checkOverrideForTest != null) return checkOverrideForTest(context, profile, cancellationToken);
        XrayController.ensureEnv(context);
        int port;
        try { port = L.freePort(); }
        catch (SocketException e) { lastErrorForTest = e.Message; return null; }
        if (port == XrayConfig.SOCKS_PORT || port == XrayConfig.HTTP_PORT) { lastErrorForTest = "temporary port collision"; return null; }
        string config;
        try { config = XrayConfigBuilder.buildForSpeedTest(profile, port); }
        catch (Exception e) { lastErrorForTest = e.Message; return null; }
        var core = L.newCoreController(new NoopCallback());
        try
        {
            core.startLoop(config, 0);
            if (!core.isRunning || !awaitPort(port, 2_000, cancellationToken)) { lastErrorForTest = "temporary core did not start"; return null; }
            cancellationToken.ThrowIfCancellationRequested();
            var result = requestOverrideForTest?.Invoke(new HttpRoute.Socks("127.0.0.1", port), cancellationToken)
                ?? detect(new HttpRoute.Socks("127.0.0.1", port), cancellationToken);
            if (result == null) lastErrorForTest ??= "country endpoint failed";
            return result;
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception e)
        {
            lastErrorForTest = e.Message;
            if (SettingsStore.current().verboseLogs) Log.i("ExitLocationChecker", $"{profile.remarks.IfBlank(profile.address)}: {e.Message}");
            return null;
        }
        finally
        {
            try { core.stopLoop(); } catch (Exception) { }
        }
    }

    internal static ExitLocationResult? detect(HttpRoute route, CancellationToken cancellationToken = default)
    {
        foreach (var (url, source) in endpointsOverrideForTest ?? defaultEndpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var conn = new JavaHttpConnection(url, route, "X-Gates/1.0");
            var deadline = Environment.TickCount64 + ENDPOINT_TIMEOUT_MS;
            int left()
            {
                var ms = deadline - Environment.TickCount64;
                if (ms <= 0) throw new TimeoutException("Таймаут определения страны");
                return (int)Math.Min(ENDPOINT_TIMEOUT_MS, ms);
            }
            var headerBudget = left();
            conn.connectTimeout = Math.Max(1, headerBudget / 2);
            conn.readTimeout = Math.Max(1, headerBudget - conn.connectTimeout);
            using var abort = cancellationToken.Register(conn.disconnect);
            try
            {
                if (conn.responseCode() is < 200 or > 299) continue;
                var body = new MemoryStream();
                var buffer = new byte[4096];
                var contentLength = conn.contentLengthLong;
                while (body.Length <= MAX_BODY_BYTES && (contentLength < 0 || body.Length < contentLength))
                {
                    conn.readTimeout = left();
                    var count = Math.Min(buffer.Length, MAX_BODY_BYTES + 1 - (int)body.Length);
                    var chunk = count == buffer.Length ? buffer : new byte[count];
                    var n = conn.read(chunk);
                    if (n < 0) break;
                    body.Write(chunk, 0, n);
                }
                if (body.Length > MAX_BODY_BYTES) continue;
                var result = parse(body.ToArray(), source);
                if (result != null) return result;
                lastErrorForTest = $"{source}: country not recognized: {Encoding.UTF8.GetString(body.ToArray())}";
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return null; }
            catch (Exception e) { lastErrorForTest = $"{source}: {e.Message}"; }
            finally { conn.disconnect(); }
        }
        return null;
    }

    internal static ExitLocationResult? parse(byte[] utf8, string source)
    {
        try
        {
            using var json = JsonDocument.Parse(utf8);
            if (!json.RootElement.TryGetProperty("country", out var country)) return null;
            var code = country.GetString()?.Trim().ToUpperInvariant();
            if (code?.Length != 2 || !code.All(c => c is >= 'A' and <= 'Z')) return null;
            var ip = json.RootElement.TryGetProperty("ip", out var address) ? address.GetString() : null;
            return new ExitLocationResult(code, LocationFilter.countryName(code) ?? code, source, ip);
        }
        catch (Exception) { return null; }
    }

    private static bool awaitPort(int port, int timeoutMs, CancellationToken cancellationToken)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                using var socket = new TcpClient();
                if (socket.ConnectAsync(IPAddress.Loopback, port).Wait(300) && socket.Connected) return true;
            }
            catch (Exception) { }
            Thread.Sleep(75);
        }
        return false;
    }

    private sealed class NoopCallback : CoreCallbackHandler
    {
        public long startup() => 0;
        public long shutdown() => 0;
        public long onEmitStatus(long l, string? s) => 0;
    }
}
