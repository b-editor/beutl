using System.ComponentModel;
using Beutl.Controls;
using Beutl.Editor.Components.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.IO;
using Beutl.Media;

namespace Beutl.Editor.Components.SceneInputs.ViewModels;

// A property that a click makes an input of the scene, or takes out of its inputs again.
internal sealed class SceneInputChoiceViewModel(PropertyEditorViewModel row, IPropertyLinkSelection selection, IEditorClock clock)
    : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public string Name => row.HeaderWithoutUnit;

    // One, or those that the row joins.
    public IReadOnlyList<IProperty> Properties => row.EngineProperties;

    // False once the object that has the property was replaced, as an undo can do.
    public bool IsValid => !row.IsDisposed && row.CanLinkToSceneInput();

    public bool IsInput
    {
        get => !row.IsDisposed && SceneInputOperations.FindFollowed(row.EngineProperties) is not null;
        set
        {
            if (row.IsDisposed || value == IsInput) return;

            if (value)
            {
                selection.TryChooseLinkTarget(row);
            }
            else
            {
                row.ReleaseSceneInput();
                selection.RefreshRows();
            }

            Refresh();
        }
    }

    // What the property shows now: a text, or the color.
    public string? ValueText => Describe();

    public Avalonia.Media.IBrush? Swatch
        => Values is [Color color] ? new Avalonia.Media.Immutable.ImmutableSolidColorBrush(color.ToAvaColor()) : null;

    public bool HasSwatch => Values is [Color];

    private object?[] Values => row.IsDisposed ? [] : [.. row.EngineProperties.Select(property => SceneInputOperations.Evaluate(property, clock.CurrentTime.Value))];

    public void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));

    private string? Describe()
    {
        string?[] texts = [.. Values.Select(Format)];
        return texts.Length > 0 && !texts.Contains(null) ? string.Join(", ", texts) : null;
    }

    private string? Format(object? value) => value switch
    {
        null or Color => null,
        // As the buttons of the panel are called.
        AlignmentX.Left => GraphicsStrings.TextAlignment_Left,
        AlignmentX.Center => GraphicsStrings.TextAlignment_Center,
        AlignmentX.Right => GraphicsStrings.TextAlignment_Right,
        AlignmentY.Top => Strings.AlignTop,
        AlignmentY.Center => Strings.AlignMiddle,
        AlignmentY.Bottom => Strings.AlignBottom,
        string text => text.AsSpan().Trim().ToString().ReplaceLineEndings(" "),
        bool isOn => isOn ? Strings.On : Strings.Off,
        FontFamily font => font.Name,
        IFileSource { Uri: { } uri } => Path.GetFileName(uri.IsAbsoluteUri ? uri.LocalPath : uri.OriginalString),
        Enum member => value.GetType().GetField(member.ToString()) is { } field ? TypeDisplayHelpers.GetLocalizedName(field) : null,
        RelativePoint { Unit: RelativeUnit.Relative } point => point.ToString(),
        RelativePoint point => ObjectSummary.FormatNumber(point.Point, null),
        _ => ObjectSummary.FormatNumber(value, row.UnitSymbol),
    };
}
