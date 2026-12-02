using Avalonia;
using Beutl.Controls;
using Beutl.ViewModels.SettingsPages;

namespace Beutl.Pages.SettingsPages;

// Ties a settings row to the settings.json settings it edits (#5089), so that the row shows the "Per environment" badge
// and the mark of values that differ between the environments. A row of settings that are not synced has no Keys.
internal static class SettingsSyncRow
{
    // The settings the row edits, each as "Section.Key", separated by spaces.
    public static readonly AttachedProperty<string?> KeysProperty =
        AvaloniaProperty.RegisterAttached<OptionsDisplayItem, string?>("Keys", typeof(SettingsSyncRow));

    // The dialog's settings sync view model, which the dialog sets on itself and its rows inherit.
    public static readonly AttachedProperty<SettingsSyncScopeViewModel?> SourceProperty =
        AvaloniaProperty.RegisterAttached<StyledElement, SettingsSyncScopeViewModel?>(
            "Source", typeof(SettingsSyncRow), inherits: true);

    static SettingsSyncRow()
    {
        KeysProperty.Changed.AddClassHandler<OptionsDisplayItem>((row, _) => Update(row));
        SourceProperty.Changed.AddClassHandler<OptionsDisplayItem>((row, _) => Update(row));
    }

    public static string? GetKeys(OptionsDisplayItem row) => row.GetValue(KeysProperty);

    public static void SetKeys(OptionsDisplayItem row, string? value) => row.SetValue(KeysProperty, value);

    public static SettingsSyncScopeViewModel? GetSource(StyledElement element) => element.GetValue(SourceProperty);

    public static void SetSource(StyledElement element, SettingsSyncScopeViewModel? value)
        => element.SetValue(SourceProperty, value);

    internal static string[] SplitKeys(string? keys)
        => keys?.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];

    private static void Update(OptionsDisplayItem row)
    {
        if (row.HeaderAccessory is SettingsSyncRowIndicator)
            row.HeaderAccessory = null;

        if (GetSource(row) is not { } source || SplitKeys(GetKeys(row)) is not { Length: > 0 } keys)
            return;

        SettingsSyncRowViewModel viewModel = source.CreateRow(keys);
        if (viewModel.Keys.Count > 0)
            row.HeaderAccessory = new SettingsSyncRowIndicator { DataContext = viewModel };
    }
}
