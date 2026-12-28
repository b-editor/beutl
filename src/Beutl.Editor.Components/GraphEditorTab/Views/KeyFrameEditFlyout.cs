using Avalonia.Controls;
using Avalonia.Input;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.Helpers;
using FluentAvalonia.UI.Controls.Primitives;

namespace Beutl.Editor.Components.GraphEditorTab.Views;

// Edits numbers of the selected keyframes, and tells of each change while it is open.
internal abstract class KeyFrameEditFlyout<TValues> : FAPickerFlyoutBase
{
    private readonly string _title;
    private readonly double _width;

    protected KeyFrameEditFlyout(string title, double width)
    {
        _title = title;
        _width = width;
        Placement = PlacementMode.Top;
    }

    public event EventHandler<TValues>? ValuesChanged;

    public bool IsConfirmed { get; private set; }

    public abstract TValues Values { get; }

    protected void RaiseValuesChanged() => ValuesChanged?.Invoke(this, Values);

    protected abstract Panel CreateFields();

    protected override Control CreatePresenter()
    {
        var presenter = new DraggablePickerFlyoutPresenter
        {
            Title = _title,
            Width = _width,
            ShowHideButtons = true,
            Content = CreateFields(),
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

    protected static NumberSliderEditor<double> CreateNumber(
        string name, string label, double value, double min, double max, double step = 1)
    {
        NumberSliderEditor<double> number = PopupFields.CreateNumber(label, Math.Clamp(value, min, max), min, max, step, "0.###");
        number.Name = name;
        return number;
    }
}
