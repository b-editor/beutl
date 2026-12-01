using System.Text.Json.Nodes;

namespace Beutl.Api.Services.SettingsSync;

// The "environments" document: every environment that syncs with the account.
//
//   { "schema": 1, "environments": { "<environmentId>": { "name", "os", "clientVersion", "registeredAt", "lastSyncAt" } } }
//
// Each environment writes only its own entry, except when the user removes another one.
internal static class SettingsSyncEnvironmentsDocument
{
    public const string DocumentName = "environments";

    // An environment's lastSyncAt is written at most this often, and at startup, rather than on every cycle.
    internal static readonly TimeSpan TouchInterval = TimeSpan.FromHours(1);

    private const string EnvironmentsProperty = "environments";

    public static JsonObject CopyOrCreate(JsonObject? cloud)
    {
        JsonObject content = cloud is null ? [] : (JsonObject)cloud.DeepClone();
        content["schema"] ??= SettingsSyncDocument.Schema;
        return content;
    }

    public static bool Contains(JsonObject content, string environmentId)
        => content[EnvironmentsProperty] is JsonObject environments && environments.ContainsKey(environmentId);

    // Registers this environment or brings its entry up to date. Fields this build does not know stay.
    public static void Upsert(
        JsonObject content, SettingsSyncEnvironmentFile environment, string clientVersion, DateTimeOffset now, bool touch)
    {
        JsonObject environments = SettingsSyncDocument.GetOrAddObject(content, EnvironmentsProperty);
        JsonObject entry = SettingsSyncDocument.GetOrAddObject(environments, environment.Id);
        SetIfChanged(entry, "name", environment.Name);
        SetIfChanged(entry, "os", environment.Os);
        SetIfChanged(entry, "clientVersion", clientVersion);
        if (ReadTime(entry, "registeredAt") is null)
            entry["registeredAt"] = now;

        if (touch || ReadTime(entry, "lastSyncAt") is not { } last || now - last >= TouchInterval)
            entry["lastSyncAt"] = now;
    }

    public static bool Remove(JsonObject content, string environmentId)
        => content[EnvironmentsProperty] is JsonObject environments && environments.Remove(environmentId);

    public static IReadOnlyList<SettingsSyncEnvironmentInfo> Read(JsonObject? content, string thisEnvironmentId)
    {
        if (content?[EnvironmentsProperty] is not JsonObject environments)
            return [];

        var list = new List<SettingsSyncEnvironmentInfo>();
        foreach ((string id, JsonNode? node) in environments)
        {
            if (node is not JsonObject entry)
                continue;

            list.Add(new SettingsSyncEnvironmentInfo(
                id,
                ReadString(entry, "name") ?? id,
                ReadString(entry, "os") ?? "",
                ReadString(entry, "clientVersion"),
                ReadTime(entry, "registeredAt"),
                ReadTime(entry, "lastSyncAt"),
                id == thisEnvironmentId));
        }

        return list;
    }

    private static void SetIfChanged(JsonObject entry, string name, string value)
    {
        if (ReadString(entry, name) != value)
            entry[name] = value;
    }

    private static string? ReadString(JsonObject entry, string name)
        => entry[name] is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    private static DateTimeOffset? ReadTime(JsonObject entry, string name)
        => entry[name] is JsonValue value && value.TryGetValue(out DateTimeOffset time) ? time : null;
}
