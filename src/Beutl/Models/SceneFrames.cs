using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using Beutl.Graphics.Rendering;
using Beutl.Media;

namespace Beutl.Models;

// The rendered frames of a scene beyond those that its frame cache holds: the stored ones, and those that an edit has replaced and
// that come back when it is undone. It outlives the caches of the scene, which are made anew when the preview changes its size.
// Used from any thread. A cache may call it under its lock, so it calls neither a cache nor the budget.
internal sealed class SceneFrames(FrameStore store, string folder)
{
    // How many steps of the history can be gone back to.
    private const int MaxStates = 64;

    private readonly Lock _lock = new();
    private readonly Dictionary<StoredFrameName, Replaced> _replaced = [];
    private readonly List<(object State, FrameVersions Versions)> _states = [];
    private readonly FrameVersions _first = FrameVersions.Create();
    private FrameVersions? _versions;
    private long _replacedBytes;
    private long _replacedCount;

    // How the pixels of the frames are held, by which the stored ones are found.
    internal readonly record struct Shape(int Width, int Height, CacheFormat Format);

    // The file of a scene in its folder. Versions are written as text, as JSON has no whole numbers of that size.
    private sealed record SavedState(int Format, string Stamp, string Rate, string[] Versions, int[][] Skipped);

    private readonly record struct Replaced(CachePayload Payload, PreviewRenderDiagnostics Diagnostics, long Order);

    public FrameStore Store { get; } = store;

    public FrameVersions Versions
    {
        get
        {
            lock (_lock)
                return _versions ?? _first;
        }
    }

    // What the replaced frames take of the memory.
    public long ReplacedBytes
    {
        get
        {
            lock (_lock)
                return _replacedBytes;
        }
    }

    // Whether it has any frame at all, of whatever version.
    public bool IsEmpty
    {
        get
        {
            bool isEmpty = true;
            lock (_lock)
            {
                if (_replaced.Count > 0) return false;
                Store.ForEach(folder, (_, _) => isEmpty = false);
            }

            return isEmpty;
        }
    }

    public bool Contains(int frame, in Shape shape)
    {
        lock (_lock)
        {
            StoredFrameName name = GetNameUnderLock(frame, shape);
            return _replaced.ContainsKey(name) || Store.Contains(folder, name);
        }
    }

    // In order.
    public int[] GetFrames(Shape shape)
    {
        lock (_lock)
        {
            FrameVersions versions = _versions ?? _first;
            var frames = new List<int>();
            foreach (StoredFrameName name in _replaced.Keys)
                AddIfCurrent(name);
            Store.ForEach(folder, (name, _) => AddIfCurrent(name));
            // One that was replaced can be on its way to the disk too.
            frames.Sort();
            return [.. frames.Distinct()];

            void AddIfCurrent(StoredFrameName name)
            {
                if (name.Width == shape.Width && name.Height == shape.Height && name.Format == shape.Format && versions[name.Frame] == name.Version)
                    frames.Add(name.Frame);
            }
        }
    }

    // The caller releases the payload, and tells the version when it hands it on.
    public bool TryRead(int frame, in Shape shape, [NotNullWhen(true)] out CachePayload? payload, out PreviewRenderDiagnostics diagnostics, out ulong version)
    {
        StoredFrameName name;
        lock (_lock)
        {
            name = GetNameUnderLock(frame, shape);
            version = name.Version;
            if (_replaced.TryGetValue(name, out Replaced replaced) && replaced.Payload.TryAddRef())
            {
                (payload, diagnostics) = (replaced.Payload, replaced.Diagnostics);
                return true;
            }
        }

        return Store.TryRead(folder, name, out payload, out diagnostics);
    }

    public bool IsCurrent(int frame, ulong version) => Versions[frame] == version;

    // Whether the frame is in the store, or on its way there.
    public bool Write(int frame, CachePayload payload, PreviewRenderDiagnostics diagnostics)
        => Store.Write(folder, NameOf(frame, Versions, payload), payload, diagnostics);

