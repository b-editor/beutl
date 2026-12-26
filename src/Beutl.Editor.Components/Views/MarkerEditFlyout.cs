using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.Helpers;
using FluentAvalonia.UI.Controls;
using FluentAvalonia.UI.Controls.Primitives;
using AvaColor = Avalonia.Media.Color;
using FluentIcon = FluentIcons.Avalonia.Fluent.FluentIcon;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Editor.Components.Views;

public sealed partial class MarkerEditFlyout : FAPickerFlyoutBase
{
    private TextBlock? _captionText;
    private TextBox? _nameBox;
    private TextBox? _noteBox;
    private SimpleColorPickerButton? _colorButton;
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
            Opacity = 0.7,
            IsVisible = false,
        };

        _nameBox = new TextBox();
        _nameBox.TextChanged += (_, _) => RaiseValuesChanged();

        _colorButton = new SimpleColorPickerButton { HorizontalAlignment = HorizontalAlignment.Stretch };
        _colorButton.ColorConfirmed += (_, _) => RaiseValuesChanged();

        _noteBox = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 72,
            MaxHeight = 140,
        };
        _noteBox.TextChanged += (_, _) => RaiseValuesChanged();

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

        var content = new StackPanel
        {
            Spacing = 8,
            Margin = new Thickness(4),
            Children =
            {
                _captionText,
                new TextBlock { Text = Strings.Name },
                _nameBox,
                new TextBlock { Text = Strings.Color },
                _colorButton,
                new TextBlock { Text = Strings.Note },
                _noteBox,
                _sendButton,
                _deleteButton,
            },
        };

        var pfp = new FAPickerFlyoutPresenter
        {
            Width = 240,
            Padding = new Thickness(8),
            Content = content,
            Cursor = Cursors.Arrow,
        };
        pfp.Confirmed += OnFlyoutConfirmed;
        pfp.Dismissed += OnFlyoutDismissed;

        return pfp;
    }

    private static Button CreateButton(Icon icon, string text) =>
        new()
        {
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children =
                {
                    new FluentIcon { Icon = icon, FontSize = 14 },
                    new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center },
                },
            },
            HorizontalAlignment = HorizontalAlignment.Stretch,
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
        if (_nameBox != null)
            _nameBox.Text = MarkerName;
        if (_noteBox != null)
            _noteBox.Text = Note;
        if (_colorButton != null)
            _colorButton.Color = Color;
    }

    protected override void OnConfirmed()
    {
        SyncPropertiesFromControls();
        Hide();
    }

    protected override bool ShouldShowConfirmationButtons() => true;

    private void OnFlyoutConfirmed(FAPickerFlyoutPresenter sender, object args)
    {
        OnConfirmed();
    }

    private void OnFlyoutDismissed(FAPickerFlyoutPresenter sender, object args)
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
        if (_noteBox != null)
            Note = _noteBox.Text ?? string.Empty;
        if (_colorButton != null)
            Color = _colorButton.Color;
    }

    private void RaiseValuesChanged()
    {
        SyncPropertiesFromControls();
        ValuesChanged?.Invoke(this, new MarkerEditValues(MarkerName, Note, Color));
    }
}

public readonly record struct MarkerEditValues(string Name, string Note, AvaColor Color);
