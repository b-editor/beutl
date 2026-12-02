using System.Text.Json.Nodes;

namespace Beutl.Api.Services.SettingsSync;

// The "environments" document: every environment that syncs with the account.
//
//   { "schema": 1, "environments": { "<environmentId>": { "name", "os", "clientVersion", "registeredAt", "lastSyncAt",
//     "packages": [ { "name", "version" } ] } } }
//
// Each environment writes only its own entry, except when the user removes another one. "packages" lists the packages
// the environment has installed (#5195), ordered by name; an entry from a build that does not list them has none.
internal static class SettingsSyncEnvironmentsDocument
{
    public const string DocumentName = "environments";

    // An environment's lastSyncAt is written at most this often, and at startup, rather than on every cycle.
    internal static readonly TimeSpan TouchInterval = TimeSpan.FromHours(1);

    private const string EnvironmentsProperty = "environments";
    private const string PackagesProperty = "packages";

    public static JsonObject CopyOrCreate(JsonObject? cloud)
    {
        JsonObject content = cloud is null ? [] : (JsonObject)cloud.DeepClone();
        content["schema"] ??= SettingsSyncDocument.Schema;
        return content;
    }

    public static bool Contains(JsonObject content, string environmentId)
        => content[EnvironmentsProperty] is JsonObject environments && environments.ContainsKey(environmentId);

    // Registers this environment or brings its entry up to date. Fields this build does not know stay. The packages
    // are null when the installed ones are not known, which leaves the entry's list as it is.
    public static void Upsert(
        JsonObject content, SettingsSyncEnvironmentFile environment, string clientVersion, DateTimeOffset now, bool touch,
        IReadOnlyList<SettingsSyncEnvironmentPackage>? packages)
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

        if (packages is null)
            return;

        // A list that already names these packages stays as it is, with what another build wrote in it.
        SettingsSyncEnvironmentPackage[] listed = Order(packages);
        if (!ReadPackages(entry).SequenceEqual(listed))
        {
            entry[PackagesProperty] = new JsonArray(
            [
                .. listed.Select(package => new JsonObject { ["name"] = package.Name, ["version"] = package.Version })
            ]);
        }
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
                id == thisEnvironmentId)
            {
                Packages = ReadPackages(entry),
            });
        }

        return list;
    }

    // One per package, ordered by name: the same packages make the same list in whatever order they are given, so that
    // an unchanged list compares equal from one cycle to the next and is not uploaded again.
    private static SettingsSyncEnvironmentPackage[] Order(IReadOnlyList<SettingsSyncEnvironmentPackage> packages)
    {
        var ordered = new List<SettingsSyncEnvironmentPackage>();
        foreach (SettingsSyncEnvironmentPackage package in packages
                     .Where(package => !string.IsNullOrWhiteSpace(package.Name))
                     .OrderBy(package => package.Name, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(package => package.Name, StringComparer.Ordinal)
                     .ThenBy(package => package.Version, StringComparer.Ordinal))
        {
            if (ordered.Count == 0 || !StringComparer.OrdinalIgnoreCase.Equals(ordered[^1].Name, package.Name))
                ordered.Add(package);
        }

        return [.. ordered];
    }

    // Items that are not a package with a name are left out.
    private static SettingsSyncEnvironmentPackage[] ReadPackages(JsonObject entry)
    {
        if (entry[PackagesProperty] is not JsonArray array)
            return [];

        var packages = new List<SettingsSyncEnvironmentPackage>();
        foreach (JsonNode? node in array)
        {
            if (node is JsonObject item && ReadString(item, "name") is { Length: > 0 } name)
                packages.Add(new SettingsSyncEnvironmentPackage(name, ReadString(item, "version") ?? ""));
        }

        return [.. packages];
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
