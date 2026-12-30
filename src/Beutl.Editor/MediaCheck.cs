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
    private static readonly Lock s_gate = new();
    private static readonly Dictionary<OpenKey, Remembered> s_remembered = [];
    private static readonly LinkedList<OpenKey> s_order = [];

    internal readonly record struct Opened(bool IsOpen, bool HasVideo, bool HasAudio)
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

    // Whether a decoder of this computer reads all of the streams.
    public static bool CanOpen(DecoderRegistry decoders, string file, MediaMode streams)
    {
        Opened opened = Open(decoders, file, streams, fallback: false);
        return opened.IsOpen && opened.Has(streams);
    }

    // Whether the file can be read for an export. A sound file can open without a sound stream, since ordinary use makes a
    // sound element for a file that has none; a video file still needs a video stream. Whether the file opened at all tells
    // this apart from a file that no decoder opens.
    internal static bool IsOpenableForExport(DecoderRegistry decoders, string file, MediaMode streams)
    {
        Opened opened = Open(decoders, file, streams, fallback: true);
        if (!opened.IsOpen) return false;
        return !streams.HasFlag(MediaMode.Video) || opened.HasVideo;
    }

    private static Opened Open(DecoderRegistry decoders, string file, MediaMode streams, bool fallback)
    {
        bool usedFallback = false;
        string path = FullPath(file);
        (long Length, long LastWriteTicks)? stamp = Stamp(path);
        (long Id, long Version) decoderStamp = (decoders.CacheId, decoders.Version);
        OpenKey key = stamp is { } known
            ? new OpenKey(path, known.Length, known.LastWriteTicks, streams, decoderStamp.Id, decoderStamp.Version)
            : default;
        if (stamp is not null && Lookup(key) is { } remembered) return remembered;

        Exception? failure = null;
        Opened opened = TryOpen(decoders, file, streams, ref failure);
        if (!opened.IsOpen && fallback && streams != MediaMode.AudioVideo)
        {
            usedFallback = true;
            opened = TryOpen(decoders, file, MediaMode.AudioVideo, ref failure);
        }

        if (!opened.IsOpen)
        {
            if (failure is not null) s_logger.LogWarning(failure, "A media file of an export could not be opened.");
            return opened;
        }

        // Do not remember what a file opened as while the file or the decoders changed, or what only another stream request
        // opened, as that would answer the request differently than opening it does.
        if (stamp is { } before
            && Stamp(path) == before
            && (decoders.CacheId, decoders.Version) == decoderStamp
            && (!usedFallback || !opened.Has(streams)))
        {
            Remember(key, opened);
        }

        return opened;
    }

    private static Opened TryOpen(DecoderRegistry decoders, string file, MediaMode streams, ref Exception? failure)
    {
        try
        {
            using MediaReader? reader = decoders.OpenMediaFile(file, new MediaOptions(streams));
            return reader is null ? default : new Opened(true, reader.HasVideo, reader.HasAudio);
        }
        catch (Exception ex)
        {
            failure = ex;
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

    // Size and date, as the file is on the drive now. Null when the file is not there or cannot be asked.
    private static (long Length, long LastWriteTicks)? Stamp(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? (info.Length, info.LastWriteTimeUtc.Ticks) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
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
