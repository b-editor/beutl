using System.Runtime.InteropServices;

namespace Beutl.Threading;

/// <summary>Frees, when disposed, what was autoreleased on this thread since <see cref="Open"/>. Does nothing outside macOS.</summary>
/// <remarks>
/// A thread without a run loop has no pool of its own. What Metal and the system frameworks autorelease on it, and the
/// GPU memory those objects hold, would otherwise stay until the thread ends.
/// </remarks>
internal readonly struct AutoreleasePool : IDisposable
{
    private readonly nint _pool;

    private AutoreleasePool(nint pool) => _pool = pool;

    public static AutoreleasePool Open()
        => OperatingSystem.IsMacOS() ? new AutoreleasePool(objc_autoreleasePoolPush()) : default;

    public void Dispose()
    {
        if (_pool != 0)
            objc_autoreleasePoolPop(_pool);
    }

    [DllImport("/usr/lib/libobjc.dylib")]
    private static extern nint objc_autoreleasePoolPush();

    [DllImport("/usr/lib/libobjc.dylib")]
    private static extern void objc_autoreleasePoolPop(nint pool);
}
