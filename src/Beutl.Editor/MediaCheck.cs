using Beutl.IO;
using Beutl.Logging;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor;

// Whether a decoder of this computer opens a media file and which streams it has. The export panel, the queue, agents and
// the exports for linked computers share it, and remember the files that opened while the files and the decoders stay the
// same.
internal static class MediaCheck
{
    // Decoders can be short of memory, or of the graphics card.
    internal const int MaxDecoders = 4;

    // Far more files than an export reads, while a session of editing goes through scenes and versions of them.
    private const int MaxRemembered = 1024;

    private static readonly ILogger s_logger = Log.CreateLogger(typeof(MediaCheck));
    // All checks for an export this computer makes share these places, one held for each opening and no more.
    private static readonly SemaphoreSlim s_openSlots = new(MaxDecoders, MaxDecoders);
    private static readonly Dictionary<OpenKey, TaskCompletionSource> s_opening = [];
    private static int s_waitingForOpening;
    private static int s_waitingForPlace;
    private static readonly Lock s_gate = new();
    private static readonly Dictionary<OpenKey, Remembered> s_remembered = [];
    private static readonly LinkedList<OpenKey> s_order = [];

    // Test-only observations of the shared limit and the two kinds of waits.
    internal static int FreePlacesForTest => s_openSlots.CurrentCount;
    internal static int WaitingForOpeningForTest => Volatile.Read(ref s_waitingForOpening);
    internal static int WaitingForPlaceForTest => Volatile.Read(ref s_waitingForPlace);

    internal readonly record struct Opened(bool IsOpen, bool HasVideo, bool HasAudio, bool HasAudioStream)
    {
        public bool Has(MediaMode streams)
            => (!streams.HasFlag(MediaMode.Video) || HasVideo)
               && (!streams.HasFlag(MediaMode.Audio) || HasAudio);
    }

    // What a source reads from a media file, or null for files that are not media.
    internal static MediaMode? StreamsOf(IFileSource source)
        => source switch
        {
            VideoSource => MediaMode.Video,
            SoundSource => MediaMode.Audio,
            _ => null,
        };

    // Whether a decoder of this computer reads all of the streams. Remember a failure no more than an opened file that
    // does not yet have the stream, since a decoder can be short of memory or of the graphics card for a moment.
    public static bool CanOpen(DecoderRegistry decoders, string file, MediaMode streams)
    {
        OpenKey key = KeyFor(decoders, file, streams);
        if (Lookup(key) is { } remembered && remembered.Has(streams)) return true;

        Exception? failure = null;
        Opened opened = TryOpen(decoders, file, streams, ref failure);
        return Finish(decoders, key, opened, opened.IsOpen && opened.Has(streams), failure);
    }

    // Whether IsOpenableForExportAsync has nothing to open of the file as it is now.
    internal static bool IsRemembered(DecoderRegistry decoders, string file, MediaMode streams)
        => (!streams.HasFlag(MediaMode.Video) || Lookup(KeyFor(decoders, file, MediaMode.Video)) is not null)
            && (!streams.HasFlag(MediaMode.Audio) || Lookup(KeyFor(decoders, file, MediaMode.Audio)) is not null);

    // Each element reads its stream independently. Different decoders may supply the picture and the sound.
    internal static async ValueTask<bool> IsOpenableForExportAsync(
        DecoderRegistry decoders, string file, MediaMode streams, CancellationToken cancellationToken)
        => (!streams.HasFlag(MediaMode.Video)
                || await CheckStreamAsync(decoders, file, MediaMode.Video, cancellationToken).ConfigureAwait(false))
            && (!streams.HasFlag(MediaMode.Audio)
                || await CheckStreamAsync(decoders, file, MediaMode.Audio, cancellationToken).ConfigureAwait(false));

    private static async ValueTask<bool> CheckStreamAsync(
        DecoderRegistry decoders, string file, MediaMode stream, CancellationToken token)
    {
        OpenKey key;
        TaskCompletionSource opening;
        while (true)
        {
            key = KeyFor(decoders, file, stream);
            lock (s_gate)
            {
                // Only passing answers are remembered. A refused file gets another try after the opener finishes.
                if (Lookup(key) is not null) return true;
                if (!s_opening.TryGetValue(key, out opening!))
                {
                    opening = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    s_opening.Add(key, opening);
                    break;
                }
            }

            Interlocked.Increment(ref s_waitingForOpening);
            try
            {
                await opening.Task.WaitAsync(token).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref s_waitingForOpening);
            }
        }

