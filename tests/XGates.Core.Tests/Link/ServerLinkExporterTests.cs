using XGates.Core.Xray.Link;

namespace XGates.Core.Tests.Link;

public sealed class ServerLinkExporterTests
{
    private const string Vless = "vless://00000000-0000-4000-8000-000000000001@192.0.2.1:443?encryption=none&flow=xtls-rprx-vision&security=reality&sni=elastic.co&fp=firefox&pbk=TEST_PUBLIC_KEY&type=tcp&headerType=none#account%40example.test%23PaperVPN_NR";

    [Fact]
    public void Vless_export_preserves_the_original_uri_and_round_trips()
    {
        var profile = VlessParser.parse(Vless)!;
        var exported = ServerLinkExporter.exportLink(profile);

        Assert.Equal(Vless, exported);
        Assert.Equal(profile, VlessParser.parse(exported!));
        Assert.Equal("xtls-rprx-vision", profile.flow);
        Assert.Equal("TEST_PUBLIC_KEY", profile.publicKey);
        Assert.Equal("account@example.test#PaperVPN_NR", profile.remarks);
    }

    [Fact]
    public void Json_config_without_a_source_uri_has_no_link_export()
    {
        var profile = VlessParser.parse(Vless)! with { raw = "json-config" };
        Assert.Null(ServerLinkExporter.exportLink(profile));
    }
}
