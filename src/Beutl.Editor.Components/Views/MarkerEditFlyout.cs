using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.Helpers;
using FluentAvalonia.UI.Controls.Primitives;
using AvaColor = Avalonia.Media.Color;
using FluentIcon = FluentIcons.Avalonia.Fluent.FluentIcon;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Editor.Components.Views;

public sealed partial class MarkerEditFlyout : FAPickerFlyoutBase
{
    private TextBlock? _captionText;
    private TextBox? _nameBox;
    private StringEditor? _noteField;
    private ColorEditor? _colorField;
    private Button? _sendButton;
    private Button? _deleteButton;
    private MarkerEditValues _initial;

    // What the marker is on, such as a property, shown above its name; empty for none.
    [GeneratedStyledProperty(DefaultValue = "")]
    public partial string Caption { get; set; }

    [GeneratedStyledProperty(DefaultValue = "")]
    public partial string MarkerName { get; set; }

    [GeneratedStyledProperty(DefaultValue = "")]
    public partial string Note { get; set; }

    [GeneratedStyledProperty]
    public partial AvaColor Color { get; set; }

    // Whether the marker can be sent to the agent.
    internal bool CanSend { get; set; }

    public event EventHandler<MarkerEditValues>? ValuesChanged;
    internal event EventHandler? SendRequested;
    public event EventHandler? DeleteRequested;

    protected override Control CreatePresenter()
    {
        _captionText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false,
            [!StyledElement.ThemeProperty] = new DynamicResourceExtension("PopupSectionTitle"),
        };

        _nameBox = PopupFields.CreateText(Strings.Name);
        _nameBox.TextChanged += (_, _) => RaiseValuesChanged();

        _colorField = new ColorEditor
        {
            EditorStyle = PropertyEditorStyle.Field,
            Header = Strings.Color,
        };
        _colorField.ValueConfirmed += (_, _) => RaiseValuesChanged();

        _noteField = new StringEditor
        {
            Classes = { "multiline", "named" },
            EditorStyle = PropertyEditorStyle.Field,
            Header = Strings.Note,
        };
        _noteField.GetObservable(StringEditorBase.TextProperty).Skip(1).Subscribe(_ => RaiseValuesChanged());

        _sendButton = CreateButton(Icon.Bot, AgentStrings.SendToAgent);
        _sendButton.Name = "SendToAgentButton";
        _sendButton.Click += (_, _) =>
        {
            SendRequested?.Invoke(this, EventArgs.Empty);
            OnConfirmed();
        };

        _deleteButton = CreateButton(Icon.Delete, Strings.Delete);
        _deleteButton.Click += (_, _) =>
        {
            DeleteRequested?.Invoke(this, EventArgs.Empty);
            Hide();
        };

        var pfp = new DraggablePickerFlyoutPresenter
        {
            Title = Strings.EditMarker,
            Width = 300,
            ShowHideButtons = true,
            Content = new StackPanel
            {
                Spacing = 8,
                Children = { _captionText, _nameBox, _colorField, _noteField, _sendButton, _deleteButton },
            },
            Cursor = Cursors.Arrow,
        };
        pfp.Confirmed += (_, _) => OnConfirmed();
        pfp.Dismissed += (_, _) => OnDismissed();

        return pfp;
    }

    private static Button CreateButton(Icon icon, string text) => new()
    {
        Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children =
            {
                new FluentIcon { Icon = icon, FontSize = 16 },
                new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center },
            },
        },
        [!StyledElement.ThemeProperty] = new DynamicResourceExtension("PropertyActionButton"),
    };

    protected override void OnOpening(CancelEventArgs args)
    {
        base.OnOpening(args);
        _initial = new MarkerEditValues(MarkerName, Note, Color);

        if (_captionText != null)
        {
            _captionText.Text = Caption;
            _captionText.IsVisible = !string.IsNullOrEmpty(Caption);
        }

        if (_sendButton != null)
            _sendButton.IsVisible = CanSend;
        // The note tells of its text at once, so it comes when the others have their values.
        if (_nameBox != null)
            _nameBox.Text = _initial.Name;
        if (_colorField != null)
            _colorField.Value = _initial.Color;
        if (_noteField != null)
            _noteField.Text = _initial.Note;
    }

    protected override void OnConfirmed()
    {
        SyncPropertiesFromControls();
        Hide();
    }

    private void OnDismissed()
    {
        MarkerName = _initial.Name;
        Note = _initial.Note;
        Color = _initial.Color;
        ValuesChanged?.Invoke(this, _initial);
        Hide();
    }

    private void SyncPropertiesFromControls()
    {
        if (_nameBox != null)
            MarkerName = _nameBox.Text ?? string.Empty;
        if (_noteField != null)
            Note = _noteField.Text ?? string.Empty;
        if (_colorField != null)
            Color = _colorField.Value;
    }

    private void RaiseValuesChanged()
    {
        SyncPropertiesFromControls();
        ValuesChanged?.Invoke(this, new MarkerEditValues(MarkerName, Note, Color));
    }
}

public readonly record struct MarkerEditValues(string Name, string Note, AvaColor Color);
