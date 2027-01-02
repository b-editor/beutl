using System.Reactive.Disposables;

namespace Beutl.NodeGraph;

// While ports are read from files, which hold all of each, what an entry leaves out is gone from the port. Otherwise, as in a
// patch, the port keeps it. The scope is the thread's, so it must not span an await.
internal static class WholePortRead
{
    [ThreadStatic]
    private static int t_scopes;

    public static bool IsActive => t_scopes > 0;

    public static IDisposable Enter()
    {
        t_scopes++;
        return Disposable.Create(static () => t_scopes--);
    }
}
