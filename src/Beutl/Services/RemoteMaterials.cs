using Beutl.Editor.Services;
using Beutl.RemoteControl;

namespace Beutl.Services;

// Importing a file a phone uploaded into a project's resources as a material (#48).
internal sealed class RemoteMaterials(RemoteProjectCatalog catalog, IRemoteReceivedFiles received)
{
    private static readonly object s_importGate = new();

    public void Register(RemoteMethods methods)
    {
        const string capability = RemoteMaterialMethods.Capability;
        methods.Add<RemoteImportMaterialParams, RemoteMaterial>(capability, RemoteMaterialMethods.Import,
            (_, parameters, cancellationToken) => ImportAsync(parameters, cancellationToken));
    }

    private async Task<RemoteMaterial> ImportAsync(RemoteImportMaterialParams parameters,
        CancellationToken cancellationToken)
    {
        if (!received.TryGetReceived(parameters.FileId, out RemoteFileReceived file))
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams,
                "The uploaded file is not available any more. Send it again.");
        if (!File.Exists(file.Path))
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The uploaded file is missing.");
        string projectFile = await catalog.GetFileAsync(parameters.ProjectId, cancellationToken).ConfigureAwait(false);
        string projectDirectory = Path.GetDirectoryName(Path.GetFullPath(projectFile))
            ?? throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The project file has no directory.");
        string name = SafeFileName(string.IsNullOrWhiteSpace(parameters.Name) ? file.Name : parameters.Name);
        string directory = Path.Combine(projectDirectory, "resources", "materials");
        Directory.CreateDirectory(directory);
        string destination = await Task.Run(() =>
        {
            lock (s_importGate)
            {
                string chosen = UniqueDestination(directory, name);
                File.Copy(file.Path, chosen, overwrite: false);
                return chosen;
            }
        }, cancellationToken)
            .ConfigureAwait(false);
        string finalName = Path.GetFileName(destination);
        return new RemoteMaterial(finalName, Path.GetFileNameWithoutExtension(finalName), file.MediaType,
            destination, MediaFileMatcher.IsImage(finalName));
    }

    private static string SafeFileName(string name)
    {
        string fileName = Path.GetFileName(name);
        char[] invalid = Path.GetInvalidFileNameChars();
        string sanitized = new string(fileName.Where(character =>
            !char.IsControl(character) && !invalid.Contains(character)).ToArray()).Trim().TrimEnd('.');
        return sanitized.Length == 0 ? "material" : sanitized;
    }

    private static string UniqueDestination(string directory, string name)
    {
        string candidate = Path.Combine(directory, name);
        if (!File.Exists(candidate))
            return candidate;
        string stem = Path.GetFileNameWithoutExtension(name);
        string extension = Path.GetExtension(name);
        for (int number = 2; ; number++)
        {
            candidate = Path.Combine(directory, $"{stem}-{number}{extension}");
            if (!File.Exists(candidate))
                return candidate;
        }
    }
}
