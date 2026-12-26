using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Media.TextFormatting;
using Avalonia.VisualTree;

namespace Beutl.Controls.PropertyEditors;

// Says what the numbers of a table are: a letter or a word for each, or a mark for a corner of a box. It is a line above the first
// row, or lies in a row that has no room beside its name.
internal sealed partial class VectorLetters : Control
{
    // With the gap to the row below.
    internal const double LineHeight = 17;

    private const double FontSize = 12;
    private const double MarkSize = 12;
    private const double MarkThickness = 1.5;

    // A quarter of a rounded box for each corner, from the top left one on.
    private static readonly Geometry[] s_corners =
    [
        Geometry.Parse("M1,11 V7 A6,6 0 0 1 7,1 H11"),
        Geometry.Parse("M1,1 H5 A6,6 0 0 1 11,7 V11"),
        Geometry.Parse("M11,1 V5 A6,6 0 0 1 5,11 H1"),
        Geometry.Parse("M1,1 V5 A6,6 0 0 0 7,11 H11"),
    ];

    static VectorLetters()
    {
        AffectsRender<VectorLetters>(
            ForegroundProperty,
            TextElement.FontFamilyProperty,
            VectorFieldPanel.TableRowProperty
        );
        AffectsMeasure<VectorLetters>(VectorFieldPanel.TableRowProperty);
    }

    [GeneratedStyledProperty(AddOwnerFrom = typeof(TextBlock))]
    public partial IBrush? Foreground { get; set; }

    // Where each letter starts in a row, or NaN for one that has no room there. Null for the line above, where they end as the
    // numbers do.
    internal double[]? Starts
    {
        get;
        set
        {
            if (field is not null && value is not null && field.AsSpan().SequenceEqual(value))
                return;

            field = value;
            InvalidateVisual();
        }
    }

    // Every row whose name is in the line has one.
    private bool HasLine => Starts is null && VectorFieldPanel.GetTableRow(this) is not { JoinsAbove: true };

    // How far below the top of the line something as high as height starts.
    internal static double CenterInLine(double height) => (LineHeight - 2 - height) / 2;

    // How wide the letters of an editor are.
    internal static double[] Measure(VectorEditorBase editor) =>
        [
            .. editor.Letters.Select(
                (_, i) =>
                {
                    using TextLayout? text = editor.MarksCorners ? null : Layout(editor, i, null);
                    return text is null ? MarkSize : Math.Ceiling(text.Width);
                }
            ),
        ];

    protected override Size MeasureOverride(Size availableSize) => new(0, HasLine ? LineHeight : 0);

    public override void Render(DrawingContext context)
    {
        if (Foreground is not { } foreground || this.FindAncestorOfType<VectorEditorBase>() is not { } editor)
            return;

        double[]? ends = null;
        if (Starts is null)
        {
            if (!HasLine || editor.FieldRow is not { IsNarrow: false } row)
                return;

            ends = VectorFieldPanel.Ends(Bounds.Width, editor.Letters.Length, row);
        }

        double[] widths = Measure(editor);
        for (int i = 0; i < widths.Length; i++)
        {
            double x = ends is null ? Starts![i] : ends[i] - widths[i];
            if (double.IsNaN(x))
                continue;

            double Top(double height) => ends is null ? (Bounds.Height - height) / 2 : CenterInLine(height);
            if (editor.MarksCorners)
            {
                using (context.PushTransform(Matrix.CreateTranslation(x, Top(MarkSize))))
                    context.DrawGeometry(
                        null,
                        new ImmutablePen(foreground.ToImmutable(), MarkThickness, lineCap: PenLineCap.Round),
                        s_corners[i]
                    );
                continue;
            }

            using TextLayout text = Layout(editor, i, foreground);
            text.Draw(context, new Point(x, Top(text.Height)));
        }
    }

    private static TextLayout Layout(VectorEditorBase editor, int index, IBrush? foreground) =>
        new(
            editor.Letters[index] ?? string.Empty,
            new Typeface(TextElement.GetFontFamily(editor)),
            FontSize,
            foreground
        );
}
