using Beutl.Extensibility;
using Beutl.Graphics.Shapes;
using Beutl.Media;

namespace Beutl.Editor.Services.Captions;

/// <summary>
/// Creates the built-in text element used when no saved caption template is selected.
/// </summary>
public sealed class DefaultTextCaptionElementFactory : ICaptionElementFactory
{
    /// <summary>
    /// Initializes a factory that uses <paramref name="fontFamily"/> for every created caption.
    /// </summary>
    public DefaultTextCaptionElementFactory(FontFamily fontFamily)
    {
        ArgumentNullException.ThrowIfNull(fontFamily);
        FontFamily = fontFamily;
    }

    /// <summary>
    /// Gets the font family assigned to created captions.
    /// </summary>
    public FontFamily FontFamily { get; }

    public IReadOnlyList<ElementDescription> CreateElements(CaptionCue cue, CaptionElementContext context)
    {
        ArgumentNullException.ThrowIfNull(cue);
        ArgumentNullException.ThrowIfNull(context);

        return
        [
            context.CreateDescription(
                cue,
                () => CreateText(cue, context.FrameSize)),
        ];
    }

    private TextBlock CreateText(CaptionCue cue, PixelSize? frame)
    {
        var text = new TextBlock
        {
            Text = { Value = CaptionTextUtilities.ToTextObjectText(cue.Text) },
            Size = { Value = 48 },
            FontFamily = { Value = FontFamily },
            AlignmentX = { Value = AlignmentX.Center },
            AlignmentY = { Value = AlignmentY.Center },
        };
        if (frame is { } size)
        {
            // The lines are inside a block that is as wide as they can be.
            text.TextAlignment.Value = TextAlignment.Center;
            text.Wrapping.Value = TextWrapping.Wrap;
            text.BoxWidth.Value = TextBoxes.GetLineLength(size.Width);
        }

        return text;
    }
}

public static class CaptionTemplateDefaults
{
    /// <summary>
    /// Creates the built-in default template with a host-supplied element factory.
    /// </summary>
    public static CaptionTemplate CreateDefaultText(
        string name,
        ICaptionElementFactory elementFactory)
    {
        ArgumentNullException.ThrowIfNull(elementFactory);
        var descriptor = new CaptionTemplateDescriptor(
            CaptionTemplateIds.DefaultText,
            CaptionTemplateProviders.BuiltIn,
            name,
            order: int.MinValue);
        return new CaptionTemplate(descriptor, elementFactory, DefaultCaptionPlacementPolicy.Instance);
    }

    // Every kind of saved template shares one identifier scheme, and keeps the placement it was saved with.
    internal static CaptionTemplate CreateFromObjectTemplate(
        ObjectTemplateItem objectTemplate,
        ICaptionElementFactory elementFactory)
    {
        var descriptor = new CaptionTemplateDescriptor(
            new CaptionTemplateId($"beutl.user.object-template.{objectTemplate.Id:N}"),
            CaptionTemplateProviders.User,
            objectTemplate.Name.Value);
        return new CaptionTemplate(descriptor, elementFactory, PreserveCaptionPlacementPolicy.Instance)
        {
            Preview = objectTemplate.Preview,
        };
    }
}