        try
        {
            Exception? failure = null;
            Opened opened = await OpenAsync(stream).ConfigureAwait(false);
            bool passes = opened.IsOpen && opened.Has(stream);
            if (stream == MediaMode.Audio)
            {
                // A sound element may use a silent video. If audio alone failed, ask for both streams to
                // distinguish a silent file from one whose sound cannot be decoded.
                if (!opened.IsOpen)
                    opened = await OpenAsync(MediaMode.AudioVideo).ConfigureAwait(false);
                passes |= opened.IsOpen && !opened.HasAudio && !opened.HasAudioStream;
            }

            return Finish(decoders, key, opened, passes, failure);

            async ValueTask<Opened> OpenAsync(MediaMode mode)
            {
                await WaitForPlaceAsync(token).ConfigureAwait(false);
                try
                {
                    token.ThrowIfCancellationRequested();
                    return TryOpen(decoders, file, mode, ref failure);
                }
                finally
                {
                    s_openSlots.Release();
                }
            }
        }
        finally
        {
            lock (s_gate) s_opening.Remove(key);
            opening.SetResult();
        }
    }

    private static async Task WaitForPlaceAsync(CancellationToken token)
    {
        Task place = s_openSlots.WaitAsync(token);
        bool waiting = !place.IsCompleted;
        if (waiting) Interlocked.Increment(ref s_waitingForPlace);
        try
        {
            await place.ConfigureAwait(false);
        }
        finally
        {
            if (waiting) Interlocked.Decrement(ref s_waitingForPlace);
        }
    }

    private static OpenKey KeyFor(DecoderRegistry decoders, string file, MediaMode streams)
    {
        string path = FullPath(file);
        return new(path, MissingMediaService.ReadFileStamp(path), streams, decoders.CacheId, decoders.Version);
    }

    private static bool Finish(DecoderRegistry decoders, OpenKey key, Opened opened, bool passes, Exception? failure)
    {
        if (!passes)
        {
            if (failure is not null) s_logger.LogWarning(failure, "A media file of an export could not be opened.");
            return false;
        }

        if (key.Stamp is not null && KeyFor(decoders, key.Path, key.Streams) == key)
            Remember(key, opened);
        return true;
    }

    private static Opened TryOpen(DecoderRegistry decoders, string file, MediaMode streams, ref Exception? failure)
    {
        try
        {
            using MediaReader? reader = decoders.OpenMediaFile(file, new MediaOptions(streams));
            return reader is null ? default : new Opened(true, reader.HasVideo, reader.HasAudio, reader.HasAudioStream);
        }
        catch (Exception ex)
        {
            failure ??= ex;
            return default;
        }
    }

    private static string FullPath(string file)
    {
        try
        {
            return Path.GetFullPath(file);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return file;
        }
    }

    private static Opened? Lookup(OpenKey key)
    {
        lock (s_gate)
        {
            if (!s_remembered.TryGetValue(key, out Remembered? entry)) return null;
            s_order.Remove(entry.Node);
            s_order.AddLast(entry.Node);
            return entry.Opened;
        }
    }

    private static void Remember(OpenKey key, Opened opened)
    {
        lock (s_gate)
        {
            if (s_remembered.TryGetValue(key, out Remembered? existing))
            {
                existing.Opened = opened;
                s_order.Remove(existing.Node);
                s_order.AddLast(existing.Node);
                return;
            }

            LinkedListNode<OpenKey> node = s_order.AddLast(key);
            s_remembered[key] = new Remembered(opened, node);
            while (s_remembered.Count > MaxRemembered)
            {
                LinkedListNode<OpenKey> oldest = s_order.First!;
                s_order.RemoveFirst();
                s_remembered.Remove(oldest.Value);
            }
        }
    }

    private readonly record struct OpenKey(
        string Path, (long Length, long LastWriteTicks)? Stamp, MediaMode Streams, long DecoderId, long DecoderVersion);

    private sealed class Remembered(Opened opened, LinkedListNode<OpenKey> node)
    {
        public Opened Opened { get; set; } = opened;

        public LinkedListNode<OpenKey> Node { get; } = node;
    }
}
