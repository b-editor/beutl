using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using FluentAvalonia.UI.Controls;
using FluentAvalonia.UI.Controls.Primitives;

namespace Beutl.Controls;

// A flyout with a header over a text box; Confirmed passes the text when the flyout is confirmed.
public abstract class TextInputFlyout : FAPickerFlyoutBase
{
    private readonly string _header;
    private readonly double _width;
    private readonly string? _placeholderText;
    private readonly bool _selectAllOnOpening;
    private TextBox? _textBox;

    private protected TextInputFlyout(string header, double width, string? placeholderText, bool selectAllOnOpening)
    {
        _header = header;
        _width = width;
        _placeholderText = placeholderText;
        _selectAllOnOpening = selectAllOnOpening;
    }

    public string? Text { get; set; }

    public event EventHandler<string?>? Confirmed;

    protected override Control CreatePresenter()
    {
        _textBox ??= CreateTextBox();
        var pfp = new FAPickerFlyoutPresenter()
        {
            Width = _width,
            Padding = new(8, 4),
            Content = new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    new TextBlock { Text = _header },
                    _textBox,
                },
            },
        };
        pfp.Confirmed += OnFlyoutConfirmed;
        pfp.Dismissed += OnFlyoutDismissed;
        // As in the other pickers, Enter confirms and Escape cancels. The text box handles Enter itself, so the
        // keys are taken on their way down to it. A focused button takes Enter itself, as cancel does to cancel.
        pfp.AddHandler(
            InputElement.KeyDownEvent,
            (_, e) =>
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
            },
            RoutingStrategies.Tunnel
        );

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

    private void OnFlyoutDismissed(FAPickerFlyoutPresenter sender, object args)
    {
        Hide();
    }

    private void OnFlyoutConfirmed(FAPickerFlyoutPresenter sender, object args)
    {
        OnConfirmed();
    }
}
