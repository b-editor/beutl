namespace Beutl.Editor.Components.Helpers;

// The project a tool tab works for. Its idle unload sees only activity leases, so a tab holds one while work of its
// own runs, such as a download or a shell, which closing the project would end (#4950).
internal interface IToolActivityHost
{
    IDisposable BeginToolActivity();

    // Null for an editor with no project to keep loaded, as in tests.
    static IDisposable? Begin(IEditorContext editor)
        => (editor.GetService(typeof(IToolActivityHost)) as IToolActivityHost)?.BeginToolActivity();
}
