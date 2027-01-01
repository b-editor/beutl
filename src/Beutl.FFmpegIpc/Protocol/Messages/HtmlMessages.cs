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

    /// <summary>What the page loads in place of what <see cref="EntryFile"/> holds, or null for the file itself.</summary>
    public string? EntryText { get; set; }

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

    /// <summary>
    /// Whether the host takes the frames as textures of the GPU where the worker can make them (<see cref="HtmlOpenPageResponse.SharedTextureKind"/>
    /// says whether it does). Without it every frame is written to the shared memory.
    /// </summary>
    public bool AllowSharedTextures { get; set; }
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

    /// <summary>
    /// How the worker hands over the frames of this page when it can: <c>iosurface</c>, or null when every frame is written to the
    /// shared memory (the host did not ask, or this system or the browser's settings give no textures).
    /// </summary>
    public string? SharedTextureKind { get; set; }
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

    /// <summary>
    /// The <c>id</c>s of the top-level timed clips to draw together, and nothing else of the page besides the page itself when
    /// <see cref="IncludePage"/> is set. When this is not null it says what to draw and <see cref="ClipId"/> is not read: a render of one
    /// part of the page is the same as it was asked for with that clip id.
    /// </summary>
    public string[]? ClipIds { get; set; }

    /// <summary>With <see cref="ClipIds"/>: whether the page without its clips is drawn as well.</summary>
    public bool IncludePage { get; set; }

    /// <summary>The place in the page's buffer the frame is written to, counted in frames.</summary>
    public int Slot { get; set; }

    /// <summary>
    /// Writes the frame to the shared memory even where the page hands frames over as textures, for a host that could not open the one it
    /// was given.
    /// </summary>
    public bool RequirePixels { get; set; }

    /// <summary>
    /// The place in the page's buffer, counted in frames, where the host left the picture that goes behind the clips of this render, as
    /// unmultiplied RGBA in sRGB, row by row from the top. Read only with <see cref="BackdropWidth"/>.
    /// </summary>
    public int BackdropSlot { get; set; }

    /// <summary>
    /// The size of that picture in pixels, which is the size of a frame of the page; 0 for a render with nothing behind the clips, which is
    /// how every render is asked for but the ones that read what Beutl drew under the page.
    /// </summary>
    public int BackdropWidth { get; set; }

    public int BackdropHeight { get; set; }

    /// <summary>
    /// The stamp of a frame of this page that the host still holds, which it draws again if the page changed and does not if it did not:
    /// the render of the same parts of the page with the same variables, at a time when the page is as it was, is that frame. 0 draws.
    /// </summary>
    public long Since { get; set; }
}

/// <summary>A frame that the worker left in a texture of the GPU, which the host opens by its handle.</summary>
public sealed class HtmlSharedTextureDescription
{
    /// <summary>The id of the IOSurface, for the kind <c>iosurface</c>.</summary>
    public ulong Handle { get; set; }

    public int Width { get; set; }

    public int Height { get; set; }

    /// <summary>The distance between two rows in bytes.</summary>
    public int RowBytes { get; set; }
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

    /// <summary>
    /// Where the frame is, when the worker left it in a texture of the GPU. Null means the pixels are in the page's shared memory, as
    /// on the path that every system has.
    /// </summary>
    public HtmlSharedTextureDescription? SharedTexture { get; set; }

    /// <summary>
    /// What names this frame in a later <see cref="HtmlRenderFrameRequest.Since"/>; 0 when the page cannot tell, at this time, whether it
    /// has changed since: it has a canvas, a video, an animation that runs on its own, or anything else that moves without the page's seek.
    /// </summary>
    public long Stamp { get; set; }

    /// <summary>
    /// The page is as it was when it drew the frame of <see cref="HtmlRenderFrameRequest.Since"/>, so nothing was drawn, and that frame is the
    /// frame of this request.
    /// </summary>
    public bool Unchanged { get; set; }

