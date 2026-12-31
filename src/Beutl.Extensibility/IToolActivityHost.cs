namespace Beutl.Extensibility;

/// <summary>Keeps the project of an editor loaded while a tool tab works for it.</summary>
/// <remarks>
/// Beutl unloads a project that is open in the background and has been idle for a while, which closes its tool tabs.
/// A tab holds an activity while work of its own runs that this would end, such as a download or a shell.
/// </remarks>
public interface IToolActivityHost
{
    /// <summary>Marks the start of a tab's work.</summary>
    /// <returns>The activity. Dispose it when the work ends, also when it fails or the tab closes.</returns>
    IDisposable BeginToolActivity();

    /// <summary>Marks the start of a tab's work in <paramref name="editor"/>.</summary>
    /// <returns>
    /// The activity, or <see langword="null"/> for an editor with no project to keep loaded.
    /// </returns>
    static IDisposable? Begin(IEditorContext editor)
        => (editor.GetService(typeof(IToolActivityHost)) as IToolActivityHost)?.BeginToolActivity();
}
