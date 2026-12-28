using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Beutl.AgentToolkit.Installation;

public sealed record InstalledFileRecord(string Path, string Sha256)
{
    public AgentToolkitAssetKind? Kind { get; init; }

    // The complete set shipped before Kind was recorded, including the retired quality reviewer.
    // Keep this independent of the current bundle so removing an agent cannot turn it into a skill.
    internal AgentToolkitAssetKind EffectiveKind => Kind ?? (System.IO.Path.GetFileNameWithoutExtension(Path) switch
    {
        "beutl-agent-timeline-builder" or "beutl-agent-look-applier" or "beutl-agent-quality-reviewer"
            => AgentToolkitAssetKind.Subagent,
        _ => AgentToolkitAssetKind.Skill,
    });
}

/// <summary>
/// One place an install put the Beutl MCP entry, with the layout it wrote there: a configuration
/// file (<see cref="Location"/> is its path) or an agent's own registry (the agent's name and scope).
/// </summary>
public sealed record InstalledMcpTarget(string Location, bool IsConfigFile, int Layout)
{
    // Earlier installs recorded only the path. Use the selected agent's settings for those.
    public string? ServersPropertyName { get; init; }

    public McpConfigFormat? ConfigFormat { get; init; }
}

/// <summary>
/// The skills or the subagents of one installation: their folder under its root, the
/// <see cref="AgentToolkitInstallManifestStore.ComputeAssetsHash"/> of the bundled ones it took, and the optional
/// groups among them. Without a hash, which an installation told from the files of an earlier manifest has none of,
/// the recorded files say how current it is.
/// </summary>
public sealed record InstalledAssets(string Directory, string? Hash = null, IReadOnlyList<string>? OptionalGroups = null);

/// <summary>
/// One agent the toolkit was installed for, in one scope and folder. <see cref="AgentToolkitInstallManifest.Files"/>
/// and <see cref="AgentToolkitInstallManifest.McpTargets"/> hold what was written; this says for whom, so that each
/// can be shown, updated and removed on its own. A null component was not installed.
/// </summary>
public sealed record AgentToolkitInstallation(string AgentId, AgentInstallScope Scope, string Root)
{
    public InstalledAssets? Skills { get; init; }

    public InstalledAssets? Subagents { get; init; }

    // The Location of its entry in McpTargets.
    public string? McpLocation { get; init; }

    // Registration did not finish, even if an earlier target is still recorded.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool McpPending { get; init; }

    // The file and property set by hand for that entry, null where they are the agent's own.
    public string? McpConfigFileName { get; init; }

    public string? McpServersPropertyName { get; init; }
}

/// <summary>
/// What Beutl installed for external agents: every asset file written and its content hash, the layout of the MCP
/// entries, and the targets known to hold one. Enables update detection after an app update and safe cleanup of files a
/// newer bundle no longer ships. <paramref name="McpLayout"/> advances only once every target in
/// <paramref name="McpTargets"/> is current; manifests from before targets were recorded have none, so their layout can
/// only be tracked as a whole.
/// <paramref name="Installations"/> says which agents all of this was installed for. It is null in manifests from
/// before it was recorded, for which <see cref="AgentToolkitInstallationFinder"/> tells them from the paths.
/// <paramref name="AssetsHash"/> and <paramref name="OptionalGroups"/> are of the last install alone. They are written
/// for the Beutl versions from before <paramref name="Installations"/>, which compare them with what they ship.
/// </summary>
public sealed record AgentToolkitInstallManifest(
    string AssetsHash,
    IReadOnlyList<InstalledFileRecord> Files,
    int McpLayout = 0,
    IReadOnlyList<InstalledMcpTarget>? McpTargets = null,
    IReadOnlyList<string>? OptionalGroups = null,
    IReadOnlyList<AgentToolkitInstallation>? Installations = null)
{
    /// <summary>
    /// The MCP entries the current installer writes. Manifests from earlier versions carry no
    /// layout (0): those installs wrote a stdio "beutl-agent" entry next to a "beutl-live" URL
    /// entry holding the live bearer token. Layout 1 is the single "beutl-agent" stdio server that
    /// also edits running editors, so an older manifest asks the user to reinstall.
    /// </summary>
    public const int CurrentMcpLayout = 1;
}

