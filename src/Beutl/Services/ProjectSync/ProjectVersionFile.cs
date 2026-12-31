using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Beutl.Editor;
using Beutl.RemoteControl;
using Beutl.Serialization;

namespace Beutl.Services.ProjectSync;

// Versions of projects as they go from one computer to another, and as they are kept.
internal static class ProjectVersionFile
{
    public static Task<RemoteContent> WriteAsync(string path, RemoteComputerProjectVersion version, CancellationToken cancellationToken)
        => WriteAsync<RemoteComputerProjectVersion>(path, version, cancellationToken);

    private static async Task<RemoteContent> WriteAsync<T>(string path, T value, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                await using (var zip = new GZipStream(file, CompressionLevel.Fastest, leaveOpen: true))
                    await JsonSerializer.SerializeAsync(zip, value, RemoteJson.Options, cancellationToken).ConfigureAwait(false);
                file.Flush(flushToDisk: true);
            }

            RemoteContent content = await ComputerExports.ContentHashes.ComputeAsync(temporary, cancellationToken).ConfigureAwait(false);
            File.Move(temporary, path, overwrite: true);
            return content;
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    // Throws an InvalidDataException when the file is not a version that can be written into a folder.
    public static async Task<RemoteComputerProjectVersion> ReadAsync(string path, CancellationToken cancellationToken)
    {
        RemoteComputerProjectVersion? version;
        try
        {
            await using FileStream file = File.OpenRead(path);
            await using var zip = new GZipStream(file, CompressionMode.Decompress);
            version = await JsonSerializer.DeserializeAsync<RemoteComputerProjectVersion>(zip, RemoteJson.Options, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("This is not a version of a project.", ex);
        }

        if (version is null || HasNull(version.Documents) || HasNull(version.Files) || HasNull(version.Extras) || HasNull(version.Shared)
            || HasNull(version.Fonts) || HasNull(version.Sources) || version.Sources.Any(source => HasNull(source.Files)))
            throw new InvalidDataException("This is not a version of a project.");
        if (version.Documents is not [{ Path: RemoteComputerProjectVersion.ProjectPath }, ..])
            throw new InvalidDataException("A version begins with the project file.");
        // One that cannot be read would keep the project from being opened.
        if (!version.Documents.AsParallel().All(document => IsObject(document.Text))) throw new InvalidDataException("A document of the version cannot be read.");
        foreach (string file in version.Documents.Skip(1).Select(document => document.Path)
                     .Concat(version.Files.Select(file => file.Path))
                     .Concat(version.Extras.Select(file => file.Path)))
        {
            if (!IsPathInside(file)) throw new InvalidDataException($"The project has no place for \"{file}\".");
        }

        if (version.Documents.Skip(1).Any(document => Path.GetExtension(document.Path).ToLowerInvariant() is not (".scene" or ".belm" or ".json"))
            || version.Sources.Any(source => source.Files.Count == 0 || !IsId(source.Id))
            // What is written as a document is looked through for the files that it names, and nothing else becomes one.
            || version.Files.Concat(version.Extras).Concat(version.Shared).Concat(version.Sources.SelectMany(source => source.Files)).Select(file => file.Path)
                .Concat(version.Fonts.Select(font => font.Name)).Any(path => ProjectReader.IsDocument(ProjectWriter.MakePortable(path[(path.LastIndexOf('/') + 1)..])))
            // These get a name that this system allows.
            || version.Shared.Concat(version.Sources.SelectMany(source => source.Files)).Any(file => file.Path.Split('/').Any(part => part is "" or "." or ".."))
            || version.Files.Concat(version.Extras).Concat(version.Shared).Concat(version.Sources.SelectMany(source => source.Files)).Any(file => !file.Content.IsValid)
            || version.Fonts.Any(font => !font.Content.IsValid)
            || version.History is { } history && (history.Branches is null || history.Deleted is null || history.Computers is null || history.Computer is null))
            throw new InvalidDataException("The version of the project is not valid.");
        return version;
    }

    private static bool HasNull<T>(IReadOnlyList<T> items) => items.Any(item => item is null);

    private static bool IsObject(string text)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(text);
            return document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // The path stays in the folder that it is put into, on every system, and out of what Beutl and Git keep there.
    private static bool IsPathInside(string path) => !Path.IsPathRooted(path) && !ProjectReader.IsReserved(path) && ProjectReader.IsPortable(path);

    private static bool IsId(string id) => id.Length is > 0 and <= 64 && id.All(char.IsAsciiLetterOrDigit);

    // The same whatever files there are.
    public static string GetDocumentsHash(RemoteComputerProjectVersion version) => GetHash(version with { Files = [], Sources = [] });

    // Another file of the same kind, in one piece. See WriteAsync.
    public static Task<RemoteContent> WriteAsync(string path, RemoteComputerProjectThreads threads, CancellationToken cancellationToken)
        => WriteAsync<RemoteComputerProjectThreads>(path, threads, cancellationToken);

    public static async Task<RemoteComputerProjectThreads> ReadThreadsAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            await using FileStream file = File.OpenRead(path);
            await using var zip = new GZipStream(file, CompressionMode.Decompress);
            RemoteComputerProjectThreads? threads = await JsonSerializer.DeserializeAsync<RemoteComputerProjectThreads>(zip, RemoteJson.Options, cancellationToken).ConfigureAwait(false);
            return threads is { Threads: not null, Computers: not null } && threads.Threads.All(thread => thread is { Changes: not null, Hash: not null, Origin: not null, Owner: not null } && thread.Changes.ContainsKey(thread.Owner)
                && thread.Files?.All(sent => sent is { IsValid: true }) != false)
                ? threads : throw new InvalidDataException("These are no threads.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("These are no threads.", ex);
        }
    }

    // Of what makes up the project: its documents without what each computer writes into them by itself, and the files that they
    // name. Two copies that a user cannot tell apart have the same hash.
    public static string GetHash(RemoteComputerProjectVersion version)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (RemoteComputerProjectDocument document in version.Documents)
        {
            // It only helps to find files that have been moved, and is written when there is time for it.
            if (Path.GetFileName(document.Path) == ProjectSystem.MediaFingerprintFile.FileName) continue;

            byte[] text = Encoding.UTF8.GetBytes(document.Text);
            if (document.Path == RemoteComputerProjectVersion.ProjectPath) text = JsonStrings.ReplaceMember(text, FileFormat.AppVersionKey, "");
            Append(document.Path);
            hash.AppendData(SHA256.HashData(text));
        }

        foreach (RemoteComputerProjectFile file in version.Files) AppendFile(file);
        foreach (RemoteComputerProjectSource source in version.Sources)
        {
            Append(source.Id);
            foreach (RemoteComputerProjectFile file in source.Files) AppendFile(file);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());

        void AppendFile(RemoteComputerProjectFile file)
        {
            Append(file.Path);
            Append(file.Content.Sha256);
        }

        void Append(string text)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(text));
            hash.AppendData([0]);
        }
    }
}
