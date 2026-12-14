using System.Text.Json.Serialization;
using XGates.Core.Platform;
using XGates.Core.Subscription;
using XGates.Core.Xray.Link;

namespace XGates.Core.Xray;

public sealed record ExitLocationEntry(
    [property: JsonPropertyName("countryCode")] string countryCode,
    [property: JsonPropertyName("countryName")] string countryName,
    [property: JsonPropertyName("source")] string source,
    [property: JsonPropertyName("checkedAtMs")] long checkedAtMs);

/// <summary>Подтверждённые выходные страны. Ключ — полная идентичность соединения, а не меняющийся id подписки.</summary>
public static class ExitLocationStore
{
    private const string TAG = "ExitLocationStore";
    private const string FILE_NAME = "win_server_locations.json";
    private const string TMP_NAME = "win_server_locations.json.tmp";
    private static readonly object Sync = new();
    private static readonly MutableStateFlow<IReadOnlyDictionary<string, ExitLocationEntry>> _state =
        new(new Dictionary<string, ExitLocationEntry>(StringComparer.Ordinal));

    public static StateFlow<IReadOnlyDictionary<string, ExitLocationEntry>> state => _state.asStateFlow();
    public static IReadOnlyDictionary<string, ExitLocationEntry> current() => _state.value;

    public static void init(Context context)
    {
        var path = Path.Combine(context.filesDir, FILE_NAME);
        if (!File.Exists(path)) { resetForTest(); return; }
        try
        {
            var loaded = KJson.decodeFromString<Dictionary<string, ExitLocationEntry>>(File.ReadAllText(path));
            var valid = loaded.Where(it => validCode(it.Value.countryCode))
                .ToDictionary(it => it.Key, it => it.Value with { countryCode = it.Value.countryCode.ToUpperInvariant() }, StringComparer.Ordinal);
            lock (Sync) _state.value = valid;
        }
        catch (Exception e)
        {
            resetForTest();
            Log.w(TAG, "load failed, keeping empty cache", e);
        }
    }

    public static string? countryCode(ServerProfile profile) => countryCode(SubscriptionManager.serverKey(profile));

    public static string? countryCode(string serverKey)
    {
        var snapshot = _state.value;
        return snapshot.TryGetValue(serverKey, out var entry) ? entry.countryCode : null;
    }

    public static bool record(Context context, ServerProfile profile, string countryCode, string source)
    {
        var code = countryCode.Trim().ToUpperInvariant();
        if (!validCode(code)) return false;
        var key = SubscriptionManager.serverKey(profile);
        var entry = new ExitLocationEntry(code, LocationFilter.countryName(code) ?? code, source, JavaSystem.currentTimeMillis());
        lock (Sync)
        {
            var next = new Dictionary<string, ExitLocationEntry>(_state.value, StringComparer.Ordinal) { [key] = entry };
            try
            {
                KJson.atomicWrite(Path.Combine(context.filesDir, FILE_NAME), Path.Combine(context.filesDir, TMP_NAME), KJson.encodeToString(next));
            }
            catch (Exception e) { Log.w(TAG, "save failed", e); return false; }
            _state.value = next;
            return true;
        }
    }

    private static bool validCode(string? code) =>
        code?.Length == 2 && code.All(c => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z');

    internal static void resetForTest()
    {
        lock (Sync) _state.value = new Dictionary<string, ExitLocationEntry>(StringComparer.Ordinal);
    }
}