public static class AgentToolkitInstallManifestStore
{
    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        WriteIndented = true,
    };

    public static string GetDefaultPath()
    {
        return Path.Combine(BeutlEnvironment.GetHomeDirectoryPath(), "agent-toolkit-install.json");
    }

    public static AgentToolkitInstallManifest? Load(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            return JsonSerializer.Deserialize<AgentToolkitInstallManifest>(
                File.ReadAllText(path), s_jsonOptions);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static void Save(string path, AgentToolkitInstallManifest manifest)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(manifest, s_jsonOptions));
    }

    /// <summary>
    /// True when the recorded install wrote MCP entries of an earlier layout, so the agent
    /// configuration still needs the reinstall that replaces them.
    /// </summary>
    public static bool IsMcpLayoutOutdated(AgentToolkitInstallManifest? manifest)
    {
        return manifest is not null && manifest.McpLayout < AgentToolkitInstallManifest.CurrentMcpLayout;
    }

    // File.Exists also returns false for access errors. Those records must survive for retry.
    internal static bool IsMissing(string path)
    {
        try
        {
            File.GetAttributes(path);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex is FileNotFoundException or DirectoryNotFoundException;
        }
    }

    public static string ComputeAssetsHash(IEnumerable<AgentToolkitAsset> assets)
    {
        var builder = new StringBuilder();
        foreach (AgentToolkitAsset asset in assets
                     .OrderBy(a => a.Kind)
                     .ThenBy(a => a.RelativePath, StringComparer.Ordinal))
        {
            builder.Append(asset.Kind)
                .Append('|')
                .Append(asset.RelativePath)
                .Append('|')
                .Append(ComputeContentHash(asset.Content))
                .Append('\n');
        }

        return ComputeContentHash(builder.ToString());
    }

    public static string ComputeContentHash(string content)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
    }

    /// <summary>
    /// Deletes files from a previous install that the current install no
    /// longer writes (renamed/removed skills). A file whose on-disk content
    /// no longer matches the recorded hash was edited by the user and is
    /// left in place. Returns the deleted paths.
    /// </summary>
    public static IReadOnlyList<string> RemoveStaleFiles(
        IEnumerable<InstalledFileRecord> previousFiles,
        IReadOnlySet<string> currentPaths)
        => RemoveStaleFiles(previousFiles, currentPaths, null);

    internal static IReadOnlyList<string> RemoveStaleFiles(
        IEnumerable<InstalledFileRecord> previousFiles,
        IReadOnlySet<string> currentPaths,
        ISet<InstalledFileRecord>? edited)
    {
        var deleted = new List<string>();
        // The deepest files go first, so that a folder loses its subfolders before its own files and is empty, and
        // removed, when its last file goes: a skill's references/types/, then references/, then the skill's folder.
        foreach (InstalledFileRecord record in previousFiles.OrderByDescending(record => Depth(record.Path)))
        {
            if (currentPaths.Contains(record.Path) || !File.Exists(record.Path))
            {
                continue;
            }

            if (IsUnedited(record) is not { } unedited)
            {
                continue;
            }

            if (!unedited)
            {
                edited?.Add(record);
                continue;
            }

            try
            {
                File.Delete(record.Path);
                deleted.Add(record.Path);
                DeleteDirectoryIfEmpty(Path.GetDirectoryName(record.Path));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return deleted;
    }

    // Whether the file is as the install wrote it; null when it cannot be read.
    internal static bool? IsUnedited(InstalledFileRecord record)
    {
        try
        {
            return string.Equals(
                ComputeContentHash(File.ReadAllText(record.Path)), record.Sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static int Depth(string path)
        => path.Count(c => c == Path.DirectorySeparatorChar || c == Path.AltDirectorySeparatorChar);

    public static StringComparer PathComparer => StringComparer.FromComparison(PathComparison);

    internal static StringComparison PathComparison
        => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    // What resolving a path throws when it is malformed, unsupported or cannot be reached.
    internal static bool IsPathError(Exception ex)
        => ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException;

    private static void DeleteDirectoryIfEmpty(string? directory)
    {
        try
        {
            if (directory is not null
                && Directory.Exists(directory)
                && !Directory.EnumerateFileSystemEntries(directory).Any())
            {
                Directory.Delete(directory);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
