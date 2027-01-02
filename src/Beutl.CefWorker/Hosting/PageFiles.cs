using System.Net;
using System.Text;
using Beutl.CefWorker.Interop;

namespace Beutl.CefWorker.Hosting;

/// <summary>
/// The files of a page, served as <c>https://hc-&lt;id&gt;.invalid/</c> without a network: the page behaves as if a web server
/// delivered its folder, so scripts can fetch their neighbours and load modules, and nothing outside the folder is reachable.
/// </summary>
/// <remarks>
/// Every page has an origin of its own, and so storage, cookies and service workers of its own: what one page keeps is not
/// there for another, nor for the same page the next time it is opened, which also keeps a frame from depending on what
/// was drawn before it. The names are in the reserved <c>.invalid</c> top-level domain, which never resolves, and differ in
/// their registrable part, so no two pages are of one site either.
/// </remarks>
internal sealed class PageFiles
{
    public PageFiles(string rootDirectory, string entryFile)
        : this(rootDirectory, entryFile, Guid.NewGuid().ToString("N"))
    {
    }

    public PageFiles(string rootDirectory, string entryFile, string id)
    {
        RootDirectory = Path.GetFullPath(rootDirectory);
        EntryFile = entryFile;
        Host = "hc-" + id + ".invalid";
        Origin = "https://" + Host;
    }

    /// <summary>The host the page's folder is served under.</summary>
    public string Host { get; }

    public string Origin { get; }

    public string RootDirectory { get; }

    /// <summary>The path of the page's HTML file relative to the folder, with <c>/</c> separators.</summary>
    public string EntryFile { get; }

    /// <summary>What the page loads in place of what <see cref="EntryFile"/> holds, or null for the file itself.</summary>
    public string? EntryText { get; init; }

    public string EntryUrl => Origin + "/" + string.Join('/', EntryFile.Split('/').Select(Uri.EscapeDataString));

    public bool IsPageUrl(string? url)
        => url is not null && url.StartsWith(Origin + "/", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Where the picture that the host hands a render as what is behind the clips is served, while that render lasts. It is a name of no
    /// file: the page's folder is not written to, and a file of the folder with this name is never served.
    /// </summary>
    public const string BackdropPath = "/.beutl-backdrop";

    public string BackdropUrl => Origin + BackdropPath;

    public bool IsBackdropUrl(string? url)
        => url is not null
           && url.StartsWith(BackdropUrl, StringComparison.OrdinalIgnoreCase)
           && (url.Length == BackdropUrl.Length || url[BackdropUrl.Length] is '?' or '#');

    /// <summary>
    /// Maps a URL of the page's origin to a file inside the folder.
    /// </summary>
    /// <returns>The full path, or null when the URL names nothing that the page may read.</returns>
    public string? Resolve(string url)
    {
        // The origin, whole: the scheme, the host and the port.
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.Host, Host, StringComparison.OrdinalIgnoreCase)
            || !uri.IsDefaultPort)
        {
            return null;
        }

        string relative = WebUtility.UrlDecode(uri.AbsolutePath.Replace("+", "%2B", StringComparison.Ordinal)).TrimStart('/');
        if (relative.Length == 0)
        {
            relative = EntryFile;
        }

