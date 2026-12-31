using System.Collections.Concurrent;
using Beutl.Composition;
using Beutl.IO;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Models;
using Beutl.ProjectSystem;

namespace Beutl.Editor;

/// <summary>
/// Collects the referenced media paths that can actually be rendered, skipping disabled, out-of-range, and
/// unused hidden graphics, and muted / non-solo output, while following required matte layers. The collectors walk
/// the mutable scene graph, so call them on the thread that owns the scene; existence is then checked
/// off-thread via <see cref="GetMissingPaths"/>.
/// </summary>
public static class ExportSourceValidator
{
    internal readonly record struct ExportSourceFile(string Path, MediaMode? Streams);

    internal sealed record ExportSourceCheck(IReadOnlyList<string> Missing, IReadOnlyList<string> Unopenable);

    private static int s_runningChecks;

    // Test-only observation of the checks whose work has not ended. It goes on after a cancelled caller has stopped waiting.
    internal static int RunningChecksForTest => Volatile.Read(ref s_runningChecks);

    /// <summary>
    /// Collects the sources of the graphics pass for the single frame at <paramref name="time"/>.
    /// </summary>
    public static IReadOnlySet<string> CollectRenderableSources(Scene scene, MediaTime time)
        => CollectRenderableSources(scene, new TimeRange(time, MediaTime.Zero), includeVideo: true, includeAudio: false);

    /// <summary>
    /// Collects the sources rendered anywhere in <paramref name="range"/>. Both the graphics and audio passes
    /// are walked, since a layer muted for only one pass still contributes the other pass's sources.
    /// </summary>
    public static IReadOnlySet<string> CollectRenderableSources(Scene scene, TimeRange range)
        => CollectRenderableSources(scene, range, includeVideo: true, includeAudio: true);

