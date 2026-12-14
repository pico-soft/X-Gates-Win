using System.Text;
using XGates.Core.Net;
using XGates.Core.Platform;
using XGates.Core.Settings;
using XGates.Core.Subscription;
using XGates.Core.Tests.Libv2ray;
using XGates.Core.Xray;
using XGates.Core.Xray.Link;

namespace XGates.Core.Tests;

[Collection("xray")]
public sealed class ExitLocationTests : IDisposable
{
    private readonly LocalTestNet net = new();
    private readonly Context ctx = new(Path.Combine(Path.GetTempPath(), "xgates-exit-location-" + Guid.NewGuid().ToString("N")));

    public ExitLocationTests()
    {
        ExitLocationStore.resetForTest();
        WinSettingsStore.update(ctx, new WinSettings { socksPort = LocalTestNet.FreePort(), httpPort = LocalTestNet.FreePort() });
        SubscriptionManager.init(ctx);
    }

    public void Dispose()
    {
        ExitLocationChecker.endpointsOverrideForTest = null;
        ExitLocationChecker.requestOverrideForTest = null;
        ExitLocationChecker.checkOverrideForTest = null;
        ExitLocationStore.resetForTest();
        WinSettingsStore.resetForTest();
        net.Dispose();
        try { Directory.Delete(ctx.filesDir, true); } catch (IOException) { }
    }

    [Fact]
    public void Real_temp_xray_reads_cloudflare_and_falls_back_to_ipinfo()
    {
        var port = net.StartVlessServer();
        var profile = VlessParser.parse($"vless://{LocalTestNet.Uuid}@127.0.0.1:{port}?type=tcp&security=none#PaperVPN_NR")!;
        net.Files["/meta"] = Encoding.UTF8.GetBytes("""{"country":"nl","ip":"198.51.100.8"}""");
        net.Files["/bad"] = Encoding.UTF8.GetBytes("""{"country":"Nauru","ip":"198.51.100.8"}""");
        net.Files["/ipinfo"] = Encoding.UTF8.GetBytes("""{"country":"de","ip":"198.51.100.9"}""");
        var baseUrl = $"http://127.0.0.1:{net.HttpPort}";
        ExitLocationChecker.endpointsOverrideForTest = [($"{baseUrl}/meta", "cloudflare"), ($"{baseUrl}/ipinfo", "ipinfo")];
        var seenPort = 0;
        ExitLocationChecker.requestOverrideForTest = (route, token) =>
        {
            seenPort = ((HttpRoute.Socks)route).port;
            return ExitLocationChecker.detect(route, token);
        };

        var cloudflare = ExitLocationChecker.check(ctx, profile);
        Assert.True(cloudflare != null, ExitLocationChecker.lastErrorForTest);
        Assert.Equal("NL", cloudflare.countryCode);
        Assert.Equal("Нидерланды", cloudflare.countryName);
        Assert.Equal("cloudflare", cloudflare.source);
        Assert.True(seenPort > 0);
        Assert.NotEqual(XrayConfig.SOCKS_PORT, seenPort);
        Assert.NotEqual(XrayConfig.HTTP_PORT, seenPort);

        ExitLocationChecker.endpointsOverrideForTest = [($"{baseUrl}/bad", "cloudflare"), ($"{baseUrl}/ipinfo", "ipinfo")];
        var fallback = ExitLocationChecker.check(ctx, profile);
        Assert.NotNull(fallback);
        Assert.Equal("DE", fallback.countryCode);
        Assert.Equal("ipinfo", fallback.source);
    }

    [Fact]
    public void Discovery_persists_zero_ping_and_skips_cached_servers_on_next_run()
    {
        var port = net.StartVlessServer();
        var body = $"vless://{LocalTestNet.Uuid}@127.0.0.1:{port}?type=tcp&security=none#PaperVPN_NR";
        var (_, imported) = SubscriptionManager.addLocalFromBody(ctx, body, "local");
        Assert.True(imported.ok, imported.error);
        var profile = Assert.Single(SubscriptionManager.allServers(ctx));
        var calls = 0;
        ExitLocationChecker.checkOverrideForTest = (_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return new ExitLocationResult("NL", "Нидерланды", "test", "198.51.100.8");
        };
        var discovery = new ExitLocationDiscovery(ctx);

        var first = discovery.run("Нидерланды");
        first.offer([profile]);
        first.complete();
        Assert.True(first.wait(10_000));
        Assert.Equal(1, calls);
        Assert.Equal("NL", ExitLocationStore.countryCode(profile));
        Assert.Equal(0, SubscriptionManager.allServers(ctx).Single().pingMs);
        Assert.Equal(0, ExitLocationDiscovery.state.value.failed);

        var second = discovery.run("Нидерланды");
        second.offer([profile]);
        second.complete();
        Assert.True(second.wait(10_000));
        Assert.Equal(1, calls);
        Assert.Equal(0, ExitLocationDiscovery.state.value.total);
    }

    [Fact]
    public void Discovery_prioritizes_selected_declared_country()
    {
        var names = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var release = new ManualResetEventSlim();
        ExitLocationChecker.checkOverrideForTest = (_, profile, _) =>
        {
            names.Enqueue(profile.remarks);
            release.Wait(5_000);
            return new ExitLocationResult("NL", "Нидерланды", "test", null);
        };
        ServerProfile P(string name) => VlessParser.parse($"vless://u@{name}.example.com:443?type=tcp#{Uri.EscapeDataString(name)}")!;
        var discovery = new ExitLocationDiscovery(ctx);
        var handle = discovery.run("Нидерланды");
        handle.offer([P("Germany"), P("PaperVPN_NR"), P("Holland")]);
        handle.complete();
        release.Set();
        Assert.True(handle.wait(10_000));
        Assert.Equal("Holland", names.First());
    }
}
