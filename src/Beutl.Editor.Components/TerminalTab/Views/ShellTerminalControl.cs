using Avalonia.Input;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using RoyalTerminal.Avalonia.Controls;
using RoyalTerminal.Avalonia.Services;
using RoyalTerminal.Terminal;

namespace Beutl.Editor.Components.TerminalTab.Views;

internal sealed class ShellTerminalControl : TerminalControl, IStandardEditTarget
{
    public ShellTerminalControl()
    {
        MouseShiftCapturePolicy = TerminalMouseShiftCapturePolicy.Never;
        // Leave plain Ctrl+V available to the shell (quoted insert).
        ShortcutConfiguration = new TerminalShortcutConfiguration(pasteGestures:
        [
            new(Key.V, KeyModifiers.Meta),
            new(Key.V, KeyModifiers.Control | KeyModifiers.Shift),
            new(Key.Insert, KeyModifiers.Shift),
        ]);
    }

    // The shell can take the keys of these actions as input.
    public bool TryExecuteEditAction(StandardEditAction action)
    {
        switch (action)
        {
            case StandardEditAction.Cut:
                _ = RunClipboardActionAsync(CutSelectionAsync);
                return true;
            case StandardEditAction.Copy:
                _ = RunClipboardActionAsync(CopySelectionAsync);
                return true;
            case StandardEditAction.Paste:
                _ = RunClipboardActionAsync(PasteAsync);
                return true;
            case StandardEditAction.SelectAll:
                SelectAll();
                return true;
            default:
                return false;
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        // RoyalTerminal gives Ctrl+C interrupts priority over its built-in clipboard shortcuts.
        if (e.Key == Key.C && HasSelection
            && e.KeyModifiers is KeyModifiers.Control or (KeyModifiers.Control | KeyModifiers.Shift))
        {
            e.Handled = true;
            _ = RunClipboardActionAsync(CutSelectionAsync);
            return;
        }

        base.OnKeyDown(e);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        // TUIs that request mouse reports own the click. Shift reserves it for local selection.
        bool reportsMouse = TerminalSessionService.ModeSource is ITerminalMouseReportingStateSource { MouseReportingEnabled: true };
        if (e.GetCurrentPoint(this).Properties.PointerUpdateKind == PointerUpdateKind.RightButtonPressed
            && (!reportsMouse || e.KeyModifiers.HasFlag(KeyModifiers.Shift)))
        {
            Focus();
            e.Handled = true;
            _ = RunClipboardActionAsync(HasSelection ? CutSelectionAsync : PasteAsync);
            return;
        }

        base.OnPointerPressed(e);
    }

    private static async Task RunClipboardActionAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            Log.CreateLogger<ShellTerminalControl>().LogWarning(ex, "Could not access the terminal clipboard");
        }
    }
}
