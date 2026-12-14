using XGates.Core.Platform;
using XGates.Core.Settings;
using XGates.Core.Xray;
using XGates.Core.Xray.Link;

namespace XGates.Core.Tests;

[Collection("xray")]
public sealed class LocationFilterTests : IDisposable
{
    private readonly Context ctx = new(Path.Combine(Path.GetTempPath(), "xgates-location-" + Guid.NewGuid().ToString("N")));

    public LocationFilterTests()
    {
        WinSettingsStore.resetForTest();
        ExitLocationStore.resetForTest();
    }

    public void Dispose()
    {
        WinSettingsStore.resetForTest();
        ExitLocationStore.resetForTest();
        try { Directory.Delete(ctx.filesDir, true); } catch (IOException) { }
    }

    private static ServerProfile P(string name) =>
        VlessParser.parse($"vless://u@example.com:443?type=tcp#{Uri.EscapeDataString(name)}")!;

    [Theory]
    [InlineData("Германия", "🇩🇪 DE | Frankfurt", true)]
    [InlineData("Германия", "🇳🇱 NL | Amsterdam", false)]
    [InlineData("Нидерланды", "Holland Amsterdam", true)]
    [InlineData("Нидерланды", "account@papervpn.io#PaperVPN_NR", false)]
    [InlineData("PaperVPN_NR", "account@papervpn.io#PaperVPN_NR", true)]
    [InlineData("Netherlands", "Нидерланды · Амстердам", true)]
    [InlineData("de", "Frankfurt DE-01", true)]
    [InlineData("de", "Node One", false)]
    [InlineData("Великобритания", "Duke 01", false)]
    [InlineData("США", "🇺🇸 US New York", true)]
    public void Country_names_flags_and_codes_match_only_declared_location(string query, string name, bool expected) =>
        Assert.Equal(expected, LocationFilter.matches(P(name), query));

    [Fact]
    public void Unknown_query_is_case_insensitive_substring_and_normalizes_yo()
    {
        Assert.True(LocationFilter.matches(P("Premium · Frankfurt am Main"), "frankFURT"));
        Assert.True(LocationFilter.matches(P("Ёлки · Амстердам"), "елки"));
        Assert.False(LocationFilter.matches(P("Germany · Frankfurt"), "Amsterdam"));
        Assert.True(LocationFilter.matches(P("любой сервер"), ""));
        Assert.True(LocationFilter.matches(P("любой сервер"), null));
    }

    [Fact]
    public void Declared_locations_are_unique_canonical_and_sorted()
    {
        var locations = LocationFilter.declaredLocations([
            P("🇳🇱 Amsterdam"), P("Germany · Frankfurt"), P("DE · Berlin"), P("без страны"),
        ]);
        Assert.Equal(["Германия", "Нидерланды"], locations);
    }

    [Fact]
    public void Location_survives_restart_and_old_settings_file_means_all()
    {
        Assert.True(WinSettingsStore.update(ctx, WinSettingsStore.current() with { locationQuery = "Нидерланды", locationMode = LocationMode.IP }));
        WinSettingsStore.resetForTest();
        WinSettingsStore.init(ctx);
        Assert.Equal("Нидерланды", WinSettingsStore.current().locationQuery);
        Assert.Equal(LocationMode.IP, WinSettingsStore.current().locationMode);

        File.WriteAllText(Path.Combine(ctx.filesDir, "win_settings.json"), """{ "socksPort": 10815, "httpPort": 10816 }""");
        WinSettingsStore.resetForTest();
        WinSettingsStore.init(ctx);
        Assert.Equal("", WinSettingsStore.current().locationQuery);
        Assert.Equal(LocationMode.NAME, WinSettingsStore.current().locationMode);
    }

    [Fact]
    public void Ip_mode_requires_confirmed_country_but_free_text_still_uses_name()
    {
        var nl = P("account@papervpn.io#PaperVPN_NR") with { address = "nl.example.com" };
        var de = P("Germany · Frankfurt") with { address = "de.example.com" };
        var unknown = P("Amsterdam without country metadata") with { address = "unknown.example.com" };
        Assert.True(ExitLocationStore.record(ctx, nl, "nl", "test"));
        Assert.True(ExitLocationStore.record(ctx, de, "DE", "test"));
        WinSettingsStore.update(ctx, WinSettingsStore.current() with { locationQuery = "Нидерланды", locationMode = LocationMode.IP });

        Assert.True(ServerFilter.locationAllowed(nl));
        Assert.False(ServerFilter.locationAllowed(de));
        Assert.False(ServerFilter.locationAllowed(unknown));
        Assert.True(LocationFilter.matchesExitCountry(nl, "PaperVPN_NR"));
        Assert.True(LocationFilter.matchesExitCountry(unknown, "PaperVPN_NR") == false);
        WinSettingsStore.update(ctx, WinSettingsStore.current() with { locationQuery = "" });
        Assert.True(ServerFilter.locationAllowed(de));
        Assert.True(ServerFilter.locationAllowed(unknown));
        Assert.Equal(["Германия", "Нидерланды"], LocationFilter.availableLocations([nl, de, unknown]));
    }

    [Fact]
    public void Exit_country_cache_survives_restart_and_is_bound_to_full_server_key()
    {
        var original = P("PaperVPN_NR");
        Assert.True(ExitLocationStore.record(ctx, original, "NL", "cloudflare"));
        ExitLocationStore.resetForTest();
        ExitLocationStore.init(ctx);
        Assert.Equal("NL", ExitLocationStore.countryCode(original));

        var changed = VlessParser.parse("vless://other@example.com:443?type=tcp#PaperVPN_NR")!;
        Assert.Null(ExitLocationStore.countryCode(changed));
        Assert.False(ExitLocationStore.record(ctx, original, "Nauru", "bad"));
    }
}
