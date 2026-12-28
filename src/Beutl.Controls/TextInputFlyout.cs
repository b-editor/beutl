using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Beutl.Controls.PropertyEditors;
using FluentAvalonia.UI.Controls.Primitives;

namespace Beutl.Controls;

// A popup with a title over a text box; Confirmed passes the text when the popup is confirmed.
public abstract class TextInputFlyout : FAPickerFlyoutBase
{
    private readonly string _title;
    private readonly string? _placeholderText;
    private readonly bool _selectAllOnOpening;
    private TextBox? _textBox;

    private protected TextInputFlyout(string title, string? placeholderText, bool selectAllOnOpening)
    {
        _title = title;
        _placeholderText = placeholderText;
        _selectAllOnOpening = selectAllOnOpening;
    }

    public string? Text { get; set; }

    public event EventHandler<string?>? Confirmed;

    protected override Control CreatePresenter()
    {
        _textBox ??= CreateTextBox();
        var pfp = new DraggablePickerFlyoutPresenter
        {
            Title = _title,
            Width = 300,
            ShowHideButtons = true,
            Content = _textBox,
        };
        pfp.Confirmed += (_, _) => OnConfirmed();
        pfp.Dismissed += (_, _) => Hide();
        // As in the other pickers, Enter confirms and Escape cancels. The text box handles Enter itself, so the
        // keys are taken on their way down to it. A focused button takes Enter itself, as cancel does to cancel.
        pfp.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            switch (e.Key)
            {
                case Key.Enter when ReferenceEquals(e.Source, _textBox):
                    e.Handled = true;
                    OnConfirmed();
                    break;
                case Key.Escape:
                    e.Handled = true;
                    Hide();
                    break;
            }
        }, RoutingStrategies.Tunnel);

        return pfp;
    }

    protected override void OnConfirmed()
    {
        Confirmed?.Invoke(this, _textBox?.Text);
        Hide();
    }

    protected override void OnOpening(CancelEventArgs args)
    {
        base.OnOpening(args);
        _textBox ??= CreateTextBox();
        _textBox.Text = Text;
    }

    // The flyout moves the focus itself once it is open, and not to the text box, so the text box takes the focus
    // after that, for what is typed to replace the text.
    protected override bool ShowAtCore(Control placementTarget, bool showAtPointer = false)
    {
        bool shown = base.ShowAtCore(placementTarget, showAtPointer);
        if (shown && _selectAllOnOpening && _textBox != null)
        {
            _textBox.Focus();
            _textBox.SelectAll();
        }

        return shown;
    }

    private TextBox CreateTextBox() => new() { PlaceholderText = _placeholderText };
}
