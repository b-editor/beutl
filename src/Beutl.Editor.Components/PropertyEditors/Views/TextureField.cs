using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using FluentAvalonia.UI.Controls;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// A texture as a field: what is in it, and its slot. A click anywhere on it opens the choices of the slot.
internal sealed class TextureField : Decorator, IFieldView
{
    private TextureSourceEditorViewModel? _viewModel;

    public void ShowAsField()
    {
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is not TextureSourceEditorViewModel { IsDisposed: false } viewModel || viewModel == _viewModel) return;

        _viewModel = viewModel;
        var slot = new TextureSlot(viewModel) { Margin = new Thickness(0, 0, -6, 0) };
        var content = new Avalonia.Controls.TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 160,
            TextTrimming = TextTrimming.CharacterEllipsis,
            [!Avalonia.Controls.TextBlock.TextProperty] = viewModel.ContentName.Select(content => content ?? StatusStrings.None).ToBinding(),
        };
        viewModel.Own(viewModel.ValueDifference.Subscribe(difference => content[!Avalonia.Controls.TextBlock.ForegroundProperty] =
            new DynamicResourceExtension(difference is null ? "TextPrimaryBrush" : "TextSecondaryBrush")));
        var name = new Avalonia.Controls.TextBlock { Text = viewModel.Header, [!ThemeProperty] = new DynamicResourceExtension("PropertyFieldName") };
        var value = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            Children = { content, slot },
        };
        var button = new Button
        {
            [!ThemeProperty] = new DynamicResourceExtension("PropertyFieldButton"),
            [!IsEnabledProperty] = viewModel.CanEdit.ToBinding(),
            [!ToolTip.TipProperty] = viewModel.HoverInfo.ToBinding(),
            Content = new PropertyFieldPanel { Margin = new Thickness(0, 0, 11, 0), Children = { name, value } },
        };
        button.Click += (_, _) => slot.Open();
        var reset = new FAMenuFlyoutItem { Text = Strings.Reset };
        reset.Click += (_, _) => viewModel.Reset();
        Child = new Border
        {
            [!ThemeProperty] = new DynamicResourceExtension("PropertyFieldBorder"),
            Child = button,
            ContextFlyout = new FAMenuFlyout { Placement = PlacementMode.Pointer, Items = { reset } },
        };
    }
}
