using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Beutl.Composition;
using Beutl.Engine;

namespace Beutl.Media.Source;

/// <summary>
/// The page of an HTML clip: an HTML file, which a page that follows the HyperFrames contract draws from, and the folder
/// around it, which is all the page can reach.
/// </summary>
/// <remarks>
/// The reference is to the HTML file. A folder given where a file is expected stands for the <c>index.html</c> in it.
/// </remarks>
[JsonConverter(typeof(HtmlSourceJsonConverter))]
[SuppressResourceClassGeneration]
public sealed class HtmlSource : MediaSource
{
    /// <summary>The name of the file a folder stands for.</summary>
    public const string DefaultEntryFile = "index.html";

    /// <summary>Makes a source of an HTML file, or of the <c>index.html</c> of a folder.</summary>
    public static HtmlSource Open(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var source = new HtmlSource();
        source.ReadFrom(new Uri(Path.GetFullPath(path)));
        return source;
    }

    /// <summary>What is shown in place of what the file holds, such as an earlier text of it, or null for the file. Not saved.</summary>
    internal string? Text { get; set; }

    public override void ReadFrom(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (uri.IsFile && Directory.Exists(uri.LocalPath))
        {
            uri = new Uri(Path.Combine(Path.GetFullPath(uri.LocalPath), DefaultEntryFile));
        }

        Uri = uri;
    }

    internal override void InvalidateResourceCache()
    {
        // A reload is of the file, not of this source: every clip that shows it draws it again.
        if (HasUri && Uri is { IsFile: true } uri)
        {
            FileVersions.Invalidate(uri.LocalPath);
        }

        base.InvalidateResourceCache();
    }

    public override Resource ToResource(CompositionContext context)
    {
        var resource = new Resource();
        bool versionBumped = true;
        resource.Reconcile(this, context, ref versionBumped);
        return resource;
    }

    public new sealed class Resource : MediaSource.Resource
    {
        private Uri? _loadedUri;
        private long _stamp;

        /// <summary>The folder the page is served from, or null when the source is not a local file.</summary>
        public string? Folder { get; private set; }

        /// <summary>The HTML file in <see cref="Folder"/>.</summary>
        public string? EntryFile { get; private set; }

        /// <summary>What is shown in place of what the file holds, or null.</summary>
        internal string? Text { get; private set; }

        /// <summary>
        /// Names the state of the HTML file: it changes when the file is saved or a reload of it is asked for, and it is the same
        /// for every resource that shows the file in one state. A frame drawn before is not taken for one of now, and a resource
        /// that is made after the change does not start from a number that the pages of before were kept under. It is below zero for a
        /// text that is shown in place of the file.
        /// </summary>
        public long Revision { get; private set; }

        /// <summary>Whether the file is not there, or is not a local one.</summary>
        public bool IsOffline { get; private set; }

        public override void Reconcile(EngineObject obj, CompositionContext context, ref bool versionBumped)
        {
            base.Reconcile(obj, context, ref versionBumped);
            var source = (HtmlSource)obj;

            string? folder = null;
            string? entry = null;
            string? path = null;
            long stamp = 0;
            bool offline = true;
            if (source.HasUri && source.Uri is { IsFile: true } uri)
            {
                path = uri.LocalPath;
                folder = Path.GetDirectoryName(path);
                entry = Path.GetFileName(path);
                offline = source.Text is null;
                try
                {
                    var info = new FileInfo(path);
                    if (info.Exists)
                    {
                        stamp = HashCode.Combine(info.LastWriteTimeUtc.Ticks, info.Length);
                        offline = false;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                }
            }

            long revision = path is null ? 0 : source.Text is { } text ? FileVersions.Get(text) : FileVersions.Get(path, stamp);
            bool changed = !Equals(_loadedUri, source.HasUri ? source.Uri : null) || _stamp != stamp || ReloadRequested
                || offline != IsOffline || revision != Revision;
            if (!changed)
            {
                return;
            }

            _loadedUri = source.HasUri ? source.Uri : null;
            _stamp = stamp;
            Folder = folder;
            EntryFile = entry;
            Text = source.Text;
            IsOffline = offline;
            Revision = revision;
            Version++;
            versionBumped = true;
        }
    }

    /// <summary>
    /// Numbers the states of the HTML files of the process. The pages and frames that are kept for a clip are named by the file's
    /// revision, so the number has to belong to the file and not to the resource that happens to read it: a resource made after the
    /// file was edited would start from the number that the resource before it did, and take the old page and its frames for its own.
    /// </summary>
    private static class FileVersions
    {
        private static readonly Lock s_lock = new();
        private static readonly Dictionary<string, Entry> s_entries = new(StringComparer.Ordinal);
        private static long s_last;
        private static readonly ConditionalWeakTable<string, StrongBox<long>> s_texts = [];
        private static long s_lastText;

        // The same text has one number for as long as somebody holds it.
        public static long Get(string text) => s_texts.GetValue(text, static _ => new StrongBox<long>(Interlocked.Decrement(ref s_lastText))).Value;

        public static long Get(string path, long stamp)
        {
            lock (s_lock)
            {
                if (!s_entries.TryGetValue(path, out Entry? entry) || entry.Stamp != stamp)
                {
                    s_entries[path] = entry = new Entry(stamp, ++s_last);
                }

                return entry.Revision;
            }
        }

        public static void Invalidate(string path)
        {
            lock (s_lock)
            {
                if (s_entries.TryGetValue(path, out Entry? entry))
                {
                    s_entries[path] = entry with { Revision = ++s_last };
                }
            }
        }

        private sealed record Entry(long Stamp, long Revision);
    }
}
