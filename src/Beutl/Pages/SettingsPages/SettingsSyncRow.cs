using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.ViewModels.SettingsPages;

namespace Beutl.Pages.SettingsPages;

// Ties a settings row to the settings.json settings it edits (#5089), so that the row shows the "Per environment" badge
// and the mark of values that differ between the environments. A row of settings that are not synced has no Keys.
//
// While another environment is chosen in the dialog's scope selector (#5192), a row follows what its view model says:
// its editor gives way to the value as text for a setting only its own PC sets, and the row hides when this PC does not
// know that environment's value, which is every row without Keys. A part of a page that is no row and is about this PC,
// such as a section's title or a button, is marked ThisEnvironmentOnly and hides with them.
internal static class SettingsSyncRow
{
    // The settings the row edits, each as "Section.Key", separated by spaces.
    public static readonly AttachedProperty<string?> KeysProperty = AvaloniaProperty.RegisterAttached<
        OptionsDisplayItem,
        string?
    >("Keys", typeof(SettingsSyncRow));

    // The dialog's settings sync view model, which the dialog sets on itself and its rows inherit.
    public static readonly AttachedProperty<SettingsSyncScopeViewModel?> SourceProperty =
        AvaloniaProperty.RegisterAttached<StyledElement, SettingsSyncScopeViewModel?>(
            "Source",
            typeof(SettingsSyncRow),
            inherits: true
        );

    // Whether a part of a settings page is about this PC only, and so is not shown for another environment.
    public static readonly AttachedProperty<bool> ThisEnvironmentOnlyProperty = AvaloniaProperty.RegisterAttached<
        Control,
        bool
    >("ThisEnvironmentOnly", typeof(SettingsSyncRow));

    // What follows the dialog for a row or a part while it is in the dialog.
    private static readonly AttachedProperty<IDisposable?> FollowerProperty = AvaloniaProperty.RegisterAttached<
        Control,
        IDisposable?
    >("Follower", typeof(SettingsSyncRow));

    static SettingsSyncRow()
    {
        KeysProperty.Changed.AddClassHandler<OptionsDisplayItem>((row, _) => Update(row));
        SourceProperty.Changed.AddClassHandler<Control>((control, _) => Update(control));
        ThisEnvironmentOnlyProperty.Changed.AddClassHandler<Control>((control, _) => Update(control));
    }

    public static string? GetKeys(OptionsDisplayItem row) => row.GetValue(KeysProperty);

    public static void SetKeys(OptionsDisplayItem row, string? value) => row.SetValue(KeysProperty, value);

    public static SettingsSyncScopeViewModel? GetSource(StyledElement element) => element.GetValue(SourceProperty);

    public static void SetSource(StyledElement element, SettingsSyncScopeViewModel? value) =>
        element.SetValue(SourceProperty, value);

    public static bool GetThisEnvironmentOnly(Control control) => control.GetValue(ThisEnvironmentOnlyProperty);

    public static void SetThisEnvironmentOnly(Control control, bool value) =>
        control.SetValue(ThisEnvironmentOnlyProperty, value);

