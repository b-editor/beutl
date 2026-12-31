using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Engine;
using FluentAvalonia.UI.Controls.Primitives;

namespace Beutl.Editor.Components.Views;

// The kinds of settings to paste, several at once. The elements show what is checked at once, and go back when it closes
// without the main button.
internal sealed class PasteSettingsFlyout : FAPickerFlyoutBase
{
    private readonly PastedSettings _settings;
    private readonly HistoryManager _history;
    private readonly Action<IReadOnlyCollection<SettingKind>> _pasted;
    private readonly List<(SettingKind Kind, ToggleButton Button)> _rows = [];
    private DraggablePickerFlyoutPresenter? _presenter;
    private EditSession? _preview;

    // checkedKinds are those that are checked at first, or null for all.
    public PasteSettingsFlyout(
        PastedSettings settings, HistoryManager history, IReadOnlyCollection<SettingKind>? checkedKinds,
        Action<IReadOnlyCollection<SettingKind>> pasted)
    {
        _settings = settings;
        _history = history;
        _pasted = pasted;
        bool hasNone = checkedKinds is not null && !settings.Parts.Any(part => checkedKinds.Contains(part.Kind));
        foreach (ElementSettingPart part in settings.Parts)
        {
            var button = new ToggleButton
            {
                Content = ElementSettingSummary.GetName(part),
                IsChecked = hasNone || checkedKinds?.Contains(part.Kind) != false,
                [!StyledElement.ThemeProperty] = new DynamicResourceExtension("PropertyFieldToggleButton"),
            };
            button.IsCheckedChanged += (_, _) => Preview();
            _rows.Add((part.Kind, button));
        }

        Closed += (_, _) => EndPreview();
    }

    internal IReadOnlyList<(SettingKind Kind, ToggleButton Button)> Rows => _rows;

    internal Button? ConfirmButton => FindButton("AcceptButton");

    private SettingKind[] CheckedKinds => [.. _rows.Where(row => row.Button.IsChecked == true).Select(row => row.Kind)];

    protected override Control CreatePresenter()
    {
        var rows = new StackPanel { Spacing = 8 };
        rows.Children.Add(new TextBlock
        {
            Text = string.Format(CultureInfo.CurrentCulture, Strings.PasteSettings_Source, _settings.Source.Name.Value),
            TextTrimming = TextTrimming.CharacterEllipsis,
            [!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TextSecondaryBrush"),
        });
        foreach ((ElementSettingPart part, (_, ToggleButton button)) in _settings.Parts.Zip(_rows))
        {
            // Before the box at the end of the row.
            var detail = new TextBlock
            {
                Text = ElementSettingSummary.Describe(part),
                Margin = new Thickness(8, 0, 34, 0),
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Right,
                TextTrimming = TextTrimming.CharacterEllipsis,
                FontSize = 12,
                IsHitTestVisible = false,
                [!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TextSecondaryBrush"),
                [Grid.ColumnProperty] = 1,
            };
            // Keeps the room of the name, which the button draws.
            var name = new TextBlock { Text = (string)button.Content!, Margin = new Thickness(10, 0, 0, 0), Opacity = 0, IsHitTestVisible = false };
            Grid.SetColumnSpan(button, 2);
            rows.Children.Add(new Border
            {
                Child = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Children = { button, name, detail } },
                [!StyledElement.ThemeProperty] = new DynamicResourceExtension("PropertyFieldBorder"),
            });
        }

        _presenter = new DraggablePickerFlyoutPresenter
        {
            Title = Strings.PasteSettings,
            Width = 348,
            ShowHideButtons = true,
            AcceptText = Strings.Paste,
            Padding = new Thickness(8, 0, 8, 8),
            Content = rows,
        };
        _presenter.Confirmed += (_, _) => OnConfirmed();
        _presenter.Dismissed += (_, _) => Hide();
        return _presenter;
    }

    protected override void OnOpened()
    {
        base.OnOpened();
        Preview();
    }

    protected override void OnConfirmed()
    {
        SettingKind[] kinds = CheckedKinds;
        if (kinds.Length == 0 || _preview is not { IsOpen: true } preview) return;

        _preview = null;
        preview.Complete();
        _pasted(kinds);
        Hide();
    }

    // Each change starts from what the elements had, in a step of the history that is not made yet.
    private void Preview()
    {
        if (!IsOpen) return;

        EndPreview();
        SettingKind[] kinds = CheckedKinds;
        if (ConfirmButton is { } button) button.IsEnabled = kinds.Length > 0;
        if (_history.IsEditing) return;

        _preview = _history.BeginEdit(CommandNames.PasteSettings);
        // An undo takes it back as a whole.
        _preview.CancelRequested = Hide;
        using (_preview.Enter())
            ElementSettings.Paste(_settings.Source, _settings.Targets.Where(static element => ElementEditability.IsEditable(element)), kinds);
    }

    private void EndPreview()
    {
        _preview?.Dispose();
        _preview = null;
    }

    private Button? FindButton(string name)
        => _presenter?.GetVisualDescendants().OfType<Button>().FirstOrDefault(button => button.Name == name);
}
