namespace Beutl.Extensibility;

/// <summary>An action of the Edit menu that the focused control can take before the editor does.</summary>
public enum StandardEditAction
{
    Undo,
    Redo,
    Cut,
    Copy,
    Paste,
    SelectAll,
    Delete
}

/// <summary>A text-entry control that carries out actions of the Edit menu itself.</summary>
/// <remarks>
/// <para>
/// A control marked with <see cref="ContextCommandInput.IsTextInputProperty"/> gets the clipboard and selection
/// actions of the Edit menu as the key press of their standard shortcut. Implement this interface on a control that
/// uses those keys for something else, such as a terminal, where Ctrl+V belongs to the shell.
/// </para>
/// <para>
/// The menu inside the window asks the focused control, or else its nearest ancestor that implements this interface.
/// The macOS menu bar always sends the key press.
/// </para>
/// </remarks>
public interface IStandardEditTarget
{
    /// <summary>Carries out <paramref name="action"/>, or starts to.</summary>
    /// <returns>
    /// <see langword="false"/> to get the action as a key press instead. Return <see langword="true"/> for an action
    /// that has nothing to do now, such as Copy without a selection.
    /// </returns>
    bool TryExecuteEditAction(StandardEditAction action);
}
