using System.Diagnostics.CodeAnalysis;
using System.Reactive.Disposables;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Metadata;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;

using Beutl.Reactive;

namespace Beutl.Controls.PropertyEditors;

// The text box and theme that StringEditor, the value editors that parse text and StorageFileEditor share.
[TemplatePart("PART_InnerTextBox", typeof(TextBox))]
[PseudoClasses(TextFocused)]
public abstract partial class StringEditorBase : PropertyEditor
{
    public static readonly DirectProperty<StringEditorBase, string> TextProperty =
        AvaloniaProperty.RegisterDirect<StringEditorBase, string>(
            nameof(Text),
            o => o.Text,
            (o, v) => o.Text = v,
            defaultBindingMode: BindingMode.TwoWay);

    // While the text is being edited; the field style outlines the whole box then, not the text box alone.
    private const string TextFocused = ":text-focused";

    private readonly CompositeDisposable _disposables = [];
    private string _text = string.Empty;

    [AllowNull]
    public string Text
    {
        get => _text;
        set => SetAndRaise(TextProperty, ref _text, value ?? string.Empty);
    }

    // What the field style shows between the value and the button for keyframes, such as the arrow of a list of values.
    [GeneratedStyledProperty]
    internal partial object? ValueListContent { get; set; }

    // The unit, as far as the text is an amount of it.
    public static readonly DirectProperty<StringEditorBase, string?> ShownUnitProperty =
        AvaloniaProperty.RegisterDirect<StringEditorBase, string?>(nameof(ShownUnit), o => o.ShownUnit);

    public string? ShownUnit
    {
        get;
        private set => SetAndRaise(ShownUnitProperty, ref field, value);
    }

    private protected virtual bool HasUnit => true;

    private protected void UpdateUnit() => ShownUnit = HasUnit ? UnitSymbol : null;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == UnitSymbolProperty) UpdateUnit();
    }

    protected TextBox? InnerTextBox { get; set; }

    protected override Type StyleKeyOverride => typeof(StringEditor);

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        _disposables.Clear();
        base.OnApplyTemplate(e);
        InnerTextBox = e.NameScope.Find<TextBox>("PART_InnerTextBox");
        PseudoClasses.Set(TextFocused, false);
        if (InnerTextBox != null)
        {
            InnerTextBox.GetObservable(IsKeyboardFocusWithinProperty)
                .Subscribe(focused => PseudoClasses.Set(TextFocused, focused))
                .DisposeWith(_disposables);
            InnerTextBox.AddDisposableHandler(GotFocusEvent, (_, e) => OnTextBoxGotFocus(e))
                .DisposeWith(_disposables);
            InnerTextBox.AddDisposableHandler(LostFocusEvent, (_, e) => OnTextBoxLostFocus(e))
                .DisposeWith(_disposables);
            InnerTextBox.AddDisposableHandler(KeyDownEvent, OnTextBoxKeyDown, RoutingStrategies.Tunnel)
                .DisposeWith(_disposables);
            InnerTextBox.GetPropertyChangedObservable(TextBox.TextProperty)
                .Subscribe(e =>
                {
                    if (e is AvaloniaPropertyChangedEventArgs<string> args)
                    {
                        OnTextBoxTextChanged(args.NewValue.GetValueOrDefault() ?? string.Empty,
                            args.OldValue.GetValueOrDefault() ?? string.Empty);
                    }
                })
                .DisposeWith(_disposables);
        }
    }

    // A text box that takes Tab as an indent types a tab for Shift+Tab as well, which leaves a keyboard user no key to
    // get out with. Shift+Tab goes back to the previous field instead, as it does from any other field.
    private static void OnTextBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e is not { Key: Key.Tab, KeyModifiers: KeyModifiers.Shift } || sender is not TextBox { AcceptsTab: true } box)
            return;

        TopLevel.GetTopLevel(box)?.FocusManager.FindNextElement(NavigationDirection.Previous)
            ?.Focus(NavigationMethod.Tab, e.KeyModifiers);
        e.Handled = true;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        Size measured = base.MeasureOverride(availableSize);
        UpdateAutoCompact(availableSize);
        return measured;
    }

    protected virtual void OnTextBoxGotFocus(FocusChangedEventArgs e)
    {
    }

    protected virtual void OnTextBoxLostFocus(RoutedEventArgs e)
    {
    }

    protected virtual void OnTextBoxTextChanged(string newValue, string oldValue)
    {
    }
}
