using System.Text;
using Beutl.Editor.Services;
using Beutl.RemoteControl;

namespace Beutl.Services;

// Importing a file a phone uploaded into a project's resources as a material (#48).
internal sealed class RemoteMaterials(
    RemoteProjectCatalog catalog,
    IRemoteReceivedFiles received,
    Func<RemoteSession, string> accountOf)
{
    private static readonly object s_importGate = new();
    private readonly Dictionary<string, RemoteMaterial> _imported = new(StringComparer.Ordinal);

    public void Register(RemoteMethods methods)
    {
        const string capability = RemoteMaterialMethods.Capability;
        methods.Add<RemoteImportMaterialParams, RemoteMaterial>(capability, RemoteMaterialMethods.Import,
            (session, parameters, cancellationToken) => ImportAsync(session, parameters, cancellationToken));
    }

    private async Task<RemoteMaterial> ImportAsync(RemoteSession session, RemoteImportMaterialParams parameters,
        CancellationToken cancellationToken)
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
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams,
                "The uploaded file is not available any more. Send it again.");
        if (!File.Exists(file.Path))
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The uploaded file is missing.");
        string name = SafeFileName(string.IsNullOrWhiteSpace(parameters.Name) ? file.Name : parameters.Name);
        return await Task.Run(() =>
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
                var material = new RemoteMaterial(finalName, Path.GetFileNameWithoutExtension(finalName),
                    file.MediaType, chosen, MediaFileMatcher.IsImage(finalName));
                _imported[key] = material;
                return material;
            }
        }, cancellationToken)
            .ConfigureAwait(false);
    }

    private static void EnsureSafeDirectory(string projectDirectory, string path)
    {
        string root = Path.GetFullPath(projectDirectory);
        string full = Path.GetFullPath(path);
        if (RemoteFilePaths.IsOutside(root, full))
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams,
                "The project's materials folder is outside the project.");
        if (RemoteFilePaths.PassesThroughLink(root, full))
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams,
                "The project's materials folder cannot pass through a link.");
    }

    private static void EnsureCachedMaterial(string projectDirectory, string directory, string path)
    {
        EnsureSafeDirectory(projectDirectory, directory);
        EnsureSafeDirectory(projectDirectory, path);
        if (RemoteFilePaths.IsOutside(directory, Path.GetFullPath(path)))
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams,
                "The cached material is outside the project's materials folder.");
    }

    private static string SafeFileName(string name)
    {
        string sanitized = RemoteFilePaths.RemoveInvalidCharacters(Path.GetFileName(name), "material");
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
            extension = RemoteFilePaths.TruncateUtf8(extension, maxExtensionBytes);
            extensionBytes = Encoding.UTF8.GetByteCount(extension);
        }
        int stemBytes = Math.Max(1, maxBytes - suffixBytes - extensionBytes);
        string boundedStem = RemoteFilePaths.TruncateUtf8(stem, stemBytes);
        if (boundedStem.Length == 0)
            boundedStem = RemoteFilePaths.TruncateUtf8("material", stemBytes);
        return boundedStem + suffix + extension;
    }
}
