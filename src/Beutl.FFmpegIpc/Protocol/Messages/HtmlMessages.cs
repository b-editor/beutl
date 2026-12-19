namespace Beutl.FFmpegIpc.Protocol.Messages;

// The messages of the HTML page renderer (Beutl.CefWorker). The transport, the envelope and the shared memory are the
// ones the FFmpeg worker uses; only the messages differ.

/// <summary>Opens a page for rendering. The worker serves <see cref="RootDirectory"/> as the page's origin.</summary>
public sealed class HtmlOpenPageRequest
{
    /// <summary>The folder of the page; the page can read what is inside it and nothing else.</summary>
    public string RootDirectory { get; set; } = "";

    /// <summary>The page's HTML file relative to <see cref="RootDirectory"/>, with <c>/</c> separators.</summary>
    public string EntryFile { get; set; } = "index.html";

    /// <summary>The size the page lays out at, in CSS pixels.</summary>
    public int Width { get; set; }

    public int Height { get; set; }

    /// <summary>The ratio of the frame's pixels to CSS pixels, which follows the scene's render scale.</summary>
    public float DeviceScaleFactor { get; set; } = 1f;

    /// <summary>
    /// The values of the page's variables as a JSON object, as <c>window.__hfVariables</c> holds them; null or empty for none.
    /// </summary>
    public string? VariablesJson { get; set; }

    /// <summary>The shared memory the frames are written to, created by the host.</summary>
    public string BufferName { get; set; } = "";

    public long BufferCapacity { get; set; }

    public int ReadyTimeoutMilliseconds { get; set; } = 15000;

    public int FrameTimeoutMilliseconds { get; set; } = 30000;
}

public sealed class HtmlOpenPageResponse
{
    public int PageId { get; set; }

    /// <summary>Whether the page defines <c>window.__hf</c> with a <c>seek</c> function and a positive <c>duration</c>.</summary>
    public bool HasFrameContract { get; set; }

    /// <summary>The page's own length in seconds (<c>window.__hf.duration</c>), when it gives one.</summary>
    public double? Duration { get; set; }

    /// <summary>The <c>data-composition-variables</c> attributes of the document, as a JSON array of their raw texts.</summary>
    public string? DeclarationsJson { get; set; }

    public int PixelWidth { get; set; }

    public int PixelHeight { get; set; }

    public double LoadMilliseconds { get; set; }

    public string[] Warnings { get; set; } = [];
}

public sealed class HtmlRenderFrameRequest
{
    public int PageId { get; set; }

    /// <summary>The time passed to <c>window.__hf.seek</c>, in seconds from the start of the page.</summary>
    public double Time { get; set; }

    /// <summary>
    /// The values of the variables for this frame, as a JSON object. When they differ from the ones the page was loaded with, the page
    /// is loaded again; null leaves them as they are.
    /// </summary>
    public string? VariablesJson { get; set; }

    /// <summary>
    /// The <c>id</c> of the top-level timed clip of the composition to draw, and nothing else of the page; empty for the page without any
    /// of its clips; null for the whole page.
    /// </summary>
    public string? ClipId { get; set; }

    /// <summary>The place in the page's buffer the frame is written to, counted in frames.</summary>
    public int Slot { get; set; }
}

public sealed class HtmlRenderFrameResponse
{
    public int PageId { get; set; }

    public int Slot { get; set; }

    public int PixelWidth { get; set; }

    public int PixelHeight { get; set; }

    public double SeekMilliseconds { get; set; }

    public double PaintMilliseconds { get; set; }

    public double TotalMilliseconds { get; set; }

    public string[] Warnings { get; set; } = [];
}

public sealed class HtmlClosePageRequest
{
    public int PageId { get; set; }
}

public sealed class HtmlWorkerInfoResponse
{
    public string CefVersion { get; set; } = "";

    public string Platform { get; set; } = "";

    /// <summary>Whether Chromium's sandbox is on for the processes that run pages.</summary>
    public bool SandboxEnabled { get; set; }

    /// <summary>Why the sandbox is off, when it is.</summary>
    public string? SandboxNote { get; set; }
}
