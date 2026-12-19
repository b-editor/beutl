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

    public override void ReadFrom(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (uri.IsFile && Directory.Exists(uri.LocalPath))
        {
            uri = new Uri(Path.Combine(Path.GetFullPath(uri.LocalPath), DefaultEntryFile));
        }

        Uri = uri;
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

        /// <summary>
        /// Changes when the HTML file is saved or a reload is asked for, so a frame drawn before is not taken for one of now.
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
            long stamp = 0;
            bool offline = true;
            if (source.HasUri && source.Uri is { IsFile: true } uri)
            {
                string path = uri.LocalPath;
                folder = Path.GetDirectoryName(path);
                entry = Path.GetFileName(path);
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

            bool changed = !Equals(_loadedUri, source.HasUri ? source.Uri : null) || _stamp != stamp || ReloadRequested
                || offline != IsOffline;
            if (!changed)
            {
                return;
            }

            _loadedUri = source.HasUri ? source.Uri : null;
            _stamp = stamp;
            Folder = folder;
            EntryFile = entry;
            IsOffline = offline;
            Revision++;
            Version++;
            versionBumped = true;
        }
    }
}
