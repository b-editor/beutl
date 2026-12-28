using Beutl.Animation;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics.Shapes;
using Beutl.Media;

namespace Beutl.Editor.Services;

// The box that a text is kept in, for what edits it.
internal static class TextBoxes
{
    // The part of the frame inside the margins that broadcasters keep free of text.
    private const float LineShare = 0.9f;
    private const float ExtentShare = 0.3f;

    // The property that says how long the lines are, or null for a text that is not wrapped.
    public static IExpressionProperty<float>? FindLineLength(TextBlock text, CompositionContext context)
        => text.Wrapping.Evaluate(context) == TextWrapping.None ? null
            : text.WritingMode.Evaluate(context) == WritingMode.VerticalRl ? text.BoxHeight
            : text.BoxWidth;

    // Whether property, a number of the box, has an effect on the text.
    public static bool IsUsed(TextBlock text, IProperty property, CompositionContext context)
        => ReferenceEquals(property, FindLineLength(text, context))
            || text.Wrapping.Evaluate(context) switch
            {
                TextWrapping.ShrinkToBox => !ReferenceEquals(property, text.MaxLines),
                TextWrapping.ShrinkToLines => ReferenceEquals(property, text.MaxLines),
                _ => false,
            };

    public static float GetLineLength(int frameLength) => MathF.Round(frameLength * LineShare);

    // Fits the numbers that wrapping uses to the frame, unless they have been set before.
    public static void FitToFrame(TextBlock text, TextWrapping wrapping, PixelSize frame, CompositionContext context)
    {
        if (wrapping == TextWrapping.None) return;

        bool vertical = text.WritingMode.Evaluate(context) == WritingMode.VerticalRl;
        Set(vertical ? text.BoxHeight : text.BoxWidth, GetLineLength(vertical ? frame.Height : frame.Width));
        if (wrapping == TextWrapping.ShrinkToBox)
            Set(vertical ? text.BoxWidth : text.BoxHeight, MathF.Round((vertical ? frame.Width : frame.Height) * ExtentShare));

        static void Set(IExpressionProperty<float> property, float value)
        {
            if (property.Value == property.DefaultValue && !property.HasExpression && property.GetPropertyAnimation() is null)
                property.Value = value;
        }
    }
}
