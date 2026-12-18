using Beutl.Graphics.Effects;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Scripting;

namespace Beutl.Graphics;

/// <summary>The drawing state and the evaluated, named parameters of a script drawable.</summary>
public sealed class CSharpScriptDrawableGlobals : CSharpScriptGlobals
{
    private readonly IReadOnlyList<ScriptParameter.Resource> _parameters;

    internal CSharpScriptDrawableGlobals(ScriptTimeline timeline, Size size, CSharpScriptCanvas canvas,
        IReadOnlyList<ScriptParameter.Resource> parameters)
        : base(timeline.Progress, timeline.Duration, timeline.Time)
    {
        Width = size.Width;
        Height = size.Height;
        Canvas = canvas;
        _parameters = parameters;
    }

    public float Width { get; }

    public float Height { get; }

    public CSharpScriptCanvas Canvas { get; }

    public float Number(string name) => Find<NumberScriptParameter.Resource>(name, "number").Value;

    public Color Color(string name) => Find<ColorScriptParameter.Resource>(name, "color").Value;

    public Point Point(string name) => Find<PointScriptParameter.Resource>(name, "point").Value;

    public bool Flag(string name) => Find<BooleanScriptParameter.Resource>(name, "boolean").Value;

    public string Text(string name) => Find<TextScriptParameter.Resource>(name, "text").Value;

    public ImageSource.Resource? Image(string name) => Find<ImageScriptParameter.Resource>(name, "image").Value;

    private T Find<T>(string name, string kind) where T : ScriptParameter.Resource
    {
        foreach (ScriptParameter.Resource parameter in _parameters)
        {
            if (parameter is T typed && typed.Name == name) return typed;
        }

        throw new InvalidOperationException($"No {kind} script parameter named '{name}' was found.");
    }
}