        string? full = Combine(relative);
        return full is not null && PathContainment.IsInside(RootDirectory, full) ? full : null;
    }

    /// <summary>What answers a request for a URL of the page's origin: the file that it names, or the text that stands for the page's HTML file.</summary>
    public FileResourceHandler Open(string url)
    {
        string? path = Resolve(url);
        return EntryText is { } text && path is not null && string.Equals(path, Combine(EntryFile), StringComparison.Ordinal)
            ? new FileResourceHandler(path, text)
            : new FileResourceHandler(path);
    }

    // The parts of a URL's path are told apart by forward slashes only. What would make Path.Combine take a part for a path of
    // its own, or the file system look somewhere else, is refused here, before any of it is looked at: on Windows a backslash,
    // a colon (a drive, a stream, \\?\ and \\.\ paths) and the characters no name has; everywhere a part that climbs, and a NUL,
    // which ends a path in the operating system's calls.
    private string? Combine(string relative)
    {
        var parts = new List<string>();
        foreach (string part in relative.Split('/'))
        {
            if (part.Length == 0 || part == ".")
            {
                continue;
            }

            if (part == ".." || part.Contains('\0')
                || (OperatingSystem.IsWindows() && part.IndexOfAny(s_windowsForbidden) >= 0))
            {
                return null;
            }

            parts.Add(part);
        }

        if (parts.Count == 0)
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(Path.Combine([RootDirectory, .. parts]));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static readonly char[] s_windowsForbidden = ['\\', ':', '<', '>', '"', '|', '?', '*'];

    /// <summary>The media type a browser needs to run a file of that name.</summary>
    public static string GetMimeType(string path)
    {
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".html" or ".htm" => "text/html",
            ".js" or ".mjs" or ".cjs" => "text/javascript",
            ".css" => "text/css",
            ".json" or ".map" => "application/json",
            ".svg" => "image/svg+xml",
            ".png" => "image/png",
            ".apng" => "image/apng",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".avif" => "image/avif",
            ".ico" => "image/x-icon",
            ".bmp" => "image/bmp",
            ".woff" => "font/woff",
            ".woff2" => "font/woff2",
            ".ttf" => "font/ttf",
            ".otf" => "font/otf",
            ".mp4" or ".m4v" => "video/mp4",
            ".webm" => "video/webm",
            ".ogv" => "video/ogg",
            ".mp3" => "audio/mpeg",
            ".wav" => "audio/wav",
            ".ogg" or ".oga" => "audio/ogg",
            ".m4a" => "audio/mp4",
            ".txt" => "text/plain",
            ".xml" => "application/xml",
            ".wasm" => "application/wasm",
            ".glb" => "model/gltf-binary",
            ".gltf" => "model/gltf+json",
            _ => "application/octet-stream",
        };
    }

}

