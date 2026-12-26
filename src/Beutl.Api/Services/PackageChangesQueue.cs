using System.Reactive.Subjects;
using System.Text.Json;
using Beutl.Configuration;
using Beutl.Logging;
using Beutl.Reactive;
using Microsoft.Extensions.Logging;
using NuGet.Packaging.Core;
using NuGet.Versioning;

namespace Beutl.Api.Services;

// Saved on every change so that a crash keeps the queue; PackageTools.UI reads the file after Beutl exits.
// Another Beutl instance on the home, and PackageTools.UI while one is still open, have a queue on the same file. So a
// save makes its one change to the file as it is by then (#5235), and takes none of the other's changes into this
// queue.
public class PackageChangesQueue : IBeutlApiResource
{
    // A change of the queue as a save makes it to the changes the file holds. True when it changed them.
    private delegate bool FileChange(HashSet<PackageIdentity> installs, HashSet<PackageIdentity> uninstalls);

    private readonly ILogger _logger = Log.CreateLogger<PackageChangesQueue>();
    private readonly Lock _gate = new();
    private readonly string _path;
    private readonly HashSet<PackageIdentity> _installs = [];
    private readonly HashSet<PackageIdentity> _uninstalls = [];
    private bool _saveFailed;

    private readonly Subject<(PackageIdentity Package, EventType Type)> _subject = new();

    public PackageChangesQueue()
        : this(Path.Combine(Helper.AppRoot, "packageChanges.json")) { }

    internal PackageChangesQueue(string path)
    {
        _path = path;
        Restore();
    }

    public enum EventType
    {
        None,
        Install,
        Uninstall,
    }

    public IEnumerable<PackageIdentity> GetInstalls()
    {
        lock (_gate)
        {
            return [.. _installs];
        }
    }

    public IEnumerable<PackageIdentity> GetUninstalls()
    {
        lock (_gate)
        {
            return [.. _uninstalls];
        }
    }

    internal (PackageIdentity[] Installs, PackageIdentity[] Uninstalls) GetProfileChanges()
    {
        lock (_gate)
        {
            if (_saveFailed)
                return ([.. _installs], [.. _uninstalls]);
            var saved = new PackageChangesQueue(_path);
            return ([.. saved._installs], [.. saved._uninstalls]);
        }
    }

    public IObservable<EventType> GetObservable(string name)
    {
        return new _Observable(this, name);
    }

    // Whether an automatic update to version can go ahead with what the user queued for the package. A queued update asks
    // for the same. An uninstall, a downgrade and an update to a newer version do not.
    internal bool AllowsUpdate(PackageIdentity installed, NuGetVersion version)
    {
        bool IsSamePackage(PackageIdentity item) => StringComparer.OrdinalIgnoreCase.Equals(item.Id, installed.Id);
        lock (_gate)
        {
            return !_uninstalls.Any(IsSamePackage)
                && _installs
                    .Where(IsSamePackage)
                    .All(item => item.HasVersion && item.Version >= installed.Version && item.Version <= version);
        }
    }

    public void UninstallQueue(PackageIdentity packageIdentity)
    {
        lock (_gate)
        {
            _installs.Remove(packageIdentity);
            _uninstalls.Add(packageIdentity);
            Save((installs, uninstalls) => installs.Remove(packageIdentity) | uninstalls.Add(packageIdentity));
        }
        _subject.OnNext((packageIdentity, EventType.Uninstall));
    }

    public void InstallQueue(PackageIdentity packageIdentity)
    {
        lock (_gate)
        {
            _uninstalls.Remove(packageIdentity);
            _installs.Add(packageIdentity);
            Save((installs, uninstalls) => uninstalls.Remove(packageIdentity) | installs.Add(packageIdentity));
        }
        _subject.OnNext((packageIdentity, EventType.Install));
    }

    public void Cancel(string name)
    {
        PackageIdentity[] cancels;
        lock (_gate)
        {
            cancels =
            [
                .. _uninstalls.Concat(_installs).Where(item => StringComparer.OrdinalIgnoreCase.Equals(item.Id, name)),
            ];
            _uninstalls.ExceptWith(cancels);
            _installs.ExceptWith(cancels);

            // Every change of the package is canceled, also one that only the other instance queued.
            Predicate<PackageIdentity> canceled = item => StringComparer.OrdinalIgnoreCase.Equals(item.Id, name);
            FileChange change = (installs, uninstalls) =>
                installs.RemoveWhere(canceled) + uninstalls.RemoveWhere(canceled) > 0;
            if (cancels.Length > 0)
                Save(change);
            else
                SaveToFileOnly(change);
        }

        foreach (PackageIdentity item in cancels)
        {
            _subject.OnNext((item, EventType.None));
        }
    }

    // PackageTools.UI removes a change once it has run it, whatever the result. An entry without a version matches any.
    internal void Remove(PackageIdentity packageIdentity, EventType type)
    {
        HashSet<PackageIdentity> changes = type == EventType.Uninstall ? _uninstalls : _installs;
        Predicate<PackageIdentity> ran = item =>
            item.HasVersion
                ? item.Equals(packageIdentity)
                : StringComparer.OrdinalIgnoreCase.Equals(item.Id, packageIdentity.Id);
        FileChange change = (installs, uninstalls) =>
            (type == EventType.Uninstall ? uninstalls : installs).RemoveWhere(ran) > 0;
        EventType state;
        lock (_gate)
        {
            if (changes.RemoveWhere(ran) == 0)
            {
                // The change may be one that only another instance queued.
                SaveToFileOnly(change);
                return;
            }

            Save(change);
            state = GetState_NoLock(packageIdentity.Id);
        }
        _subject.OnNext((packageIdentity, state));
    }

