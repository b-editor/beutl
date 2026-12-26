using System.Text;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.RemoteControl;

namespace Beutl.Services;

// Importing a file a phone uploaded into a project's resources as a material (#48).
internal sealed class RemoteMaterials(
    RemoteProjectCatalog catalog,
    IRemoteReceivedFiles received,
    Func<RemoteSession, string> accountOf
)
{
    private static readonly object s_importGate = new();
    private readonly Dictionary<string, RemoteMaterial> _imported = new(StringComparer.Ordinal);

    public void Register(RemoteMethods methods)
    {
        const string capability = RemoteMaterialMethods.Capability;
        methods.Add<RemoteImportMaterialParams, RemoteMaterial>(
            capability,
            RemoteMaterialMethods.Import,
            (session, parameters, cancellationToken) => ImportAsync(session, parameters, cancellationToken)
        );
    }

    private async Task<RemoteMaterial> ImportAsync(
        RemoteSession session,
        RemoteImportMaterialParams parameters,
        CancellationToken cancellationToken
    )
    {
        string accountId = accountOf(session);
        string projectFile = await catalog.GetFileAsync(parameters.ProjectId, cancellationToken).ConfigureAwait(false);
        string projectDirectory = Path.GetDirectoryName(Path.GetFullPath(projectFile))
            ?? throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The project file has no directory.");
        string directory = Path.Combine(projectDirectory, "resources", "materials");
        string key = $"{Path.GetFullPath(projectFile)}\0{parameters.FileId}\0{accountId}";
        lock (s_importGate)
        {
            if (_imported.TryGetValue(key, out RemoteMaterial? existing) && File.Exists(existing.Path))
            {
                EnsureCachedMaterial(projectDirectory, directory, existing.Path);
                return existing;
            }
        }
        if (!received.TryGetReceived(parameters.FileId, accountId, out RemoteFileReceived file))
            throw new RemoteRpcException(
                RemoteErrorCodes.InvalidParams,
                "The uploaded file is not available any more. Send it again."
            );
        if (!File.Exists(file.Path))
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The uploaded file is missing.");
        string name = SafeFileName(string.IsNullOrWhiteSpace(parameters.Name) ? file.Name : parameters.Name);
        return await Task.Run(
                () =>
                {
                    lock (s_importGate)
                    {
                        if (_imported.TryGetValue(key, out RemoteMaterial? existing) && File.Exists(existing.Path))
                        {
                            EnsureCachedMaterial(projectDirectory, directory, existing.Path);
                            return existing;
                        }
                        EnsureSafeDirectory(projectDirectory, directory);
                        Directory.CreateDirectory(directory);
                        cancellationToken.ThrowIfCancellationRequested();
                        string chosen = UniqueDestination(directory, name);
                        EnsureSafeDirectory(projectDirectory, chosen);
                        File.Copy(file.Path, chosen, overwrite: false);
                        if (cancellationToken.IsCancellationRequested)
                        {
                            File.Delete(chosen);
                            cancellationToken.ThrowIfCancellationRequested();
                        }
                        string finalName = Path.GetFileName(chosen);
                        var material = new RemoteMaterial(
                            finalName,
                            Path.GetFileNameWithoutExtension(finalName),
                            file.MediaType,
                            chosen,
                            MediaFileMatcher.IsImage(finalName)
                        );
                        _imported[key] = material;
                        return material;
                    }
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private static void EnsureSafeDirectory(string projectDirectory, string path)
    {
        string root = Path.GetFullPath(projectDirectory);
        string full = Path.GetFullPath(path);
        string relative = Path.GetRelativePath(root, full);
        if (
            Path.IsPathRooted(relative)
            || relative == ".."
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
        )
            throw new RemoteRpcException(
                RemoteErrorCodes.InvalidParams,
                "The project's materials folder is outside the project."
            );
        string current = root;
        foreach (string component in relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, component);
            if (
                ProjectAssetPaths.GetAttributes(current) is { } attributes
                && attributes.HasFlag(FileAttributes.ReparsePoint)
            )
                throw new RemoteRpcException(
                    RemoteErrorCodes.InvalidParams,
                    "The project's materials folder cannot pass through a link."
                );
        }
    }

    private static void EnsureCachedMaterial(string projectDirectory, string directory, string path)
    {
        EnsureSafeDirectory(projectDirectory, directory);
        EnsureSafeDirectory(projectDirectory, path);
        string relative = Path.GetRelativePath(directory, Path.GetFullPath(path));
        if (
            Path.IsPathRooted(relative)
            || relative == ".."
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
        )
            throw new RemoteRpcException(
                RemoteErrorCodes.InvalidParams,
                "The cached material is outside the project's materials folder."
            );
    }

    private static string SafeFileName(string name)
    {
        string fileName = Path.GetFileName(name);
        char[] invalid = Path.GetInvalidFileNameChars();
        string sanitized = new string(
            fileName.Where(character => !char.IsControl(character) && !invalid.Contains(character)).ToArray()
        )
            .Trim()
            .TrimEnd('.');
        if (sanitized.Length == 0)
            return "material";
        string extension = Path.GetExtension(sanitized);
        string stem = extension.Length == 0 ? sanitized : Path.GetFileNameWithoutExtension(sanitized);
        if (stem.Length == 0)
            stem = "material";
        return ComposeFileName(stem, extension, string.Empty);
    }

    private static string UniqueDestination(string directory, string name)
    {
        string extension = Path.GetExtension(name);
        string stem = extension.Length == 0 ? name : Path.GetFileNameWithoutExtension(name);
        string candidate = Path.Combine(directory, ComposeFileName(stem, extension, string.Empty));
        if (!File.Exists(candidate) && !Directory.Exists(candidate))
            return candidate;
        for (int number = 2; ; number++)
        {
            candidate = Path.Combine(directory, ComposeFileName(stem, extension, $"-{number}"));
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
                return candidate;
        }
    }

    private static string ComposeFileName(string stem, string extension, string suffix)
    {
        const int maxBytes = 255;
        int suffixBytes = Encoding.UTF8.GetByteCount(suffix);
        int extensionBytes = Encoding.UTF8.GetByteCount(extension);
        int maxExtensionBytes = Math.Max(0, maxBytes - suffixBytes - 1);
        if (extensionBytes > maxExtensionBytes)
        {
            extension = TruncateUtf8(extension, maxExtensionBytes);
            extensionBytes = Encoding.UTF8.GetByteCount(extension);
        }
        int stemBytes = Math.Max(1, maxBytes - suffixBytes - extensionBytes);
        string boundedStem = TruncateUtf8(stem, stemBytes);
        if (boundedStem.Length == 0)
            boundedStem = TruncateUtf8("material", stemBytes);
        return boundedStem + suffix + extension;
    }

    private static string TruncateUtf8(string value, int maxBytes)
    {
        var builder = new StringBuilder();
        int used = 0;
        foreach (Rune rune in value.EnumerateRunes())
        {
            int length = rune.Utf8SequenceLength;
            if (used + length > maxBytes)
                break;
            builder.Append(rune.ToString());
            used += length;
        }
        return builder.ToString();
    }
}
