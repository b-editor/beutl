using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Graphics.Rendering;
using Beutl.Helpers;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Models;

// Which picture of a frame it is, and how its pixels are stored.
internal readonly record struct StoredFrameName(ulong Version, int Frame, int Width, int Height, CacheFormat Format);

// Rendered frames on the disk, one file for each, for the scenes of every project. All of them share one limit, and those that
// were used least recently go first. A file that cannot be read or written costs only its frame. Used from any thread.
internal sealed class FrameStore : IDisposable
{
    internal const string StateFileName = "state.json";
    private const string Extension = ".frame";
    // Of a file that is not complete.
    private const string TemporaryExtension = ".tmp";
    // "BTLF"
    private const uint Magic = 0x464C5442;
    private const byte FormatVersion = 2;
    // Once the limit is reached this much goes at once, so that not every frame that comes looks for one that goes.
    private const double KeptShare = 0.95;
    private static readonly TimeSpan s_disposeTimeout = TimeSpan.FromSeconds(3);
    // How exactly the files tell when they were used last.
    private static readonly TimeSpan s_usePrecision = TimeSpan.FromHours(1);

    private readonly ILogger _logger = Log.CreateLogger<FrameStore>();
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Dictionary<StoredFrameName, Entry>> _folders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MeasuredRange> _ranges = new(StringComparer.Ordinal);
    private HashSet<string>? _clearedWhileLoading;
    private readonly BlockingCollection<Action> _work = [];
    private readonly Task _worker;
    private readonly CompositeDisposable _subscriptions = [];
    private readonly Func<string, long> _getFreeBytes;
    private string _root;
    private long _limit;
    private long _total;
    private int _generation;
    private long _pendingBytes;
    private bool _hasReportedFailure;
    // Told by the worker, as a disk can take long to answer.
    private volatile bool _hasFreeSpace;
    private volatile bool _isDisposed;