    /// <summary>
    /// The page's own length in seconds (<c>window.__hf.duration</c>) as it says it after the seek of this request, or null when it gives
    /// none. A page reads its variables while it loads, so one that is asked with a new set of them loads again, and its length can be
    /// another: this is the length for the variables of the request, which <see cref="HtmlOpenPageResponse.Duration"/> is for the variables
    /// the page was opened with. Every request that seeks the page says it, one that draws nothing as well.
    /// </summary>
    public double? Duration { get; set; }

    /// <summary>Whether the page still offers a seek and a positive duration. Older workers omit this.</summary>
    public bool? HasFrameContract { get; set; }
}

/// <summary>Asks where the browser lays out some clips of a composition at one time, without drawing anything.</summary>
public sealed class HtmlMeasureClipsRequest
{
    public int PageId { get; set; }

    /// <summary>The time passed to <c>window.__hf.seek</c> before the clips are measured.</summary>
    public double Time { get; set; }

    /// <summary>The variables for this time, as for <see cref="HtmlRenderFrameRequest.VariablesJson"/>.</summary>
    public string? VariablesJson { get; set; }

    /// <summary>The <c>id</c> of each element to measure.</summary>
    public string[] ClipIds { get; set; } = [];
}

public sealed class HtmlMeasureClipsResponse
{
    public int PageId { get; set; }

    public HtmlMeasuredClip[] Clips { get; set; } = [];

    public string[] Warnings { get; set; } = [];

    /// <summary>The page's own length after the seek of this request, as <see cref="HtmlRenderFrameResponse.Duration"/> says it.</summary>
    public double? Duration { get; set; }

    /// <summary>Whether the page still offers a seek and a positive duration. Older workers omit this.</summary>
    public bool? HasFrameContract { get; set; }
}

/// <summary>Where the browser puts one element, and what it does to it that a timeline cannot do.</summary>
public sealed class HtmlMeasuredClip
{
    public string ClipId { get; set; } = "";

    /// <summary>Whether the page has an element with this id.</summary>
    public bool Found { get; set; }

    /// <summary>The element's tag in lower case.</summary>
    public string Tag { get; set; } = "";

    /// <summary>Whether the element is shown at this time: it is displayed, visible, and not fully transparent.</summary>
    public bool Visible { get; set; }

    /// <summary>
    /// The element's border box, as <c>[left, top, width, height]</c> in CSS pixels of the page, before the element's own transform.
    /// </summary>
    public double[] Box { get; set; } = [];

    /// <summary>
    /// The element's own transform about its transform origin, with the position of its box, as the six numbers
    /// <c>[a, b, c, d, e, f]</c> that take a point of the border box (counted from its top left corner) to a point of the page.
    /// </summary>
    public double[] Matrix { get; set; } = [1, 0, 0, 1, 0, 0];

    /// <summary>The content box inside the border box, as <c>[left, top, width, height]</c>, from its top left corner.</summary>
    public double[] Content { get; set; } = [];

    /// <summary>The computed <c>object-fit</c>, which says where the picture is inside the content box.</summary>
    public string ObjectFit { get; set; } = "";

    /// <summary>The computed <c>object-position</c>.</summary>
    public string ObjectPosition { get; set; } = "";

    /// <summary>The opacity of the element times the opacity of everything it is inside.</summary>
    public double Opacity { get; set; } = 1;

    /// <summary>The size of the picture the browser has loaded, or 0 when it has none, as a video that it cannot decode.</summary>
    public double NaturalWidth { get; set; }

    public double NaturalHeight { get; set; }

    /// <summary>What the element or what it is inside does that cannot be done by a position, a size, an opacity and a 2D transform.</summary>
    public string[] Unsupported { get; set; } = [];
}

public sealed class HtmlClosePageRequest
{
    public int PageId { get; set; }
}

/// <summary>Asks an open page what it knows of its clips at a time, which takes a seek and no paint.</summary>
public sealed class HtmlQueryPageRequest
{
    public int PageId { get; set; }

