using Avalonia.Controls;
using Avalonia.Input;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.Helpers;
using Beutl.Language;
using FluentAvalonia.UI.Controls.Primitives;

namespace Beutl.Editor.Components.GraphEditorTab.Views;

internal sealed class KeyFrameValueScaleFlyout : FAPickerFlyoutBase
{
    private readonly string _channel;
    private readonly NumberSliderEditor<double> _factor
        = PopupFields.CreateNumber(Strings.GraphScaleFactor, 1d, -1000000, 1000000, 0.1, "0.###");

    public KeyFrameValueScaleFlyout(string channel)
    {
        _channel = channel;
        Placement = PlacementMode.Top;
    }

    public double Factor => _factor.Value;

    public bool IsConfirmed { get; private set; }

    protected override Control CreatePresenter()
    {
        var presenter = new DraggablePickerFlyoutPresenter
        {
            Title = $"{Strings.GraphScaleValues} ({_channel})",
            Width = 300,
            ShowHideButtons = true,
            Content = _factor,
        };
        presenter.Confirmed += (_, _) => OnConfirmed();
        presenter.Dismissed += (_, _) => Hide();
        presenter.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Hide();
        };
        return presenter;
    }

    protected override void OnConfirmed()
    {
        if (!IsOpen || !PopupFields.CanConfirm(Popup.Child!)) return;
        IsConfirmed = true;
        Hide();
    }
}