    // The changes go on PackageTools.UI's command line too when the last save failed, as the file lacks them then.
    internal List<string> GetUnsavedArguments()
    {
        var arguments = new List<string>();
        lock (_gate)
        {
            if (_saveFailed)
            {
                AddArguments(arguments, "--installs", _installs);
                AddArguments(arguments, "--uninstalls", _uninstalls);
            }
        }

        return arguments;
    }

    internal static string ToArgument(PackageIdentity package) =>
        package.HasVersion ? $"{package.Id}/{package.Version}" : package.Id;

    private static void AddArguments(List<string> arguments, string option, HashSet<PackageIdentity> changes)
    {
        if (changes.Count > 0)
        {
            arguments.Add(option);
            arguments.AddRange(changes.Select(ToArgument));
        }
    }

    private EventType GetState_NoLock(string name)
    {
        if (_installs.Any(x => StringComparer.OrdinalIgnoreCase.Equals(x.Id, name)))
            return EventType.Install;

        return _uninstalls.Any(x => StringComparer.OrdinalIgnoreCase.Equals(x.Id, name))
            ? EventType.Uninstall
            : EventType.None;
    }

    // Saves a change that was made to this queue. It is made again here, to the changes the file holds by then.
    private void Save(FileChange change)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);

            // Held from the read of the file to its replacement, so that another queue's save cannot fall between
            // the two and be lost.
            using FileStream? fileLock = ConfigurationFileLock.TryAcquire(_path);

            // After a save that failed the file lacks more than this change, so the whole queue is written:
            // GetUnsavedArguments gives nothing once a save succeeded.
            if (!_saveFailed && ReadCurrent() is var (installs, uninstalls))
            {
                change(installs, uninstalls);
                Write(installs, uninstalls);
            }
            else
            {
                Write(_installs, _uninstalls);
            }

            _saveFailed = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Unable to save the package changes to {Path}.", _path);
            _saveFailed = true;
        }
    }

    // Makes in the file a change that changed nothing in this queue. Whether this queue's own changes are saved is
    // as it was, so _saveFailed stays.
    private void SaveToFileOnly(FileChange change)
    {
        if (!File.Exists(_path))
            return;

        try
        {
            using FileStream? fileLock = ConfigurationFileLock.TryAcquire(_path);
            if (ReadCurrent() is var (installs, uninstalls) && change(installs, uninstalls))
                Write(installs, uninstalls);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Unable to save the package changes to {Path}.", _path);
        }
    }

    private void Write(HashSet<PackageIdentity> installs, HashSet<PackageIdentity> uninstalls)
    {
        // A set that had a change removed does not list its changes in the order they were queued, and the file
        // lists them in the order of the set that wrote it. Where the file's changes are this queue's, they are
        // written in this queue's order, as they are when no other queue writes the file.
        if (installs.SetEquals(_installs) && uninstalls.SetEquals(_uninstalls))
            (installs, uninstalls) = (_installs, _uninstalls);

        var changes = new S_Changes([.. installs.Select(S_Package.From)], [.. uninstalls.Select(S_Package.From)]);
        JsonSerializer.SerializeToNode(changes)!.JsonSave(_path);
    }

    // A missing, unreadable or unexpected file reads as an empty queue.
    private void Restore()
    {
        if (!File.Exists(_path))
            return;

        try
        {
            if (Read(_path) is var (installs, uninstalls))
            {
                _installs.UnionWith(installs);
                _uninstalls.UnionWith(uninstalls);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to read the package changes from {Path}.", _path);
        }
    }

    // The changes the file holds now, for a save to change. Null when there is no file or it cannot be read, which
    // a queue that starts reads as empty, and the save then writes this queue's changes.
    private (HashSet<PackageIdentity> Installs, HashSet<PackageIdentity> Uninstalls)? ReadCurrent()
    {
        try
        {
            return File.Exists(_path) ? Read(_path) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    // Null for a file that holds no changes object.
    private static (HashSet<PackageIdentity> Installs, HashSet<PackageIdentity> Uninstalls)? Read(string path)
    {
        using FileStream stream = File.OpenRead(path);
        if (JsonSerializer.Deserialize<S_Changes>(stream) is not { } changes)
            return null;

        return (
            [.. changes.Installs.Select(package => package.ToIdentity())],
            [.. changes.Uninstalls.Select(package => package.ToIdentity())]
        );
    }

    // Serializable
    private sealed record S_Changes(S_Package[] Installs, S_Package[] Uninstalls);

    private sealed record S_Package(string Name, string? Version)
    {
        public static S_Package From(PackageIdentity package) =>
            new(package.Id, package.HasVersion ? package.Version.ToFullString() : null);

        public PackageIdentity ToIdentity() => new(Name, Version is null ? null : NuGetVersion.Parse(Version));
    }

    private sealed class _Observable : LightweightObservableBase<EventType>
    {
        private readonly PackageChangesQueue _queue;
        private readonly string _name;
        private IDisposable? _disposable;

        public _Observable(PackageChangesQueue queue, string name)
        {
            _queue = queue;
            _name = name;
        }

        protected override void Subscribed(IObserver<EventType> observer, bool first)
        {
            EventType state;
            lock (_queue._gate)
            {
                state = _queue.GetState_NoLock(_name);
            }
            observer.OnNext(state);
        }

        protected override void Deinitialize()
        {
            _disposable?.Dispose();
            _disposable = null;
        }

        protected override void Initialize()
        {
            _disposable = _queue._subject.Subscribe(OnReceived);
        }

        private void OnReceived((PackageIdentity Package, EventType Type) obj)
        {
            if (StringComparer.OrdinalIgnoreCase.Equals(obj.Package.Id, _name))
            {
                PublishNext(obj.Type);
            }
        }
    }
}
