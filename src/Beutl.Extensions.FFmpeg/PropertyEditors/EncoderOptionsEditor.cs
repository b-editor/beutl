using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Beutl.Controls.PropertyEditors;
using Beutl.Extensions.FFmpeg.Encoding;
using Beutl.Extensions.FFmpeg.Properties;
using Beutl.FFmpegIpc.Protocol.Messages;
using FluentIcons.Avalonia.Fluent;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Extensions.FFmpeg.PropertyEditors;

// The options of an encoder or a container as fields, below a heading that opens and names those that are set.
internal sealed class EncoderOptionsEditor : UserControl
{
    private const double Gap = 8;
    private static readonly Thickness s_textMargin = new(11, 0);

    private readonly EncoderOptionsEditorViewModel _model;
    private readonly StackPanel _primary = new() { Spacing = Gap };
    private readonly StackPanel _advancedRows = new() { Spacing = Gap };
    // Ends where the values of the fields around it do.
    private readonly TextBlock _summary = new() { Margin = new Thickness(0, 0, 6, 0), TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 200 };
    private readonly TextBlock _status = new() { Margin = s_textMargin, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _warning = new() { Margin = s_textMargin, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _bitrateNote = new() { Name = "BitrateNote", Margin = s_textMargin, TextWrapping = TextWrapping.Wrap };
    private readonly AutoCompleteStringEditor _optionName = new()
    {
        Name = "AddEncoderOptionName",
        EditorStyle = PropertyEditorStyle.Field,
        FilterMode = AutoCompleteFilterMode.Contains,
    };
    private readonly Button _add;
    private readonly List<Action> _primaryRefreshers = [];
    private readonly List<Action> _advancedRefreshers = [];
    private readonly List<Action> _primaryPendingEdits = [];
    private readonly List<Action> _advancedPendingEdits = [];
    private (AdditionalOption Option, string Name)[] _advancedSignature = [];
    private string[] _activeSignature = [];
    private (string Name, bool Invalid)[] _numericSignature = [];
    private bool _updating;

    public EncoderOptionsEditor(EncoderOptionsEditorViewModel model)
    {
        _model = model;
        IsEnabled = !model.IsReadOnly;
        _status.Bind(ThemeProperty, new DynamicResourceExtension("LabelTextBlockStyle"));
        _warning.Bind(ThemeProperty, new DynamicResourceExtension("ErrorTextBlockStyle"));
        _bitrateNote.Bind(ForegroundProperty, new DynamicResourceExtension("SystemFillColorCautionBrush"));
        _summary.Bind(ForegroundProperty, new DynamicResourceExtension("TextFillColorSecondaryBrush"));
        _add = IconButton(Icon.Add, Strings.EncoderOptionsAdd, "AddEncoderOption");
        _optionName.Header = Strings.EncoderOptionsOptionName;
        _optionName.MenuContent = _add;
        _optionName.PropertyChanged += (_, e) =>
        {
            if (e.Property == StringEditor.TextProperty) UpdateAddButton();
        };
        _add.Click += (_, _) =>
        {
            if (_model.AddOption(_optionName.Text))
            {
                _optionName.Text = "";
                _optionName.Focus();
            }
        };
        var advanced = new StackPanel { Spacing = Gap, Children = { _advancedRows, _optionName } };
        var body = new StackPanel { Spacing = Gap };
        if (model.UseEncoderSuggestions)
        {
            body.Children.AddRange([_status, _primary, _bitrateNote]);
            body.Children.Add(Section(Strings.EncoderOptionsAdvanced, advanced, "AdvancedEncoderOptions"));
        }
        else
        {
            // Container options come without suggestions: every option is one the user typed, so the list shows at once.
            body.Children.Add(advanced);
        }

        string header = model.UseEncoderSuggestions
            ? Strings.EncoderOptionsHeader
            : Beutl.Language.Strings.ContainerOptions;
        StackPanel section = Section(header, body, "EncoderOptionsDisclosure", _summary);
        // What is wrong shows while the options are closed too.
        section.Children.Insert(1, _warning);
        Content = section;
        _model.SchemaChanged += Rebuild;
        _model.ValuesChanged += RefreshValues;
        Rebuild();
    }

    // A heading that opens what is below it.
    private static StackPanel Section(string header, Control content, string name, Control? summary = null)
    {
        var toggle = new ToggleButton { Name = name, Content = header, Tag = summary };
        toggle.Bind(ThemeProperty, new DynamicResourceExtension("PropertyFieldExpanderToggleButton"));
        content.IsVisible = false;
        toggle.IsCheckedChanged += (_, _) => content.IsVisible = toggle.IsChecked == true;
        return new StackPanel { Spacing = Gap, Children = { toggle, content } };
    }

    private static Button IconButton(Icon symbol, string label, string? name = null)
    {
        var button = new Button
        {
            Name = name,
            Content = new FluentIcon { Icon = symbol, FontSize = 14 },
            Padding = default,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        button.Classes.Add("size-24x24");
        button.Bind(ThemeProperty, new DynamicResourceExtension("TransparentButton"));
        ToolTip.SetTip(button, label);
        AutomationProperties.SetName(button, label);
        return button;
    }

    private void Rebuild()
    {
        _updating = true;
        try
        {
            foreach (Action commit in _primaryPendingEdits) commit();
            foreach (Action commit in _advancedPendingEdits) commit();
            _primaryPendingEdits.Clear();
            _advancedPendingEdits.Clear();
            _status.Text = _model.Status;
            _status.IsVisible = !string.IsNullOrEmpty(_model.Status);
            _primary.Children.Clear();
            _primaryRefreshers.Clear();
            _numericSignature = GetNumericSignature();
            _activeSignature = _model.ActiveDescriptors.Select(d => d.Name).ToArray();
            foreach (EncoderOptionInfo option in _model.ActiveDescriptors)
            {
                var input = CreateInput(option, () => _model.GetValue(option.Name),
                    value => _model.SetValue(option.Name, value), _primaryRefreshers, _primaryPendingEdits);
                input.Name = "EncoderOption_" + option.Name;
                input.Header = GetLabel(option.Name);
                var reset = IconButton(Icon.ArrowUndo, Strings.EncoderOptionsAutomatic);
                reset.Click += (_, _) => _model.SetValue(option.Name, null);
                input.MenuContent = reset;
                _primary.Children.Add(input);
            }
            RebuildAdvanced();
        }
        finally { _updating = false; }
        RefreshValues();
    }

    private void RebuildAdvanced()
    {
        _advancedRows.Children.Clear();
        _advancedRefreshers.Clear();
        _advancedPendingEdits.Clear();
        _advancedSignature = _model.Options.Select(o => (o, o.Name.Value)).ToArray();
        foreach (AdditionalOption option in _model.Options)
        {
            EncoderOptionInfo? descriptor = _model.Descriptors.FirstOrDefault(d => d.Name == option.Name.Value);
            var name = new StringEditor
            {
                Header = Strings.EncoderOptionsOptionName,
                Text = option.Name.Value,
                EditorStyle = PropertyEditorStyle.Field,
            };
            var renameWarning = new TextBlock
            {
                Text = Strings.EncoderOptionsDuplicate,
                IsVisible = false,
                Margin = s_textMargin,
                TextWrapping = TextWrapping.Wrap,
            };
            renameWarning.Bind(ThemeProperty, new DynamicResourceExtension("ErrorTextBlockStyle"));
            CommitText(name, () => option.Name.Value, value =>
            {
                _model.RenameOption(option, value);
                name.Text = option.Name.Value;
                renameWarning.IsVisible = option.Name.Value != value.Trim();
            });
            TrackPendingEdit(name, () => option.Name.Value, value => _model.RenameOption(option, value), _advancedPendingEdits);
            var remove = IconButton(Icon.Delete, Strings.EncoderOptionsRemove);
            remove.Click += (_, _) => _model.RemoveOption(option);
            name.MenuContent = remove;
            var input = CreateInput(descriptor ?? new EncoderOptionInfo { Name = option.Name.Value },
                () => option.Value.Value, value =>
                {
                    if (value == null) _model.RemoveOption(option);
                    else _model.SetValue(option, value);
                }, _advancedRefreshers, _advancedPendingEdits);
            input.Header = Strings.EncoderOptionsValue;
            _advancedRows.Children.Add(new StackPanel { Spacing = 2, Children = { name, renameWarning, input } });
        }
        _optionName.ItemsSource = _model.Descriptors.Select(d => d.Name)
            .Where(name => !_model.Options.Any(o => o.Name.Value == name)).Order().ToArray();
    }

    private void RefreshValues()
    {
        if (_updating) return;
        if (!_numericSignature.SequenceEqual(GetNumericSignature())
            || !_activeSignature.SequenceEqual(_model.ActiveDescriptors.Select(d => d.Name)))
        {
            Rebuild();
            return;
        }
        _updating = true;
        try
        {
            if (!_advancedSignature.SequenceEqual(_model.Options.Select(o => (o, o.Name.Value)))) RebuildAdvanced();
            foreach (Action refresh in _primaryRefreshers) refresh();
            foreach (Action refresh in _advancedRefreshers) refresh();
            var warnings = _model.Options.Select(option =>
                _model.Descriptors.FirstOrDefault(d => d.Name == option.Name.Value) is { } descriptor
                    ? _model.GetWarning(descriptor, option.Value.Value) : null).OfType<string>().Distinct().ToList();
            if (_model.Options.GroupBy(o => o.Name.Value).Any(g => g.Count() > 1)) warnings.Add(Strings.EncoderOptionsDuplicate);
            if (_model.Options.Any(o => string.IsNullOrWhiteSpace(o.Name.Value))) warnings.Add(Strings.EncoderOptionsEmptyName);
            _warning.Text = string.Join("\n", warnings);
            _warning.IsVisible = warnings.Count > 0;
            _summary.Text = string.Join(", ", _model.Options.Select(option => option.Name.Value).Where(name => !string.IsNullOrWhiteSpace(name)));
            _bitrateNote.Text = _model.BitrateNote;
            _bitrateNote.IsVisible = _model.BitrateNote != null;
            UpdateAddButton();
        }
        finally { _updating = false; }
    }

    private void UpdateAddButton()
    {
        string? name = _optionName.Text?.Trim();
        _add.IsEnabled = !string.IsNullOrEmpty(name) && !_model.Options.Any(o => o.Name.Value == name);
    }

    private (string Name, bool Invalid)[] GetNumericSignature()
        => _model.ActiveDescriptors.Where(d => d.Kind is EncoderOptionKind.Integer or EncoderOptionKind.Number)
            .Select(d => (d.Name, _model.GetWarning(d, _model.GetValue(d.Name)) != null)).ToArray();

    private PropertyEditor CreateInput(EncoderOptionInfo descriptor, Func<string?> read, Action<string?> write,
        List<Action> refreshers, List<Action> pendingEdits)
    {
        PropertyEditor result;
        if (descriptor.Kind == EncoderOptionKind.Choice && !descriptor.AllowsNumericValues
            || descriptor.Kind == EncoderOptionKind.Boolean)
        {
            var editor = new EnumEditor();
            int selectableCount = 0;
            void Refresh()
            {
                string? current = read();
                if (descriptor.Kind == EncoderOptionKind.Boolean)
                    current = current?.ToLowerInvariant() switch
                    {
                        "true" or "yes" or "on" => "1",
                        "false" or "no" or "off" => "0",
                        _ => current,
                    };
                var choices = descriptor.Kind == EncoderOptionKind.Boolean ? BooleanChoices(descriptor) : descriptor.Choices;
                var items = new List<EnumItem> { new(Strings.EncoderOptionsAutomatic, null, "") };
                items.AddRange(choices.Select(c => new EnumItem(c.Value, c.Description, c.Value)));
                selectableCount = items.Count;
                int selected = current == null ? 0 : Array.FindIndex(choices, c => EncoderOptionsEditorViewModel.Matches(c, current)) + 1;
                if (current != null && selected == 0)
                {
                    items.Add(new EnumItem(current, _model.GetWarning(descriptor, current), current));
                    selected = items.Count - 1;
                }
                editor.Items = items;
                editor.SelectedIndex = selected;
            }
            Refresh();
            refreshers.Add(Refresh);
            editor.ValueConfirmed += (s, e) =>
            {
                if (!_updating && e.Expect<int>(s) is { } args
                    && args.NewValue >= 0 && args.NewValue < selectableCount)
                    write(args.NewValue == 0 ? null : editor.Items![args.NewValue].Value as string);
            };
            result = editor;
        }
        else if (descriptor.Kind is EncoderOptionKind.Integer or EncoderOptionKind.Number
                 && (read() == null || _model.GetWarning(descriptor, read()) == null))
        {
            var editor = new NumberEditor<decimal>
            {
                SmallChange = descriptor.Kind == EncoderOptionKind.Integer ? 1 : 0.5m,
                NumberFormat = descriptor.Kind == EncoderOptionKind.Integer ? "0" : "0.########",
            };
            void Refresh()
            {
                if (editor.IsKeyboardFocusWithin) return;
                if (decimal.TryParse(read(), NumberStyles.Float, CultureInfo.InvariantCulture, out decimal value)) editor.Value = value;
            }
            Refresh();
            refreshers.Add(Refresh);
            void WriteNumber(object? sender, PropertyEditorValueChangedEventArgs e)
            {
                if (_updating || e.Expect<decimal>(sender) is not { } args) return;
                decimal value = descriptor.Kind == EncoderOptionKind.Integer ? decimal.Truncate(args.NewValue) : args.NewValue;
                write(value.ToString(CultureInfo.InvariantCulture));
            }
            editor.ValueConfirmed += WriteNumber;
            result = editor;
        }
        else
        {
            string[] suggestions = descriptor.Choices.Select(c => c.Value)
                .Concat([descriptor.DefaultValue, read()]).OfType<string>()
                .Where(v => v.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
            StringEditor editor = suggestions.Length > 0
                ? new AutoCompleteStringEditor { ItemsSource = suggestions, FilterMode = AutoCompleteFilterMode.Contains }
                : new StringEditor();
            editor.Text = read() ?? "";
            CommitText(editor, read, value => write(value));
            refreshers.Add(() => { if (!editor.IsKeyboardFocusWithin) editor.Text = read() ?? ""; });
            result = editor;
        }
        if (result is StringEditorBase textEditor)
        {
            TrackPendingEdit(textEditor, read, value =>
            {
                if (textEditor is NumberEditor<decimal>
                    && decimal.TryParse(value, NumberStyles.Float, CultureInfo.CurrentCulture, out decimal number))
                {
                    if (descriptor.Kind == EncoderOptionKind.Integer) number = decimal.Truncate(number);
                    value = number.ToString(CultureInfo.InvariantCulture);
                }
                write(value);
            }, pendingEdits);
        }
        result.EditorStyle = PropertyEditorStyle.Field;
        result.IsReadOnly = _model.IsReadOnly;
        result.Description = descriptor.Description;
        return result;
    }

    private void TrackPendingEdit(StringEditorBase editor, Func<string?> read, Action<string> write, List<Action> pendingEdits)
    {
        bool edited = false;
        editor.PropertyChanged += (_, e) =>
        {
            if (!_updating && editor.IsKeyboardFocusWithin && e.Property == StringEditorBase.TextProperty) edited = true;
        };
        editor.ValueConfirmed += (_, _) => edited = false;
        pendingEdits.Add(() =>
        {
            if (!edited || !editor.IsKeyboardFocusWithin) return;
            if (editor.Text != (read() ?? "")) write(editor.Text);
            edited = false;
        });
    }

    private void CommitText(StringEditor editor, Func<string?> read, Action<string> write)
    {
        void Commit()
        {
            if (!_updating && editor.Text != (read() ?? "")) write(editor.Text);
        }
        editor.ValueConfirmed += (s, e) => { if (e.Expect<string>(s) is not null) Commit(); };
        editor.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { Commit(); e.Handled = true; }
        };
    }

    private static EncoderOptionChoiceInfo[] BooleanChoices(EncoderOptionInfo descriptor)
        => descriptor.Minimum < 0
            ? [new() { Value = "-1", Description = Strings.EncoderOptionsAutomatic }, new() { Value = "1", Description = Strings.EncoderOptionsEnabled }, new() { Value = "0", Description = Strings.EncoderOptionsDisabled }]
            : [new() { Value = "1", Description = Strings.EncoderOptionsEnabled }, new() { Value = "0", Description = Strings.EncoderOptionsDisabled }];

    private static string GetLabel(string name) => name switch
    {
        "preset" => Strings.EncoderOptionsPreset,
        "profile" => Strings.EncoderOptionsProfile,
        "level" => Strings.EncoderOptionsLevel,
        "tune" => Strings.EncoderOptionsTune,
        "crf" or "cq" or "qp" or "quality" or "global_quality" => $"{Strings.EncoderOptionsQuality} ({name.ToUpperInvariant()})",
        _ => name,
    };
}
