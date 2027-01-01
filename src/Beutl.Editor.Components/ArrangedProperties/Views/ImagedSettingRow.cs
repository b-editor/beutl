using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Beutl.Controls.Converters;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.PropertyEditors;

namespace Beutl.Editor.Components.ArrangedProperties.Views;

// The field of a value with the slot of its picture in it. The picture has a field of its own below while another editor is in the
// place of the value's, as for the components of a color or the input that the value is linked to.
internal sealed class ImagedSettingRow : StackPanel
{
    // Of a button for keyframes behind a color, with the gap before it. A color has none until it moves.
    private const double ButtonWidth = 28;
    private const double SwatchSize = 16;
    // With the room around the frame of the slot, as far as two icons are from each other.
    private const double Gap = 7;

    private readonly PropertyEditorViewModel _value;
    private readonly PropertyEditor _editor;
    private readonly StackPanel? _picture;
    private readonly IObservable<bool> _hasPlace;
    private readonly CompositeDisposable _subscriptions = [];

    public ImagedSettingRow(PropertyEditorViewModel value, TextureSourceEditorViewModel image, bool hasRoom)
    {
        _value = value;
        Control field = PropertyEditorContextToViewConverter.Field.Build(value)!;
        field.DataContext = value;
        _editor = field.GetSelfAndLogicalDescendants().OfType<PropertyEditor>().First();
        _hasPlace = _editor.GetSelfAndLogicalAncestors().OfType<Control>()
            .Select(control => control.GetObservable(IsVisibleProperty))
            .CombineLatest(shown => shown.All(isShown => isShown))
            .DistinctUntilChanged();

        var slot = new TextureSlot(image);
        var place = new Panel { Children = { field } };
        // A number has its button for keyframes behind the slot, a color its own swatch.
        if (_editor is StringEditorBase number)
        {
            slot.Margin = new Thickness(-7.5, 0, 11, 0);
            number.ValueListContent = slot;
        }
        else
        {
            _picture = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Spacing = 4,
                Children = { slot },
            };
            if (hasRoom)
            {
                _picture.Children.Insert(0, new TextBlock
                {
                    VerticalAlignment = VerticalAlignment.Center,
                    MaxWidth = 160,
                    IsHitTestVisible = false,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    [!TextBlock.TextProperty] = image.ContentName
                        .CombineLatest(image.ValueDifference, (name, difference) => difference is null ? name : null)
                        .ToBinding(),
                });
            }

            place.Children.Add(_picture);
        }

        FieldLayout.Space(this);
        Children.Add(place);
        Children.Add(new TextureField { DataContext = image, [!IsVisibleProperty] = _hasPlace.Select(hasPlace => !hasPlace).ToBinding() });
        if (!hasRoom)
        {
            field.GetObservable(PropertyFieldsPanel.SharedRowProperty).CombineLatest(_hasPlace)
                .Subscribe(t => PropertyFieldsPanel.SetSharedRow(this, t.Second ? t.First : null));
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_picture is null || _value.IsDisposed) return;

        _hasPlace.Subscribe(hasPlace => _picture.IsVisible = hasPlace).DisposeWith(_subscriptions);
        IObservable<bool> hasButton = _editor.MenuContent is Control menu ? menu.GetObservable(IsVisibleProperty) : Observable.Return(false);
        hasButton.CombineLatest(_value.ValueDifference, (button, difference) =>
            {
                double width = difference is null
                    ? SwatchSize
                    : PropertyFieldPanel.MeasureName(this, Strings.PropertyPanel_Mixed) - PropertyFieldPanel.NameMargin;
                return new Thickness(0, 0, FieldLayout.TextInset + width + Gap + (button ? ButtonWidth : 0), 0);
            })
            .Subscribe(margin => _picture.Margin = margin)
            .DisposeWith(_subscriptions);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _subscriptions.Clear();
        base.OnDetachedFromVisualTree(e);
    }
}
