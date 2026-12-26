using Avalonia.Input;
using Avalonia.Interactivity;
using Beutl.Extensibility;

namespace Beutl.Controls.PropertyEditors;

public class StringEditor : StringEditorBase, IValueEditorControl<string>
{
    private string _oldValue = string.Empty;

    // What the context shows in the box, or null without one.
    private string? _contextValue;

    // Whether the user changed the text since the box took the focus.
    private bool _edited;

    public void Connect(IValueEditorContext<string> context)
    {
        // Subscribed before the text is bound, so that the text box does not change before the value is known here.
        IDisposable subscription = context.EditValue.Subscribe(value => _contextValue = value ?? string.Empty);
        ConnectValue(context, TextProperty).Add(subscription);
    }

    protected override void OnTextBoxGotFocus(FocusChangedEventArgs e)
    {
        _oldValue = Text;
        _edited = false;
    }

    protected override void OnTextBoxLostFocus(RoutedEventArgs e)
    {
        // The text can have followed the playhead while the box had the focus, which is no edit. A context that previewed
        // an edit is told of its end also when the text is back where it began.
        if (_edited && (HasUnconfirmedEdit || Text != _oldValue))
        {
            RaiseEvent(new PropertyEditorValueChangedEventArgs<string>(Text, _oldValue, ValueConfirmedEvent));
        }

        _edited = false;
    }

    protected override void OnTextBoxTextChanged(string newValue, string oldValue)
    {
        if (InnerTextBox?.IsKeyboardFocusWithin == true && newValue != _contextValue)
        {
            _edited = true;
            RaiseEvent(new PropertyEditorValueChangedEventArgs<string>(newValue, oldValue, ValueChangedEvent));
        }
    }
}