    // The frames of the ranges show something else from now on. replaced are those that the cache had of them and that were rendered to
    // be played later. They stay for as long as there is room.
    public void Change(IEnumerable<(int Start, int End)> ranges, IEnumerable<(int Frame, CachePayload Payload, PreviewRenderDiagnostics Diagnostics)> replaced)
    {
        lock (_lock)
        {
            FrameVersions versions = _versions ?? _first;
            foreach ((int frame, CachePayload payload, PreviewRenderDiagnostics diagnostics) in replaced)
            {
                StoredFrameName name = NameOf(frame, versions, payload);
                if (_replaced.ContainsKey(name) || Store.Contains(folder, name) || !payload.TryAddRef()) continue;

                _replaced.Add(name, new Replaced(payload, diagnostics, _replacedCount++));
                _replacedBytes += payload.DataLength;
            }

            _versions = versions.Change(ranges);
        }
    }

    // As above for something that is no step of the history, such as a font: going back does not undo it.
    public void ChangeForGood(IEnumerable<(int Start, int End)> ranges)
    {
        lock (_lock)
        {
            _versions = (_versions ?? _first).Change(ranges);
            _states.Clear();
            ReleaseReplacedUnderLock(long.MaxValue, writes: false);
        }
    }

    public void ForgetStates()
    {
        lock (_lock)
            _states.Clear();
    }

    // state is a step of the history that the scene stands at, and the frames that were rendered since show it.
    public void Remember(object state)
    {
        lock (_lock)
        {
            FrameVersions versions = _versions ?? _first;
            int index = _states.FindIndex(item => ReferenceEquals(item.State, state));
            if (index >= 0)
            {
                if (ReferenceEquals(_states[index].Versions, versions)) return;
                // Something has changed the scene beside the history.
                _states.Clear();
            }
            else if (_states.Count == MaxStates)
            {
                _states.RemoveAt(0);
            }

            _states.Add((state, versions));
        }
    }

    // Whether the frames that were rendered at the step are the ones that the scene shows again.
    public bool TryReturnTo(object state)
    {
        lock (_lock)
        {
            int index = _states.FindIndex(item => ReferenceEquals(item.State, state));
            if (index < 0 || ReferenceEquals(_states[index].Versions, _versions)) return false;

            _versions = _states[index].Versions;
            return true;
        }
    }

    // Moves the replaced frames that are the oldest to the disk until so many bytes are free. Returns how many are.
    public long ReleaseReplaced(long bytes)
    {
        lock (_lock)
            return ReleaseReplacedUnderLock(bytes, writes: true);
    }

    // Whether frames of so many bytes of memory fit on the disk beside those of the range from start up to the frame.
    public bool HasRoomFor(int start, int frame, long bytes, Shape shape)
    {
        long taken = 0;
        lock (_lock)
        {
            FrameVersions versions = _versions ?? _first;
            Store.ForEach(folder, (name, size) =>
            {
                if (start <= name.Frame && name.Frame < frame && versions[name.Frame] == name.Version
                    && name.Width == shape.Width && name.Height == shape.Height && name.Format == shape.Format)
                    taken += Math.Max(size, 0);
            });
        }

        return Store.HasRoomFor(taken + bytes);
    }

    // What the counted frames of the range take: those on the disk, and the replaced ones that memory still has. One that is still
    // being written counts once it is there.
    public long CalculateByteCount(int start, int end, Shape shape, Predicate<int> isCounted)
    {
        lock (_lock)
        {
            FrameVersions versions = _versions ?? _first;
            long bytes = _replaced.Where(item => IsMeant(item.Key)).Sum(static item => (long)item.Value.Payload.DataLength);
            Store.ForEach(folder, (name, size) =>
            {
                if (IsMeant(name) && !_replaced.ContainsKey(name)) bytes += Math.Max(size, 0);
            });
            return bytes;

            bool IsMeant(StoredFrameName name)
                => start <= name.Frame && name.Frame < end && versions[name.Frame] == name.Version
                    && name.Width == shape.Width && name.Height == shape.Height && name.Format == shape.Format && isCounted(name.Frame);
        }
    }

