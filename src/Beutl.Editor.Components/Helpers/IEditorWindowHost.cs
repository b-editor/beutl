using Avalonia.Controls;

namespace Beutl.Editor.Components.Helpers;

// The window that shows an editor, as a service of the editor context. What belongs to the editor, such as a tool tab or one
// of its services, asks its questions and opens its pickers there, whichever window the user is in. Look it up when
// something is to show, as the editor can be shown somewhere else by then.
internal interface IEditorWindowHost
{
    // Null before the window is made, and once it has closed.
    Window? Window { get; }

    bool IsWindowClosed { get; }

    // The window for a dialog or a picker. Null once it has closed: nobody can answer there any more, and the work goes on as
    // if the user had canceled. An editor that never had a window, as in a test, uses the window used last.
    Window? FindWindow() => Window ?? (IsWindowClosed ? null : AppHelper.GetTopLevel() as Window);

    // The same for an editor context. That of an extension does not know its window, and uses the window used last.
    static Window? Find(IServiceProvider editor)
        => editor.GetService(typeof(IEditorWindowHost)) is IEditorWindowHost host
            ? host.FindWindow()
            : AppHelper.GetTopLevel() as Window;
}
