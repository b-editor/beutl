namespace Beutl.CefWorker.Hosting;

/// <summary>A frame that the worker left in a texture of the GPU for the host to open.</summary>
/// <param name="Handle">What the host opens it by: the id of an IOSurface (macOS), or an NT handle that is already the host's own (Windows).</param>
/// <param name="RowBytes">The distance between two rows of the texture in bytes.</param>
internal readonly record struct SharedTextureFrame(ulong Handle, int Width, int Height, int RowBytes);

/// <summary>
/// Makes frames that CEF draws on the GPU (<c>OnAcceleratedPaint</c>) available to the host without reading them into memory.
/// </summary>
/// <remarks>
/// CEF lends its texture for the length of the callback and then draws into it again, so a frame that is kept is a copy, made on the
/// GPU, in a texture that the host can open. Everything here runs inside the callback, on CEF's thread.
/// </remarks>
internal interface ISharedTextureExporter : IDisposable
{
    /// <summary>What the host is told the textures are, as <c>HtmlOpenPageResponse.SharedTextureKind</c> says it.</summary>
    string Kind { get; }

    /// <summary>Copies the frame in <paramref name="info"/> (the <c>cef_accelerated_paint_info_t</c> of this system) into a new texture.</summary>
    unsafe bool TryExport(void* info, out SharedTextureFrame frame, out string? failure);

    /// <summary>
    /// Lets go of the textures that were made for the host. The host opens a texture before it asks for the next frame, so that is when
    /// this is called: a texture that the host holds is the host's own by then, and one that nobody holds is gone.
    /// </summary>
    void ReleaseExported();

    /// <summary>
    /// Reads the frame in <paramref name="info"/> into memory, as <c>OnPaint</c> would have given it: BGRA, premultiplied, with
    /// <c>width * 4</c> bytes to a row. For a frame that could not be exported, and for a host that asked for pixels.
    /// </summary>
    unsafe bool TryReadPixels(
        void* info,
        void* destination,
        long capacity,
        out int width,
        out int height,
        out string? failure
    );
}

internal static class SharedTextureExporters
{
    /// <summary>
    /// Makes the exporter fail the way a test asks for (<c>export</c>: no texture is ever made; <c>unopenable</c>: the texture is made
    /// and named wrongly, as a host that cannot open it would see). It is what the tests of the fallbacks stand on.
    /// </summary>
    public const string TestFailureVariable = "BEUTL_CEF_TEST_SHARED_TEXTURE_FAILURE";

    /// <summary>
    /// Names a file that the exporter notes each frame it is asked to copy (<c>export</c>) or to read into memory (<c>read</c>) in, a line
    /// each. It is what the tests of which of the browser's frames are kept stand on.
    /// </summary>
    public const string TestExportLogVariable = "BEUTL_CEF_TEST_SHARED_TEXTURE_LOG";

    /// <summary>
    /// Opens the exporter of this system, or says why there is none: where CEF gives no textures to the worker, frames come to
    /// <c>OnPaint</c> as before.
    /// </summary>
    public static ISharedTextureExporter? TryCreate(out string? note)
    {
        if (Volatile.Read(ref s_unusable) is { } reason)
        {
            note = reason;
            return null;
        }

        ISharedTextureExporter? exporter;
        if (OperatingSystem.IsMacOS())
        {
            exporter = MacSharedTextureExporter.TryCreate(out note);
        }
        else if (OperatingSystem.IsWindows())
        {
            exporter = WinSharedTextureExporter.TryCreate(CefHost.HostProcessId, out note);
        }
        else
        {
            note =
                "CEF draws without the GPU on this system (the worker starts it with a software compositor), so it gives no textures.";
            return null;
        }

        return exporter is not null ? WithTestSeams(exporter) : null;
    }

    private static string? s_unusable;

    /// <summary>
    /// Says that this system's textures do not work for this worker, as when CEF's texture cannot be opened on the device the worker
    /// made: the pages opened from now on take their frames in memory, since a page that is opened for textures could not even be read.
    /// </summary>
    public static void MarkUnusable(string reason) => Volatile.Write(ref s_unusable, reason);

    // How the tests make the exporter fail, and see what it was asked for, is the environment of the worker.
    private static ISharedTextureExporter WithTestSeams(ISharedTextureExporter exporter)
    {
        string? mode = Environment.GetEnvironmentVariable(TestFailureVariable);
        string? log = Environment.GetEnvironmentVariable(TestExportLogVariable);
        return mode is { Length: > 0 } || log is { Length: > 0 }
            ? new TestExporter(exporter, mode ?? "", log)
            : exporter;
    }

    private sealed class TestExporter(ISharedTextureExporter inner, string mode, string? log) : ISharedTextureExporter
    {
        public string Kind => inner.Kind;

        public unsafe bool TryExport(void* info, out SharedTextureFrame frame, out string? failure)
        {
            Note("export");
            if (mode == "export")
            {
                frame = default;
                failure = "A failure that a test asked for.";
                return false;
            }

            bool exported = inner.TryExport(info, out frame, out failure);
            if (exported && mode == "unopenable")
            {
                // An id that no surface has: what a host sees when the surface is gone by the time it looks.
                frame = frame with { Handle = uint.MaxValue };
            }

            return exported;
        }

        public unsafe bool TryReadPixels(
            void* info,
            void* destination,
            long capacity,
            out int width,
            out int height,
            out string? failure
        )
        {
            Note("read");
            return inner.TryReadPixels(info, destination, capacity, out width, out height, out failure);
        }

        public void ReleaseExported() => inner.ReleaseExported();

        public void Dispose() => inner.Dispose();

        private void Note(string what)
        {
            if (log is { Length: > 0 })
            {
                File.AppendAllText(log, what + "\n");
            }
        }
    }
}