    /// <summary>The time the page is put at before it is asked, in seconds from the start of the page.</summary>
    public double Time { get; set; }

    /// <summary>As in <see cref="HtmlRenderFrameRequest.VariablesJson"/>.</summary>
    public string? VariablesJson { get; set; }

    /// <summary>
    /// Also asks for what each clip's style does to what is behind it: its <c>mix-blend-mode</c>, its <c>backdrop-filter</c>, where its box
    /// is and what is in it that does the same. It costs a read of the computed style of the clip and of what is in it.
    /// </summary>
    public bool IncludeStyles { get; set; }
}

public sealed class HtmlQueryPageResponse
{
    public int PageId { get; set; }

    /// <summary>What the page says of each top-level timed clip that it paints, from the lowest.</summary>
    public HtmlClipFact[] Clips { get; set; } = [];

    /// <summary>The page's own length after the seek of this request, as <see cref="HtmlRenderFrameResponse.Duration"/> says it.</summary>
    public double? Duration { get; set; }

    /// <summary>Whether the page still offers a seek and a positive duration. Older workers omit this.</summary>
    public bool? HasFrameContract { get; set; }
}

/// <summary>What a page says of one of its top-level timed clips.</summary>
public sealed class HtmlClipFact
{
    /// <summary>The <c>id</c> of the clip.</summary>
    public string Id { get; set; } = "";

    /// <summary>
    /// Where the browser paints the clip among the clips of the page that it paints at all: 1 for the lowest, so that a clip with a
    /// greater number is painted above one with a smaller number. It counts the page's stacking contexts and z-indexes, and the order of
    /// the document for clips that are in one stacking context. 0 for a clip that the page has and that paints nothing. A clip that the
    /// page does not have is not listed.
    /// </summary>
    public int PaintOrder { get; set; }

    /// <summary>Whether the fields below are there: the request asked for the styles, and the clip's element was found.</summary>
    public bool Styled { get; set; }

    /// <summary>The computed <c>mix-blend-mode</c> of the clip's element, such as <c>multiply</c>; <c>normal</c> when it has none.</summary>
    public string MixBlendMode { get; set; } = "normal";

    /// <summary>The computed <c>backdrop-filter</c> of the clip's element, such as <c>blur(8px)</c>; empty when it has none.</summary>
    public string BackdropFilter { get; set; } = "";

    /// <summary>The computed <c>opacity</c> of the clip's element.</summary>
    public double Opacity { get; set; } = 1;

    /// <summary>The border box of the clip's element as <c>[left, top, width, height]</c> in CSS pixels of the page.</summary>
    public double[] Box { get; set; } = [];

    /// <summary>
    /// The corner radii of the border box in CSS pixels, as <c>[horizontal, vertical]</c> of the top left, top right, bottom right and
    /// bottom left corners, in that order.
    /// </summary>
    public double[] Radii { get; set; } = [];

    /// <summary>Whether the clip's element is a stacking context, which keeps the <c>mix-blend-mode</c> of what is in it inside it.</summary>
    public bool StackingContext { get; set; }

    /// <summary>
    /// Whether the clip's element is a backdrop root (it has a filter, an opacity below 1, a mask, a clip path, a backdrop filter or a blend
    /// mode, or says it will change one), which keeps the <c>backdrop-filter</c> of what is in it inside it.
    /// </summary>
    public bool BackdropRoot { get; set; }

    /// <summary>
    /// Whether the clip's element is turned or skewed or in 3D, so that its box is not the rectangle that the browser reports, or has a
    /// clip path or a mask, so that its area is not its box.
    /// </summary>
    public bool ShapedBox { get; set; }

    /// <summary>Whether something in the clip, not the clip's element itself, has a <c>mix-blend-mode</c>.</summary>
    public bool DescendantBlend { get; set; }

    /// <summary>Whether something in the clip, not the clip's element itself, has a <c>backdrop-filter</c>.</summary>
    public bool DescendantBackdrop { get; set; }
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
