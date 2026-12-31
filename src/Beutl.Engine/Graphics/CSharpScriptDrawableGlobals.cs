using Beutl.Graphics.Effects;
using Beutl.Scripting;

namespace Beutl.Graphics;

/// <summary>The drawing state of a script drawable.</summary>
public sealed class CSharpScriptDrawableGlobals : CSharpScriptGlobals
{
    internal CSharpScriptDrawableGlobals(ScriptTimeline timeline, Size size, CSharpScriptCanvas canvas,
        IReadOnlyList<ScriptParameter.Resource> parameters)
        : base(timeline.Progress, timeline.Duration, timeline.Time)
    {
        Width = size.Width;
        Height = size.Height;
        Canvas = canvas;
        Parameters = parameters;
    }

    public float Width { get; }

    public float Height { get; }

    public CSharpScriptCanvas Canvas { get; }
}