    internal static string[] SplitKeys(string? keys) =>
        keys?.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];

    // Whether the control shows as far as its page says, whatever hides it for another environment.
    internal static bool IsShownByItsPage(Control control) =>
        control.GetBaseValue(Visual.IsVisibleProperty).GetValueOrDefault(true);

    private static void Update(Control control)
    {
        if (
            control is not OptionsDisplayItem
            && !GetThisEnvironmentOnly(control)
            && control.GetValue(FollowerProperty) is null
        )
            return;

        control.GetValue(FollowerProperty)?.Dispose();
        control.ClearValue(FollowerProperty);
        if (control is OptionsDisplayItem { HeaderAccessory: SettingsSyncRowIndicator } shown)
            shown.HeaderAccessory = null;

        if (GetSource(control) is not { } source)
            return;

        if (control is OptionsDisplayItem row)
        {
            SettingsSyncRowViewModel viewModel = source.CreateRow(SplitKeys(GetKeys(row)));
            if (viewModel.Keys.Count > 0)
                row.HeaderAccessory = new SettingsSyncRowIndicator { DataContext = viewModel };

            row.SetValue(FollowerProperty, new RowFollower(row, viewModel));
        }
        else if (GetThisEnvironmentOnly(control))
        {
            control.SetValue(FollowerProperty, new PartFollower(control, source));
        }
    }

    // Hides a control over whatever its page says of its visibility, and gives that back.
    private sealed class Hider(Control control)
    {
        private IDisposable? _hidden;

        public void Set(bool hidden)
        {
            if (hidden)
            {
                _hidden ??= control.SetValue(Visual.IsVisibleProperty, false, BindingPriority.Animation);
            }
            else
            {
                _hidden?.Dispose();
                _hidden = null;
            }
        }
    }

    // A row while it is in the dialog: it takes part in the page's scope while its page shows it, and shows as its view
    // model says for the environment chosen.
    private sealed class RowFollower : IDisposable
    {
        private readonly OptionsDisplayItem _row;
        private readonly SettingsSyncRowViewModel _viewModel;
        private readonly Hider _hider;
        private IDisposable? _visibility;
        private IDisposable? _presentation;

        // The row's editor, kept while the value's text stands in for it.
        private Control? _editor;
        private bool _showsText;

        public RowFollower(OptionsDisplayItem row, SettingsSyncRowViewModel viewModel)
        {
            _row = row;
            _viewModel = viewModel;
            _hider = new Hider(row);
            row.AttachedToVisualTree += OnAttached;
            row.DetachedFromVisualTree += OnDetached;
            if (row.IsAttachedToVisualTree())
                Start();
        }

        public void Dispose()
        {
            _row.AttachedToVisualTree -= OnAttached;
            _row.DetachedFromVisualTree -= OnDetached;
            Stop();
        }

        private void OnAttached(object? sender, VisualTreeAttachmentEventArgs e) => Start();

        private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e) => Stop();

        private void Start()
        {
            if (_presentation is not null)
                return;

            _presentation = _viewModel.Presentation.Subscribe(Show);
            // The first value comes at once, which attaches a row that is shown.
            _visibility = _row.GetObservable(Visual.IsVisibleProperty).Subscribe(_ => UpdateAttachment());
        }

        private void Stop()
        {
            _visibility?.Dispose();
            _visibility = null;
            _presentation?.Dispose();
            _presentation = null;
            _viewModel.Detach();
            Show(SettingsSyncRowPresentation.Editable);
        }

        // A row takes part while its page shows it. A row its page hides, such as one for a feature this platform lacks,
        // is not a setting the page's scope selector acts on. A row hidden for the environment chosen still is: the
        // selector that can choose another one stays.
        private void UpdateAttachment()
        {
            // The row's own visibility is what changes; what contains it is read as it is.
            if (IsShownByItsPage(_row) && _row.GetVisualParent() is not { IsEffectivelyVisible: false })
                _viewModel.Attach();
            else
                _viewModel.Detach();
        }

        private void Show(SettingsSyncRowPresentation presentation)
        {
            _hider.Set(presentation.Mode == SettingsSyncRowMode.Hidden);
            if (presentation.Mode == SettingsSyncRowMode.ReadOnly)
            {
                if (!_showsText)
                {
                    _editor = _row.ActionButton;
                    _showsText = true;
                }

                _row.ActionButton = CreateValueText(presentation, _editor);
            }
            else if (_showsText)
            {
                _showsText = false;
                _row.ActionButton = _editor;
                _editor = null;
            }
        }

        // Where the editor was and as wide as it at least, so that the row's words wrap as they do beside the editor. The
        // text ends where the page's editors end.
        private static Control CreateValueText(SettingsSyncRowPresentation presentation, Control? editor)
        {
            double width = editor is { MinWidth: > 0 and var minimum } ? minimum : 0;
            var text = new TextBlock
            {
                Text = presentation.ValueText,
                MaxWidth = Math.Max(width, 250),
                TextTrimming = TextTrimming.CharacterEllipsis,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
            };
            text.Bind(TextBlock.ForegroundProperty, text.GetResourceObservable("TextFillColorSecondaryBrush"));
            // The border takes the pointer over the whole of the text's box, for the tooltip that says why there is no
            // editor.
            var host = new Border
            {
                Name = "ReadOnlyValue",
                MinWidth = width,
                MinHeight = 32,
                Background = Brushes.Transparent,
                VerticalAlignment = VerticalAlignment.Center,
                Child = text,
            };
            ToolTip.SetTip(host, presentation.ToolTip);
            AutomationProperties.SetName(host, presentation.ValueText);
            AutomationProperties.SetHelpText(host, presentation.ToolTip);
            return host;
        }
    }

    // A part of a page that is about this PC only, while it is in the dialog.
    private sealed class PartFollower : IDisposable
    {
        private readonly Control _part;
        private readonly SettingsSyncScopeViewModel _source;
        private readonly Hider _hider;
        private IDisposable? _subscription;

        public PartFollower(Control part, SettingsSyncScopeViewModel source)
        {
            _part = part;
            _source = source;
            _hider = new Hider(part);
            part.AttachedToVisualTree += OnAttached;
            part.DetachedFromVisualTree += OnDetached;
            if (part.IsAttachedToVisualTree())
                Start();
        }

        public void Dispose()
        {
            _part.AttachedToVisualTree -= OnAttached;
            _part.DetachedFromVisualTree -= OnDetached;
            Stop();
        }

        private void OnAttached(object? sender, VisualTreeAttachmentEventArgs e) => Start();

        private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e) => Stop();

        private void Start() => _subscription ??= _source.IsOtherEnvironmentShown.Subscribe(_hider.Set);

        private void Stop()
        {
            _subscription?.Dispose();
            _subscription = null;
            _hider.Set(false);
        }
    }
}
