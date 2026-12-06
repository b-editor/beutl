using Avalonia;
using Beutl.Agents;
using FluentAvalonia.UI.Controls;

namespace Beutl.Editor.Components.AgentTab.Views;

// The provider's mark where a settings row takes an icon: OptionsDisplayItem.Icon is an FAIconElement, and its row
// sizes and places one the same way as the glyphs of the other settings.
internal sealed class AgentProviderIconElement : FAIconElement
{
    public static readonly StyledProperty<AgentProviderBrand> BrandProperty =
        AgentProviderIcon.BrandProperty.AddOwner<AgentProviderIconElement>();

    private readonly AgentProviderIcon _icon = new() { Width = 24, Height = 24 };

    public AgentProviderIconElement()
    {
        _icon.Brand = Brand;
        LogicalChildren.Add(_icon);
        VisualChildren.Add(_icon);
    }

    public AgentProviderBrand Brand
    {
        get => GetValue(BrandProperty);
        set => SetValue(BrandProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BrandProperty)
            _icon.Brand = Brand;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _icon.Measure(availableSize);
        return _icon.DesiredSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _icon.Arrange(new Rect(finalSize));
        return finalSize;
    }
}
