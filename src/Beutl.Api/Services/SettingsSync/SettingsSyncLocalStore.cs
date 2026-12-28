using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Api.Services.SettingsSync;

// The files settings sync keeps in a home, in the folder sync/<server>/. Every Beutl process on the home shares them.
internal sealed class SettingsSyncLocalStore
{
    private const string StateFileName = "state.json";
    private const string OutboxFileName = "outbox.json";
    private const string EnvironmentFileName = "environment.json";
    private const string SuggestedPackagesFileName = "suggestedPackages.json";
    private const string DocumentsFolderName = "documents";

    private static readonly JsonSerializerOptions s_options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly ILogger _logger = Log.CreateLogger<SettingsSyncLocalStore>();

    public SettingsSyncLocalStore(string homeDirectory, string serverKey)
    {
        HomeDirectory = homeDirectory;
        FolderPath = Path.Combine(HomeLayout.GetPath(homeDirectory, HomeLayout.Sync), serverKey);
    }

    public string HomeDirectory { get; }

    public string FolderPath { get; }

    // Called before each read of a file, with its path under the folder. Tests count the reads an operation makes.
    internal Action<string>? BeforeRead { get; set; }

    // Held for a whole cycle, the network included, so that the processes on one home take turns.
    public Task<FileStream> AcquireSyncLockAsync(CancellationToken cancellationToken)
    {
        EnsureFolder();
        return PackageFileLock.AcquireAsync(Path.Combine(FolderPath, "sync.lock"), cancellationToken);
    }

    // Held only while the small files are read and written. The UI thread takes it to record an edit, so it is never held
    // across the network or a UI dispatch, and a cycle that holds sync.lock does not keep an edit waiting.
    public T Locked<T>(Func<T> action)
    {
        EnsureFolder();
        using FileStream _ = PackageFileLock.Acquire(Path.Combine(FolderPath, "state.lock"));
        return action();
    }

    public void Locked(Action action)
        => Locked(() =>
        {
            action();
            return true;
        });

    // The callers below hold the state lock.

    public SettingsSyncStateFile ReadState() => Read<SettingsSyncStateFile>(StateFileName) ?? new();

    public void WriteState(SettingsSyncStateFile state) => Write(StateFileName, state);

    public SettingsSyncOutboxFile ReadOutbox() => Read<SettingsSyncOutboxFile>(OutboxFileName) ?? new();

    public void WriteOutbox(SettingsSyncOutboxFile outbox) => Write(OutboxFileName, outbox);

    public SettingsSyncEnvironmentFile? ReadEnvironment() => Read<SettingsSyncEnvironmentFile>(EnvironmentFileName);

    public void WriteEnvironment(SettingsSyncEnvironmentFile environment) => Write(EnvironmentFileName, environment);

    // Beside state.json and not in it, so that turning sync off, which starts the state over, keeps it.
    public SettingsSyncSuggestedPackagesFile ReadSuggestedPackages()
        => Read<SettingsSyncSuggestedPackagesFile>(SuggestedPackagesFileName) ?? new();

    public void WriteSuggestedPackages(SettingsSyncSuggestedPackagesFile packages)
        => Write(SuggestedPackagesFileName, packages);

    public SettingsSyncCachedDocument? ReadDocument(string name)
        => Read<SettingsSyncCachedDocument>(Path.Combine(DocumentsFolderName, name + ".json"));

    public void WriteDocument(string name, long revision, JsonObject content)
        => Write(Path.Combine(DocumentsFolderName, name + ".json"),
            new SettingsSyncCachedDocument { Revision = revision, Content = content });

    public void DeleteDocuments()
    {
        string folder = Path.Combine(FolderPath, DocumentsFolderName);
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
    }

    // A file that cannot be read counts as missing: the state as sync being off, the outbox as empty.
    private T? Read<T>(string relativePath)
        where T : class
    {
        BeforeRead?.Invoke(relativePath);
        string path = Path.Combine(FolderPath, relativePath);
        if (!File.Exists(path))
            return null;

        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllBytes(path), s_options);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Could not read the settings sync file {File}; it counts as missing.", path);
            return null;
        }
    }

    // Atomic and private to the user: the files name the account and hold settings values.
    private void Write<T>(string relativePath, T value)
    {
        string path = Path.Combine(FolderPath, relativePath);
        string directory = Path.GetDirectoryName(path)!;
        if (!Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
            PrivateDurableFile.RestrictDirectory(directory);
        }

        string temporary = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            PrivateDurableFile.WritePrivateBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(value, s_options));
            PrivateDurableFile.AtomicReplace(temporary, path, overwrite: true, $"Could not replace {path}.");
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    private void EnsureFolder()
    {
        if (Directory.Exists(FolderPath))
            return;

        Directory.CreateDirectory(FolderPath);
        PrivateDurableFile.RestrictDirectory(FolderPath);
    }
}