/// <summary>Decides whether a path, links followed, stays inside a folder.</summary>
internal static class PathContainment
{
    // Both paths are put into the spelling the file system has for them, links followed, before one is compared with the
    // other, so that neither a link nor a difference of case or of the form of a name takes a path out or into the folder.
    public static bool IsInside(string root, string path)
    {
        try
        {
            string rootFull = Path.GetFullPath(root);
            string pathFull = Path.GetFullPath(path);

            // What is not even by its spelling below the folder is outside, and nothing is looked at to tell: resolving a path
            // goes to the file system, and for a name on another machine, to that machine.
            string prefix = Path.TrimEndingDirectorySeparator(rootFull) + Path.DirectorySeparatorChar;
            if (!pathFull.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(Path.TrimEndingDirectorySeparator(pathFull), Path.TrimEndingDirectorySeparator(rootFull), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return FilePathComparison.IsSameOrDescendant(rootFull, pathFull);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }
}

/// <summary>Answers a request for a file of the page with the file, and gives every response a policy that keeps the page off the network.</summary>
internal sealed unsafe class FileResourceHandler : CefHandler<cef_resource_handler_t>, IDisposable
{
    // A page lays itself out and draws with scripts and styles of its own, so those stay allowed; what it may not do is
    // reach anything but its own files. Browsers that ignore a header still meet the request filter.
    private const string ContentSecurityPolicy =
        "default-src 'self' data: blob: 'unsafe-inline' 'unsafe-eval'; connect-src 'self' data: blob:; " +
        "frame-src 'self' data: blob:; worker-src 'self' blob:; form-action 'none'; base-uri 'self'";

    private readonly string? _path;
    private readonly string? _text;
    private readonly PageBackdrop? _backdrop;
    private readonly Lock _streamGate = new();
    private Stream? _stream;
    private bool _backdropLeased;
    private long _length;
    private int _status = 200;

    /// <param name="path">The file, or null for one that is not there.</param>
    /// <param name="text">What to answer with in place of what the file holds.</param>
    public FileResourceHandler(string? path, string? text = null)
    {
        _path = path;
        _text = text;
    }

    /// <summary>Answers with the picture that was handed over as what is behind the clips, holding a lease on its shared memory while open.</summary>
    public FileResourceHandler(PageBackdrop backdrop)
    {
        _backdrop = backdrop;
    }

    public void Dispose() => CloseStream();

    protected override void Fill(cef_resource_handler_t* native)
    {
        native->open = &Open;
        native->get_response_headers = &GetResponseHeaders;
        native->read = &Read;
        native->cancel = &Cancel;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Open(cef_resource_handler_t* self, cef_request_t* request, int* handleRequest, cef_callback_t* callback)
    {
        try
        {
            FileResourceHandler handler = Of<FileResourceHandler>(self);
            *handleRequest = 1;
            handler.OpenFile();
            return 1;
        }
        catch (Exception ex)
        {
            WorkerLog.Error("CEF FileResourceHandler.Open failed.", ex);
            if (handleRequest != null)
            {
                *handleRequest = 0;
            }

            return 0;
        }
        finally
        {
            // Both are references CEF gave to this call; the request is answered at once, so the callback is never used.
            CefObjects.Release(callback);
            CefObjects.Release(request);
        }
    }

    internal void OpenFile()
    {
        lock (_streamGate)
        {
            if (_backdrop is { } backdrop)
            {
                if (backdrop.TryAcquireLease(out nint leasedPointer))
                {
                    try
                    {
                        _stream = new UnmanagedMemoryStream((byte*)leasedPointer, backdrop.Length, backdrop.Length, FileAccess.Read);
                        _backdropLeased = true;
                        _length = backdrop.Length;
                        return;
                    }
                    catch
                    {
                        backdrop.ReleaseLease();
                        throw;
                    }
                }

                _status = 404;
                _length = 0;
                return;
            }

            if (_text is not null)
            {
                // With a byte order mark the browser reads it as UTF-8, whatever the page says or leaves out.
                _stream = new MemoryStream([.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes(_text)]);
                _length = _stream.Length;
                return;
            }

            if (_path is not null && File.Exists(_path))
            {
                try
                {
                    _stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    _length = _stream.Length;
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            _status = 404;
            _length = 0;
        }
    }

    internal int ReadBytes(Span<byte> destination)
    {
        lock (_streamGate)
        {
            if (_stream is null)
            {
                return 0;
            }

            try
            {
                int read = _stream.Read(destination);
                if (read == 0)
                {
                    CloseStreamUnlocked();
                }

                return read;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                CloseStreamUnlocked();
                return 0;
            }
        }
    }

    internal void CloseStream()
    {
        lock (_streamGate)
        {
            CloseStreamUnlocked();
        }
    }

    private void CloseStreamUnlocked()
    {
        Stream? stream = _stream;
        _stream = null;
        try
        {
            stream?.Dispose();
        }
        finally
        {
            if (_backdropLeased)
            {
                _backdropLeased = false;
                _backdrop?.ReleaseLease();
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void GetResponseHeaders(cef_resource_handler_t* self, cef_response_t* response, long* responseLength, cef_string_t* redirectUrl)
    {
        try
        {
            FileResourceHandler handler = Of<FileResourceHandler>(self);
            response->set_status(response, handler._status);
            using (var statusText = new ScopedCefString(handler._status == 200 ? "OK" : "Not Found"))
            {
                response->set_status_text(response, statusText.Pointer);
            }

            string mime = handler._backdrop is not null
                ? "application/octet-stream"
                : handler._path is null ? "text/plain" : PageFiles.GetMimeType(handler._path);
            using (var mimeType = new ScopedCefString(mime))
            {
                response->set_mime_type(response, mimeType.Pointer);
            }

            Header(response, "Content-Security-Policy", ContentSecurityPolicy);
            Header(response, "Cache-Control", "no-store");
            Header(response, "X-Content-Type-Options", "nosniff");
            *responseLength = handler._length;
        }
        catch (Exception ex)
        {
            WorkerLog.Error("CEF FileResourceHandler.GetResponseHeaders failed.", ex);
            if (responseLength != null)
            {
                *responseLength = 0;
            }
        }
        finally
        {
            CefObjects.Release(response);
        }
    }

    private static void Header(cef_response_t* response, string name, string value)
    {
        using var headerName = new ScopedCefString(name);
        using var headerValue = new ScopedCefString(value);
        response->set_header_by_name(response, headerName.Pointer, headerValue.Pointer, 1);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Read(cef_resource_handler_t* self, void* dataOut, int bytesToRead, int* bytesRead, cef_resource_read_callback_t* callback)
    {
        try
        {
            FileResourceHandler handler = Of<FileResourceHandler>(self);
            *bytesRead = 0;
            if (bytesToRead <= 0)
            {
                return 0;
            }

            int read = handler.ReadBytes(new Span<byte>(dataOut, bytesToRead));
            *bytesRead = read;
            return read > 0 ? 1 : 0;
        }
        catch (Exception ex)
        {
            WorkerLog.Error("CEF FileResourceHandler.Read failed.", ex);
            if (bytesRead != null)
            {
                *bytesRead = 0;
            }

            return 0;
        }
        finally
        {
            // The data is read at once, so the callback that would answer later is never used.
            CefObjects.Release(callback);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Cancel(cef_resource_handler_t* self)
    {
        try
        {
            Of<FileResourceHandler>(self).CloseStream();
        }
        catch (Exception ex)
        {
            WorkerLog.Error("CEF FileResourceHandler.Cancel failed.", ex);
        }
    }
}