    // getFreeBytes tells how much room the disk of a folder has.
    public FrameStore(IObservable<string> root, IObservable<long> limit, Func<string, long>? getFreeBytes = null)
    {
        _getFreeBytes = getFreeBytes ?? GetFreeBytes;
        _root = string.Empty;
        _worker = Task.Factory.StartNew(Work, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        _subscriptions.Add(limit.Subscribe(SetLimit));
        _subscriptions.Add(root.Subscribe(SetRoot));
    }

    // While the disk has less room than this, nothing is written.
    internal long MinFreeBytes { get; init; } = 10L * 1024 * 1024 * 1024;

    // With more than this on the way, whoever renders further frames waits.
    internal long MaxPendingBytes { get; init; } = 256L * 1024 * 1024;

    // Once the frames that were there before are known, and after some have gone to make room.
    public event Action? Changed;

    public bool IsEnabled
    {
        get
        {
            lock (_lock)
                return _limit > 0 && !_isDisposed;
        }
    }

    // Another one once everything that there was has gone, as with another folder.
    public int Generation
    {
        get
        {
            lock (_lock)
                return _generation;
        }
    }

    public long TotalBytes
    {
        get
        {
            lock (_lock)
                return _total;
        }
    }

    // What waits to be written, which the memory still holds.
    public long PendingBytes => Interlocked.Read(ref _pendingBytes);

    public bool Contains(string folder, in StoredFrameName name)
    {
        lock (_lock)
            return _folders.TryGetValue(folder, out Dictionary<StoredFrameName, Entry>? frames) && frames.ContainsKey(name);
    }

    public void ForEach(string folder, Action<StoredFrameName, long> action)
    {
        lock (_lock)
        {
            if (!_folders.TryGetValue(folder, out Dictionary<StoredFrameName, Entry>? frames)) return;
            foreach ((StoredFrameName name, Entry entry) in frames)
                action(name, entry.Bytes);
        }
    }

    // Whether frames of so many bytes fit once those that were used less recently have gone.
    public bool HasRoomFor(long bytes)
    {
        lock (_lock)
        {
            if (_isDisposed || bytes > _limit) return false;
        }

        if (_hasFreeSpace) return true;

        // For the next time.
        Post(() => HasFreeSpace(CurrentRoot()));
        return false;
    }

    // One running total per folder. A render advances the end of its range by one frame at
    // a time. Writes and evictions behind it adjust that same total under the store lock.
    internal long Measure(string folder, FrameVersions versions, SceneFrames.Shape shape, int start, int end)
    {
        lock (_lock)
        {
            if (!_folders.TryGetValue(folder, out var frames)) return 0;
            if (!_ranges.TryGetValue(folder, out var range) || range.Versions != versions || range.Shape != shape
                || range.Start != start || end < range.End || (long)end - range.End > frames.Count)
            {
                _ranges[folder] = range = new MeasuredRange(versions, shape, start, end);
                foreach ((StoredFrameName name, Entry entry) in frames) range.Adjust(name, entry.Bytes);
            }
            else
            {
                for (int frame = range.End; frame < end; frame++)
                {
                    var name = new StoredFrameName(versions[frame], frame, shape.Width, shape.Height, shape.Format);
                    if (frames.TryGetValue(name, out Entry? entry)) range.Bytes += entry.Bytes;
                }
                range.End = end;
            }
            return range.Bytes;
        }
    }

    private sealed class MeasuredRange(FrameVersions versions, SceneFrames.Shape shape, int start, int end)
    {
        public FrameVersions Versions { get; } = versions;
        public SceneFrames.Shape Shape { get; } = shape;
        public int Start { get; } = start;
        public int End { get; set; } = end;
        public long Bytes { get; set; }

        public void Adjust(StoredFrameName name, long delta)
        {
            if (Start <= name.Frame && name.Frame < End && Versions[name.Frame] == name.Version
                && name.Width == Shape.Width && name.Height == Shape.Height && name.Format == Shape.Format)
                Bytes += delta;
        }
    }

    private void AdjustBytes(string folder, StoredFrameName name, long delta)
    {
        _total += delta;
        if (_ranges.TryGetValue(folder, out var range)) range.Adjust(name, delta);
    }

    // Takes a reference of its own. Returns before the frame is written, and from then on it can be read.
    public bool Write(string folder, in StoredFrameName name, CachePayload payload, PreviewRenderDiagnostics diagnostics)
    {
        Entry entry;
        lock (_lock)
        {
            if (_limit <= 0 || _isDisposed) return false;
            Dictionary<StoredFrameName, Entry> frames = GetFolderUnderLock(folder);
            if (frames.ContainsKey(name)) return true;
            if (!payload.TryAddRef()) return false;

            entry = new Entry { Payload = payload, Diagnostics = diagnostics, LastUse = DateTime.UtcNow, ToldUse = DateTime.UtcNow };
            frames.Add(name, entry);
        }

        Interlocked.Add(ref _pendingBytes, payload.DataLength);
        StoredFrameName written = name;
        if (Post(() => WriteFile(folder, written, entry))) return true;

        Forget(folder, written, entry);
        payload.Release();
        return false;
    }

    // The caller releases the payload.
    public bool TryRead(string folder, in StoredFrameName name, [NotNullWhen(true)] out CachePayload? payload, out PreviewRenderDiagnostics diagnostics)
    {
        payload = null;
        diagnostics = default;
        Entry? entry;
        string path;
        bool isUseTold;
        lock (_lock)
        {
            if (!_folders.TryGetValue(folder, out Dictionary<StoredFrameName, Entry>? frames) || !frames.TryGetValue(name, out entry))
                return false;

            DateTime now = DateTime.UtcNow;
            isUseTold = now - entry.ToldUse < s_usePrecision;
            entry.LastUse = now;
            if (!isUseTold) entry.ToldUse = now;
            if (entry.Payload is { } pending && pending.TryAddRef())
            {
                (payload, diagnostics) = (pending, entry.Diagnostics);
                return true;
            }

            path = GetPath(_root, folder, name);
        }

        try
        {
            (payload, diagnostics) = ReadFile(path, name);
            if (!isUseTold) Post(() => TellUse(path));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // Another Beutl may have made room meanwhile.
            _logger.LogDebug(ex, "Could not read a stored frame.");
            Forget(folder, name, entry);
            Post(() => DeleteFile(path));
            return false;
        }
    }

    public void Delete(string folder, Func<StoredFrameName, bool>? which = null)
    {
        lock (_lock)
        {
            if (which is null)
            {
                _ranges.Remove(folder);
                _clearedWhileLoading?.Add(folder);
                string state = Path.Combine(_root, folder, StateFileName);
                Post(() => DeleteFile(state));
            }
            if (!_folders.TryGetValue(folder, out Dictionary<StoredFrameName, Entry>? frames)) return;

            foreach (StoredFrameName name in which is null ? [.. frames.Keys] : frames.Keys.Where(which).ToArray())
                RemoveUnderLock(folder, frames, name);
        }
    }

    // The state that a scene leaves beside its frames.
    public string? ReadState(string folder)
    {
        string root;
        lock (_lock) root = _root;
        try
        {
            string path = Path.Combine(root, folder, StateFileName);
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not read the state of the stored frames.");
            return null;
        }
    }

    public void WriteState(string folder, string state) => Post(() =>
    {
        string root;
        lock (_lock)
        {
            if (_limit <= 0) return;
            root = _root;
        }

        try
        {
            string directory = CreateFolder(root, folder);
            string path = Path.Combine(directory, StateFileName), temporary = path + TemporaryExtension;
            File.WriteAllText(temporary, state);
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ReportFailure(ex);
        }
    });

    // Once all that was asked for so far is on the disk.
    public Task FlushAsync()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Post(done.SetResult)) done.SetResult();
        return done.Task;
    }

    // What is not written after a while is rendered again the next time.
    public void Dispose()
    {
        if (_isDisposed) return;

        _subscriptions.Dispose();
        _work.CompleteAdding();
        bool isDone = _worker.Wait(s_disposeTimeout);
        _isDisposed = true;
        if (!isDone) _logger.LogInformation("Left {Count} frames unwritten.", _work.Count);
    }

    private void SetLimit(long limit)
    {
        lock (_lock)
        {
            _limit = Math.Max(0, limit);
            if (_limit > 0)
                EnforceUnderLock();
            else
                RemoveAllUnderLock();
        }

        // The states of the scenes go with the frames.
        if (limit <= 0) Post(() => DeleteFiles(CurrentRoot()));
        Changed?.Invoke();
    }

    // The frames in the former folder go, as nothing would find them any more.
    private void SetRoot(string root)
    {
        string former;
        lock (_lock)
        {
            if (string.Equals(_root, root, StringComparison.Ordinal)) return;
            former = _root;
            RemoveAllUnderLock();
            _root = root;
            _clearedWhileLoading = new(StringComparer.Ordinal);
        }

        Post(() =>
        {
            if (former.Length > 0) DeleteFiles(former);
            Load(root);
        });
    }

    private string CurrentRoot()
    {
        lock (_lock)
            return _root;
    }

    private void Load(string root)
    {
        var found = new List<(string Folder, StoredFrameName Name, long Bytes, DateTime LastUse)>();
        try
        {
            foreach (string directory in EnumerateFolders(root))
            {
                string folder = Path.GetFileName(directory);
                foreach (FileInfo file in new DirectoryInfo(directory).EnumerateFiles())
                {
                    if (TryParseName(file.Name, out StoredFrameName name))
                        found.Add((folder, name, file.Length, file.LastWriteTimeUtc));
                    else if (file.Name.EndsWith(TemporaryExtension, StringComparison.Ordinal) && IsOwnFile(file.Name)
                        && DateTime.UtcNow - file.LastWriteTimeUtc > s_usePrecision)
                        DeleteFile(file.FullName);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not list the stored frames.");
        }

        HasFreeSpace(root);
        var discarded = new List<string>();
        lock (_lock)
        {
            if (!string.Equals(_root, root, StringComparison.Ordinal)) return;
            foreach ((string folder, StoredFrameName name, long bytes, DateTime lastUse) in found)
            {
                if (_clearedWhileLoading?.Contains(folder) == true)
                {
                    discarded.Add(GetPath(root, folder, name));
                    continue;
                }
                if (GetFolderUnderLock(folder).TryAdd(name, new Entry { Bytes = bytes, LastUse = lastUse, ToldUse = lastUse }))
                    AdjustBytes(folder, name, bytes);
            }

            _clearedWhileLoading = null;
            EnforceUnderLock();
        }

        // Finish the old files before any queued writes can reuse their names.
        foreach (string path in discarded) DeleteFile(path);
        Changed?.Invoke();
    }

    private void Work()
    {
        foreach (Action action in _work.GetConsumingEnumerable())
        {
            if (_isDisposed) return;

            try
            {
                action();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "An exception occurred in the store of the rendered frames.");
            }
        }
    }

    private bool Post(Action action)
    {
        try
        {
            _work.Add(action);
            return true;
        }
        catch (InvalidOperationException)
        {
            // Beutl is closing.
            return false;
        }
    }

    private void WriteFile(string folder, StoredFrameName name, Entry entry)
    {
        CachePayload payload = entry.Payload!;
        string root;
        bool isWanted;
        lock (_lock)
        {
            root = _root;
            isWanted = IsCurrentUnderLock(folder, name, entry);
        }

        bool isWritten = false;
        if (isWanted && HasFreeSpace(root))
        {
            string path = GetPath(root, folder, name), temporary = path + TemporaryExtension;
            try
            {
                CreateFolder(root, folder);
                using (FileStream file = File.Create(temporary))
                {
                    using (var writer = new BinaryWriter(file, System.Text.Encoding.UTF8, leaveOpen: true))
                    {
                        writer.Write(Magic);
                        writer.Write(FormatVersion);
                        writer.Write(payload.DataLength);
                        writer.Write(entry.Diagnostics.IsWorkingScaleClamped);
                        writer.Write(entry.Diagnostics.Warning ?? string.Empty);
                        writer.Write(payload.StripLengths is not null);
                        foreach (int length in payload.StripLengths ?? [])
                            writer.Write(length);
                        writer.Write(ComputeChecksum(payload.Data));
                    }

                    file.Write(payload.Data);
                }

                long bytes = new FileInfo(temporary).Length;
                File.Move(temporary, path, overwrite: true);
                isWritten = true;
                bool isAnyGone = false, isCurrent;
                lock (_lock)
                {
                    isCurrent = IsCurrentUnderLock(folder, name, entry);
                    if (isCurrent)
                    {
                        entry.Bytes = bytes;
                        entry.Payload = null;
                        AdjustBytes(folder, name, bytes);
                        isAnyGone = EnforceUnderLock();
                    }
                }

                // At once, as the same frame can have been asked for again.
                if (!isCurrent) DeleteFile(path);
                if (isAnyGone) Changed?.Invoke();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ReportFailure(ex);
                DeleteFile(temporary);
            }
        }

        if (!isWritten) Forget(folder, name, entry);
        entry.Payload = null;
        payload.Release();
        Interlocked.Add(ref _pendingBytes, -payload.DataLength);
    }

    private static (CachePayload Payload, PreviewRenderDiagnostics Diagnostics) ReadFile(string path, StoredFrameName name)
    {
        using FileStream file = File.OpenRead(path);
        using var reader = new BinaryReader(file, System.Text.Encoding.UTF8, leaveOpen: true);
        if (reader.ReadUInt32() != Magic || reader.ReadByte() != FormatVersion) throw new InvalidDataException();

        int length = reader.ReadInt32();
        int pixelLength = CachePayload.GetPixelLength(name.Width, name.Height, name.Format);
        bool isClamped = reader.ReadBoolean();
        string warning = reader.ReadString();
        int[]? stripLengths = null;
        if (reader.ReadBoolean())
        {
            stripLengths = new int[CachePayload.StripCount];
            for (int i = 0; i < stripLengths.Length; i++)
                stripLengths[i] = reader.ReadInt32();
        }

        uint checksum = reader.ReadUInt32();
        if (stripLengths is null
            ? length != pixelLength
            : length <= 0 || length >= pixelLength || stripLengths.Any(static strip => strip <= 0) || stripLengths.Sum(static strip => (long)strip) != length)
        {
            throw new InvalidDataException();
        }

        var payload = new CachePayload(length, name.Width, name.Height, name.Format, stripLengths);
        try
        {
            file.ReadExactly(payload.Data);
            if (ComputeChecksum(payload.Data) != checksum) throw new InvalidDataException();
            return (payload, new PreviewRenderDiagnostics(warning.Length == 0 ? null : warning, isClamped));
        }
        catch
        {
            payload.Release();
            throw;
        }
    }

    private static uint ComputeChecksum(ReadOnlySpan<byte> data)
    {
        uint checksum = uint.MaxValue;
        ReadOnlySpan<ulong> words = MemoryMarshal.Cast<byte, ulong>(data);
        foreach (ulong word in words)
            checksum = BitOperations.Crc32C(checksum, word);
        foreach (byte rest in data[(words.Length * sizeof(ulong))..])
            checksum = BitOperations.Crc32C(checksum, rest);
        return checksum;
    }

    // Under _lock.
    private bool IsCurrentUnderLock(string folder, in StoredFrameName name, Entry entry)
        => _folders.TryGetValue(folder, out Dictionary<StoredFrameName, Entry>? frames)
            && frames.TryGetValue(name, out Entry? current) && ReferenceEquals(current, entry);

    private void Forget(string folder, in StoredFrameName name, Entry entry)
    {
        lock (_lock)
        {
            if (!IsCurrentUnderLock(folder, name, entry)) return;
            _folders[folder].Remove(name);
            AdjustBytes(folder, name, -entry.Bytes);
        }
    }

    private Dictionary<StoredFrameName, Entry> GetFolderUnderLock(string folder)
    {
        if (!_folders.TryGetValue(folder, out Dictionary<StoredFrameName, Entry>? frames))
            _folders.Add(folder, frames = []);
        return frames;
    }

    private void RemoveUnderLock(string folder, Dictionary<StoredFrameName, Entry> frames, StoredFrameName name)
    {
        if (!frames.Remove(name, out Entry? entry) || entry.Payload is not null) return;

        AdjustBytes(folder, name, -entry.Bytes);
        string path = GetPath(_root, folder, name);
        Post(() => DeleteFile(path));
    }

    private void RemoveAllUnderLock()
    {
        _folders.Clear();
        _ranges.Clear();
        _total = 0;
        _generation++;
    }

    // Whether any had to go.
    private bool EnforceUnderLock()
    {
        if (_total <= _limit) return false;

        long target = (long)(_limit * KeptShare);
        foreach ((string folder, Dictionary<StoredFrameName, Entry> frames, StoredFrameName name, Entry _) in _folders
            .SelectMany(static pair => pair.Value.Select(frame => (pair.Key, pair.Value, frame.Key, frame.Value)))
            .Where(static item => item.Item4.Payload is null)
            .OrderBy(static item => item.Item4.LastUse)
            .ToArray())
        {
            if (_total <= target) break;
            RemoveUnderLock(folder, frames, name);
        }

        return true;
    }

    private bool HasFreeSpace(string root)
    {
        try
        {
            return _hasFreeSpace = _getFreeBytes(root) >= MinFreeBytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ReportFailure(ex);
            return _hasFreeSpace = false;
        }
    }

    private static long GetFreeBytes(string root)
    {
        // The folder is made with the first frame, and only one that is there tells its disk.
        string? directory = root;
        while (directory is not null && !Directory.Exists(directory))
            directory = Path.GetDirectoryName(directory);
        if (directory is null) throw new DirectoryNotFoundException(root);
        if (!OperatingSystem.IsWindows()) return new DriveInfo(directory).AvailableFreeSpace;

        // Windows does not tell it for a folder on the network. There, a frame that has no room fails by itself.
        string drive = Path.GetPathRoot(directory)!;
        return drive.StartsWith(@"\\", StringComparison.Ordinal) ? long.MaxValue : new DriveInfo(drive).AvailableFreeSpace;
    }

    private string CreateFolder(string root, string folder)
    {
        string directory = Path.Combine(root, folder);
        if (Directory.Exists(directory)) return directory;

        bool isNew = !Directory.Exists(root);
        Directory.CreateDirectory(directory);
        if (isNew) BackupExclusion.Exclude(root, _logger);
        return directory;
    }

    // Only what the store has made itself: the folder may be one that the user has chosen for other files too.
    private void DeleteFiles(string root)
    {
        try
        {
            foreach (string directory in EnumerateFolders(root))
            {
                foreach (string file in Directory.EnumerateFiles(directory))
                {
                    if (IsOwnFile(Path.GetFileName(file))) DeleteFile(file);
                }

                if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not delete the stored frames.");
        }
    }

    private static bool IsOwnFile(string name)
    {
        if (name.EndsWith(TemporaryExtension, StringComparison.Ordinal)) name = name[..^TemporaryExtension.Length];
        return name == StateFileName || TryParseName(name, out _);
    }

    private static IEnumerable<string> EnumerateFolders(string root)
        => Directory.Exists(root)
            ? Directory.EnumerateDirectories(root).Where(static directory => Path.GetFileName(directory) is { Length: 32 } name && name.All(char.IsAsciiHexDigitLower))
            : [];

    private void DeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not delete a stored frame.");
        }
    }

    private void TellUse(string path)
    {
        try
        {
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not tell the use of a stored frame.");
        }
    }

    // Once, as every frame would fail for the same reason.
    private void ReportFailure(Exception exception)
    {
        if (_hasReportedFailure) return;
        _hasReportedFailure = true;
        _logger.LogWarning(exception, "Rendered frames cannot be stored.");
    }

    private static string GetPath(string root, string folder, in StoredFrameName name)
        => Path.Combine(root, folder, string.Create(CultureInfo.InvariantCulture,
            $"{name.Version:x16}-{name.Frame}-{name.Width}x{name.Height}-{(int)name.Format}{Extension}"));

    private static bool TryParseName(string file, out StoredFrameName name)
    {
        name = default;
        if (!file.EndsWith(Extension, StringComparison.Ordinal)) return false;

        string[] parts = file[..^Extension.Length].Split('-');
        if (parts is not [{ Length: 16 } version, var frame, var size, var format]) return false;
        string[] sides = size.Split('x');
        if (sides is not [var width, var height]
            || !ulong.TryParse(version, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong v)
            || !int.TryParse(frame, NumberStyles.None, CultureInfo.InvariantCulture, out int f)
            || !int.TryParse(width, NumberStyles.None, CultureInfo.InvariantCulture, out int w)
            || !int.TryParse(height, NumberStyles.None, CultureInfo.InvariantCulture, out int h)
            || !int.TryParse(format, NumberStyles.None, CultureInfo.InvariantCulture, out int k) || !Enum.IsDefined((CacheFormat)k))
        {
            return false;
        }

        name = new StoredFrameName(v, f, w, h, (CacheFormat)k);
        return true;
    }

    private sealed class Entry
    {
        // Of the file. Zero until it is written.
        public long Bytes { get; set; }

        // Until it is written.
        public CachePayload? Payload { get; set; }

        public PreviewRenderDiagnostics Diagnostics { get; init; }

        public DateTime LastUse { get; set; }

        // What the file says of it.
        public DateTime ToldUse { get; set; }
    }
}
