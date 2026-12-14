namespace XGates.Core.Xray.Link;

public static class ServerLinkExporter
{
    public static string? exportLink(ServerProfile profile)
    {
        var raw = profile.raw.Trim();
        return raw.Length > 0 && ServerLinkParser.parse(raw) is ParseResult.Supported ? raw : null;
    }
}
