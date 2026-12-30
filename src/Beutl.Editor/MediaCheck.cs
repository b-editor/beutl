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
    private static int s_waitingForPlace;
    private static readonly Lock s_gate = new();
    private static readonly Dictionary<OpenKey, Remembered> s_remembered = [];
    private static readonly LinkedList<OpenKey> s_order = [];

    // Test-only look at how many checks are waiting for a place to open a file.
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
        string path = FullPath(file);
        (long Length, long LastWriteTicks)? stamp = MissingMediaService.ReadFileStamp(path);
        (long Id, long Version) decoderStamp = (decoders.CacheId, decoders.Version);
        OpenKey key = stamp is { } known
            ? new OpenKey(path, known.Length, known.LastWriteTicks, streams, decoderStamp.Id, decoderStamp.Version)
            : default;
        if (stamp is not null && Lookup(key) is { } remembered && remembered.IsOpen && remembered.Has(streams))
            return true;

        Exception? failure = null;
        Opened opened = TryOpen(decoders, file, streams, ref failure);
        if (opened.IsOpen && opened.Has(streams))
        {
            RememberIfStable(key, path, stamp, decoderStamp, decoders, opened);
            return true;
        }

        LogFailure(failure);
        return false;
    }

    // Whether the file can be read for an export. Each requested stream is checked by itself, as the elements read
    // them, since another decoder may read each stream. A video needs its picture. A sound needs its sound stream when
    // the file has one; a file without any sound stream still opens its picture and goes on exporting.
    internal static bool IsOpenableForExport(DecoderRegistry decoders, string file, MediaMode streams)
        => IsOpenableForExportAsync(decoders, file, streams, CancellationToken.None).GetAwaiter().GetResult();

    internal static async ValueTask<bool> IsOpenableForExportAsync(
        DecoderRegistry decoders, string file, MediaMode streams, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (streams.HasFlag(MediaMode.Video)
            && !await CanOpenForExportAsync(decoders, file, MediaMode.Video, cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (streams.HasFlag(MediaMode.Audio)
            && !await CanReadAudioForExportAsync(decoders, file, cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();
        return true;
    }

    private static async ValueTask<bool> CanOpenForExportAsync(
        DecoderRegistry decoders, string file, MediaMode streams, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string path = FullPath(file);
        (long Length, long LastWriteTicks)? stamp = MissingMediaService.ReadFileStamp(path);
        (long Id, long Version) decoderStamp = (decoders.CacheId, decoders.Version);
        OpenKey key = stamp is { } known
            ? new OpenKey(path, known.Length, known.LastWriteTicks, streams, decoderStamp.Id, decoderStamp.Version)
            : default;
        if (stamp is not null && Lookup(key) is { } remembered && remembered.IsOpen && remembered.Has(streams))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return true;
        }

        (Opened opened, Exception? failure) =
            await TryOpenForExportAsync(decoders, file, streams, cancellationToken).ConfigureAwait(false);
        if (opened.IsOpen && opened.Has(streams))
        {
            RememberIfStable(key, path, stamp, decoderStamp, decoders, opened);
            cancellationToken.ThrowIfCancellationRequested();
            return true;
        }

        cancellationToken.ThrowIfCancellationRequested();
        LogFailure(failure);
        return false;
    }

    private static async ValueTask<bool> CanReadAudioForExportAsync(
        DecoderRegistry decoders, string file, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string path = FullPath(file);
        (long Length, long LastWriteTicks)? stamp = MissingMediaService.ReadFileStamp(path);
        (long Id, long Version) decoderStamp = (decoders.CacheId, decoders.Version);
        OpenKey key = stamp is { } known
            ? new OpenKey(path, known.Length, known.LastWriteTicks, MediaMode.Audio, decoderStamp.Id, decoderStamp.Version)
            : default;
        // Only passed files are remembered under Audio: either a decoder read the sound, or the file has none and opens.
        if (stamp is not null && Lookup(key) is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return true;
        }

        (Opened audio, Exception? audioFailure) =
            await TryOpenForExportAsync(decoders, file, MediaMode.Audio, cancellationToken).ConfigureAwait(false);
        Exception? failure = audioFailure;
        if (audio.IsOpen)
        {
            if (audio.HasAudio || !audio.HasAudioStream)
            {
                RememberIfStable(key, path, stamp, decoderStamp, decoders, audio);
                cancellationToken.ThrowIfCancellationRequested();
                return true;
            }

            // A sound stream is in the file, but no decoder reads it.
            cancellationToken.ThrowIfCancellationRequested();
            LogFailure(failure);
            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();

        // A decoder that refuses the file for a sound it cannot read fails the whole file; ask for both streams to tell
        // a file with a sound stream from one without any sound stream.
        (Opened both, Exception? bothFailure) =
            await TryOpenForExportAsync(decoders, file, MediaMode.AudioVideo, cancellationToken).ConfigureAwait(false);
        failure ??= bothFailure;
        if (both.IsOpen)
        {
            if (both.HasAudio || both.HasAudioStream)
            {
                cancellationToken.ThrowIfCancellationRequested();
                LogFailure(failure);
                return false;
            }

            RememberIfStable(key, path, stamp, decoderStamp, decoders, both);
            cancellationToken.ThrowIfCancellationRequested();
            return true;
        }

        cancellationToken.ThrowIfCancellationRequested();
        LogFailure(failure);
        return false;
    }

    // One opening, holding one of the shared places until the reader has really been disposed.
    private static async ValueTask<(Opened Opened, Exception? Failure)> TryOpenForExportAsync(
        DecoderRegistry decoders, string file, MediaMode streams, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref s_waitingForPlace);
        try
        {
            await s_openSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref s_waitingForPlace);
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using MediaReader? reader = decoders.OpenMediaFile(file, new MediaOptions(streams));
                Opened opened = reader is null
                    ? default
                    : new Opened(true, reader.HasVideo, reader.HasAudio, reader.HasAudioStream);
                return (opened, null);
            }
            catch (Exception ex)
            {
                return (default, ex);
            }
        }
        finally
        {
            s_openSlots.Release();
        }
    }

    private static void RememberIfStable(
        OpenKey key, string path, (long Length, long LastWriteTicks)? stamp,
        (long Id, long Version) decoderStamp, DecoderRegistry decoders, Opened opened)
    {
        if (stamp is not { } before
            || MissingMediaService.ReadFileStamp(path) != before
            || (decoders.CacheId, decoders.Version) != decoderStamp)
        {
            return;
        }

        Remember(key, opened);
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
            failure = ex;
            return default;
        }
    }

    private static void LogFailure(Exception? failure)
    {
        if (failure is not null) s_logger.LogWarning(failure, "A media file of an export could not be opened.");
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
        string Path, long Length, long LastWriteTicks, MediaMode Streams, long DecoderId, long DecoderVersion);

    private sealed class Remembered(Opened opened, LinkedListNode<OpenKey> node)
    {
        public Opened Opened { get; set; } = opened;

        public LinkedListNode<OpenKey> Node { get; } = node;
    }
}