    public void Delete(int start, int end, Shape shape)
    {
        lock (_lock)
        {
            FrameVersions versions = _versions ?? _first;
            foreach (StoredFrameName name in _replaced.Keys.Where(name => IsMeant(name)).ToArray())
                RemoveReplacedUnderLock(name);
            Store.Delete(folder, IsMeant);

            bool IsMeant(StoredFrameName name)
                => start <= name.Frame && name.Frame < end && versions[name.Frame] == name.Version
                    && name.Width == shape.Width && name.Height == shape.Height && name.Format == shape.Format;
        }
    }

    public void DeleteAll()
    {
        lock (_lock)
        {
            _states.Clear();
            ReleaseReplacedUnderLock(long.MaxValue, writes: false);
            Store.Delete(folder);
        }
    }

    // stamp tells everything that the pictures of the saved scene depend on.
    public void Save(string stamp, FrameVersions versions, Rational rate, IEnumerable<(int Start, int End)> skipped)
    {
        var state = new SavedState(1, stamp, rate.ToString(),
            [.. versions.Runs.Select(static run => string.Create(CultureInfo.InvariantCulture, $"{run.Start} {run.Version:x16}"))],
            [.. skipped.Select(static range => new[] { range.Start, range.End })]);
        Store.WriteState(folder, JsonSerializer.Serialize(state));
    }

    // Takes the frames of the scene over that were stored when it was open the last time, if it still looks as it did then. Those
    // that an edit has changed since the scene was opened stay out. Returns the parts that playback had skipped.
    public (int Start, int End)[]? Load(string stamp, Rational rate)
    {
        SavedState? state = null;
        try
        {
            if (Store.ReadState(folder) is { } text) state = JsonSerializer.Deserialize<SavedState>(text);
        }
        catch (JsonException)
        {
        }

        FrameVersions? versions = state is { Format: 1, Versions: { } runs, Skipped: not null } && state.Stamp == stamp && state.Rate == rate.ToString()
            ? FrameVersions.FromRuns([.. runs.Select(ParseRun)]) : null;
        lock (_lock)
        {
            if (versions is null)
            {
                // Nothing can find them any more.
                HashSet<ulong> kept = [.. _states.Append((this, _versions ?? _first)).SelectMany(static item => item.Item2.Runs).Select(static run => run.Version)];
                Store.Delete(folder, name => !kept.Contains(name.Version));
                return null;
            }

            _states.Clear();
            _versions = (_versions ?? _first).Fill(_first.Runs[0].Version, versions);
            HashSet<ulong> found = [.. _versions.Runs.Select(static run => run.Version)];
            Store.Delete(folder, name => !found.Contains(name.Version));
        }

        return [.. state!.Skipped!.Where(static range => range is [var start, var end] && start < end).Select(static range => (range[0], range[1]))];

        static FrameVersions.Run ParseRun(string text)
        {
            string[] parts = text.Split(' ');
            return parts is [var start, var version]
                && int.TryParse(start, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int frame)
                && ulong.TryParse(version, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong value)
                ? new FrameVersions.Run(frame, value) : default;
        }
    }

    private StoredFrameName GetNameUnderLock(int frame, in Shape shape)
        => new((_versions ?? _first)[frame], frame, shape.Width, shape.Height, shape.Format);

    private static StoredFrameName NameOf(int frame, FrameVersions versions, CachePayload payload)
        => new(versions[frame], frame, payload.Width, payload.Height, payload.Format);

    private long ReleaseReplacedUnderLock(long bytes, bool writes)
    {
        long released = 0;
        foreach ((StoredFrameName name, Replaced item) in _replaced.OrderBy(static pair => pair.Value.Order).ToArray())
        {
            if (released >= bytes) break;
            if (writes) Store.Write(folder, name, item.Payload, item.Diagnostics);
            released += item.Payload.DataLength;
            RemoveReplacedUnderLock(name);
        }

        return released;
    }

    private void RemoveReplacedUnderLock(in StoredFrameName name)
    {
        if (!_replaced.Remove(name, out Replaced item)) return;
        _replacedBytes -= item.Payload.DataLength;
        item.Payload.Release();
    }
}