    /// <summary>Collects only sources used by the selected export passes.</summary>
    public static IReadOnlySet<string> CollectRenderableSources(
        Scene scene, TimeRange range, bool includeVideo, bool includeAudio, Rational? frameRate = null)
    {
        ArgumentNullException.ThrowIfNull(scene);
        return EnumerateFileSources(scene, range, includeVideo, includeAudio, frameRate)
            .Select(source => source.Uri.LocalPath).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Enumerates the sources themselves that the selected passes read from files. Several of them can be of the same file.
    /// </summary>
    internal static IEnumerable<IFileSource> EnumerateFileSources(
        Scene scene, TimeRange range, bool includeVideo, bool includeAudio, Rational? frameRate = null)
    {
        CompositionTarget[] targets = (includeVideo, includeAudio) switch
        {
            (true, true) => [CompositionTarget.Graphics, CompositionTarget.Audio],
            (true, false) => [CompositionTarget.Graphics],
            (false, true) => [CompositionTarget.Audio],
            _ => [],
        };
        var visitedScenes = new HashSet<(Scene, CompositionTarget?)>();
        Rational rate = frameRate ?? scene.GetFrameRate();
        // Validate against the renderer's positive-rate contract before walking any sources.
        // Audio-only output does not use the video rate.
        if (targets.Contains(CompositionTarget.Graphics))
            _ = MediaTime.FromFrames(0, rate);

        // Sampled at the times that an export of the window renders.
        var frames = new ExportFrames(scene, range.Start, rate);
        foreach (CompositionTarget target in targets)
        {
            foreach (IFileSource source in ProxySourceEnumerator.EnumerateRenderableSceneSources(
                         scene, visitedScenes, target, range, rate, frames))
            {
                if (source.Uri is { IsFile: true })
                    yield return source;
            }
        }
    }

    /// <summary>
    /// Returns the subset of <paramref name="paths"/> whose files do not exist, sorted ordinally.
    /// Pure <see cref="File.Exists"/> checks with no scene-graph access, so it is safe to run on a
    /// background thread after <see cref="CollectRenderableSources(Scene, TimeRange)"/> snapshots the
    /// paths on the scene-owning thread.
    /// </summary>
    public static IReadOnlyList<string> GetMissingPaths(IReadOnlySet<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);

        return paths
            .Where(static path => !File.Exists(path))
            .OrderBy(static path => path, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>
    /// Collects the files the selected passes read and the streams that they need of each, walking the scene once.
    /// Files that no pass reads as media have no streams, but are collected for the search for missing files.
    /// </summary>
    internal static IReadOnlyList<ExportSourceFile> CollectFileSources(
        Scene scene, TimeRange range, bool includeVideo, bool includeAudio, Rational? frameRate = null)
    {
        var streams = new Dictionary<string, MediaMode?>(StringComparer.Ordinal);
        foreach (IFileSource source in EnumerateFileSources(scene, range, includeVideo, includeAudio, frameRate))
        {
            string path = source.Uri.LocalPath;
            MediaMode? added = MediaCheck.StreamsOf(source);
            if (!streams.TryGetValue(path, out MediaMode? current))
            {
                streams[path] = added;
            }
            else if (added is { } mode)
            {
                streams[path] = (current ?? 0) | mode;
            }
        }

        return
        [
            .. streams
                .OrderBy(static pair => pair.Key, StringComparer.Ordinal)
                .Select(static pair => new ExportSourceFile(pair.Key, pair.Value)),
        ];
    }

    /// <summary>
    /// Tells whether <see cref="CheckSourcesAsync"/> would have to open a file, which takes a while: one that is there and has
    /// not been found openable for its streams. The files are looked at off the thread that owns the scene.
    /// </summary>
    internal static Task<bool> HasFilesToOpenAsync(
        IReadOnlyList<ExportSourceFile> files, DecoderRegistry decoders, CancellationToken cancellationToken)
        => Task.Run(() => files.Any(file => file.Streams is { } streams && File.Exists(file.Path)
            && !MediaCheck.IsRemembered(decoders, file.Path, streams)), cancellationToken);

    /// <summary>
    /// Finds the missing files and the files that cannot be opened for the export, off the thread that owns the scene.
    /// A missing file is reported as missing only. Opening stops when <paramref name="cancellationToken"/> is cancelled,
    /// and what was already found stays remembered by <see cref="MediaCheck"/>. Files that are not media are not opened
    /// when <paramref name="decoders"/> is null.
    /// </summary>
    internal static async Task<ExportSourceCheck> CheckSourcesAsync(
        IReadOnlyList<ExportSourceFile> files, DecoderRegistry? decoders, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(files);

        Interlocked.Increment(ref s_runningChecks);
        Task<ExportSourceCheck> check = Task.Run(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var missing = new List<string>();
            var present = new List<ExportSourceFile>();
            foreach (ExportSourceFile file in files)
            {
                if (!File.Exists(file.Path))
                    missing.Add(file.Path);
                else if (decoders is not null && file.Streams is not null)
                    present.Add(file);
            }

            var unopenable = new ConcurrentBag<string>();
            if (present.Count > 0)
            {
                await Parallel.ForEachAsync(
                    present,
                    new ParallelOptions { MaxDegreeOfParallelism = MediaCheck.MaxDecoders, CancellationToken = cancellationToken },
                    async (file, token) =>
                    {
                        token.ThrowIfCancellationRequested();
                        if (!await MediaCheck.IsOpenableForExportAsync(decoders!, file.Path, file.Streams!.Value, token)
                                .ConfigureAwait(false))
                        {
                            token.ThrowIfCancellationRequested();
                            unopenable.Add(file.Path);
                        }
                    }).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return new ExportSourceCheck(
                [.. missing.OrderBy(static path => path, StringComparer.Ordinal)],
                [.. unopenable.OrderBy(static path => path, StringComparer.Ordinal)]);
        }, cancellationToken);
        // Also when the work was cancelled before it started.
        _ = check.ContinueWith(static _ => Interlocked.Decrement(ref s_runningChecks), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        // A synchronous decoder cannot be interrupted. Its worker keeps the place and closes the reader
        // even when the caller has already stopped waiting.
        try
        {
            return await check.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _ = check.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            throw;
        }
    }
}
