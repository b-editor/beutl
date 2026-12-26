using System.Reactive.Disposables;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Interactivity;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Media;
using Beutl.Reactive;

namespace Beutl.Controls.PropertyEditors;

public partial class FontFamilyEditor : PropertyEditor, IValueEditorControl<Media.FontFamily?>
{
    private FontManager? Fonts =>
        (DataContext as IServiceProvider)?.GetService(typeof(FontManager)) as FontManager
        ?? ControlFonts.GetFonts(this);

    private DropDownButton? _button;
    private SearchablePickerFlyout? _flyout;

    // The font before the first one the open picker previewed, which can be another than when it opened, as the value
    // follows the playhead until then. Null also stands for no font.
    private Media.FontFamily? _previewStart;
    private bool _hasPreviewed;

    public static readonly StyledProperty<Media.FontFamily> ValueProperty = AvaloniaProperty.Register<
        FontFamilyEditor,
        Media.FontFamily
    >(nameof(Value), Media.FontFamily.Default, defaultBindingMode: BindingMode.TwoWay);

    public Media.FontFamily Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    internal override double? SharedValueWidth => ChoiceWidth;

    internal override string? FieldName => null;

    public void Connect(IValueEditorContext<Media.FontFamily?> context)
    {
        CompositeDisposable connection = ConnectConfirmedValue<Media.FontFamily?>(context, ValueProperty!);
        // The picker keeps showing the font it highlights, whichever value the context keeps.
        this.AddDisposableHandler(ValueChangedEvent, (_, e) =>
            {
                if (e is PropertyEditorValueChangedEventArgs<Media.FontFamily?> args)
                    context.PreviewEdit(args.NewValue, new ValueEditRequest { Relative = true });
            })
            .DisposeWith(connection);
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _button = e.NameScope.Get<DropDownButton>("PART_InnerButton");
        _button.AddDisposableHandler(Button.ClickEvent, OnButtonClick);
        _button.Content = FontFamilyNames.GetDisplayName(Fonts, Value ?? Media.FontFamily.Default);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        Size measured = base.MeasureOverride(availableSize);
        UpdateAutoCompact(availableSize);
        return measured;
    }

    private Task<Media.FontFamily?> Select()
    {
        var viewModel = new FontFamilyPickerFlyoutViewModel(Fonts ?? ControlFonts.GetOrCreate(this));
        viewModel.SelectedItem.Value = viewModel.Items.FirstOrDefault(f => (Media.FontFamily)f.UserData == Value);
        var prevValue = Value;
        IDisposable preview = viewModel.SelectedItem.Subscribe(item =>
        {
            var value = item?.UserData as Media.FontFamily;
            if (value != prevValue && value != null)
            {
                if (!_hasPreviewed)
                    _previewStart = Value;
                _hasPreviewed = true;
                Value = value;
                RaiseEvent(
                    new PropertyEditorValueChangedEventArgs<Media.FontFamily>(value, prevValue, ValueChangedEvent)
                );
                prevValue = Value;
            }
        });

        SearchablePickerFlyout dialog = CreatePicker(viewModel);
        // A search still waiting for typing to pause can highlight a font after the picker has closed.
        dialog.Closed += (_, _) => preview.Dispose();
        _flyout = dialog;
        dialog.ShowAt(this);
        var tcs = new TaskCompletionSource<Media.FontFamily?>();
        dialog.Dismissed += (_, _) => tcs.SetResult(null);
        // A search that matches nothing leaves no selection; keep the font being previewed.
        dialog.Confirmed += (_, _) =>
            tcs.SetResult(viewModel.SelectedItem.Value?.UserData as Media.FontFamily ?? prevValue);

        return tcs.Task;
    }

    // The picker with the font theme, the font wording and the fonts, which the editor and its tests open alike.
    internal static SearchablePickerFlyout CreatePicker(FontFamilyPickerFlyoutViewModel viewModel)
    {
        return new SearchablePickerFlyout(viewModel)
        {
            PresenterThemeKey = "FontFamilyPickerFlyoutPresenter",
            NoResultsText = Strings.FontFamilyPicker_NoResults,
            PreparePresenter = presenter => ControlFonts.SetFonts(presenter, viewModel.Fonts),
        };
    }

    private async void OnButtonClick(object? sender, RoutedEventArgs e)
    {
        // The picker does not light-dismiss, so the button that opened it closes it again.
        if (_flyout != null)
        {
            _flyout.Hide();
            return;
        }

        try
        {
            _hasPreviewed = false;
            var newValue = await Select();
            Media.FontFamily oldValue = _hasPreviewed ? _previewStart! : Value;
            if (newValue == null)
            {
                // A picker that has previewed nothing leaves nothing to take back, and other elements keep their fonts.
                if (!_hasPreviewed)
                    return;

                var value = Value;
                Value = oldValue;
                RaiseEvent(
                    new PropertyEditorValueChangedEventArgs<Media.FontFamily>(oldValue, value, ValueConfirmedEvent)
                );
            }
            else
            {
                Value = newValue;
                RaiseEvent(
                    new PropertyEditorValueChangedEventArgs<Media.FontFamily>(Value, oldValue, ValueConfirmedEvent)
                );
            }
        }
        finally
        {
            _flyout = null;
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (
            change.Property == ValueProperty
            || change.Property == ControlFonts.FontsProperty
            || change.Property == DataContextProperty
        )
        {
            if (_button != null)
            {
                _button.Content = FontFamilyNames.GetDisplayName(Fonts, Value ?? Media.FontFamily.Default);
            }
        }
    }
}
