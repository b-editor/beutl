using System.Runtime.InteropServices;
using Beutl.Threading;

namespace Beutl.UnitTests.Threading;

[TestFixture]
[Platform("MacOSX")]
public sealed class DispatcherAutoreleasePoolTests
{
    private const string ObjC = "/usr/lib/libobjc.dylib";

    private Dispatcher _dispatcher = null!;

    // Holds a weak reference, which Objective-C clears when it frees the object. It has to stay at one address.
    private nint _weakReference;

    [SetUp]
    public void SetUp()
    {
        _weakReference = Marshal.AllocHGlobal(nint.Size);
        objc_initWeak(_weakReference, 0);
        _dispatcher = Dispatcher.Spawn();
        _dispatcher.Thread.IsBackground = true;
    }

    [TearDown]
    public void TearDown()
    {
        _dispatcher.Shutdown();
        bool ended = _dispatcher.Thread.Join(TimeSpan.FromSeconds(5));
        objc_destroyWeak(_weakReference);
        Marshal.FreeHGlobal(_weakReference);
        Assert.That(ended, Is.True);
    }

    [Test]
    public void AutoreleasedObject_IsFreedWhenItsOperationEnds()
    {
        bool aliveInItsOperation = _dispatcher.Invoke(() =>
        {
            AutoreleaseNewObject();
            return IsObjectAlive();
        });
        bool aliveInTheNextOperation = _dispatcher.Invoke(IsObjectAlive);

        Assert.That(aliveInItsOperation, Is.True);
        Assert.That(aliveInTheNextOperation, Is.False);
    }

    [Test]
    public void AutoreleasedObject_IsFreedWhenItsOperationThrows()
    {
        bool aliveInItsOperation = false;
        _dispatcher.UnhandledException += (_, args) => args.Handled = true;

        _dispatcher.Dispatch(() =>
        {
            AutoreleaseNewObject();
            aliveInItsOperation = IsObjectAlive();
            throw new InvalidOperationException("The operation failed.");
        });
        bool aliveInTheNextOperation = _dispatcher.Invoke(IsObjectAlive);

        Assert.That(aliveInItsOperation, Is.True);
        Assert.That(aliveInTheNextOperation, Is.False);
    }

    private void AutoreleaseNewObject()
    {
        nint instance = objc_msgSend(objc_getClass("NSObject"), sel_registerName("new"));
        objc_storeWeak(_weakReference, instance);
        objc_autorelease(instance);
    }

    private bool IsObjectAlive()
    {
        nint instance = objc_loadWeakRetained(_weakReference);
        if (instance == 0)
            return false;

        objc_release(instance);
        return true;
    }

    [DllImport(ObjC)]
    private static extern nint objc_getClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(ObjC)]
    private static extern nint sel_registerName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(ObjC)]
    private static extern nint objc_msgSend(nint receiver, nint selector);

    [DllImport(ObjC)]
    private static extern nint objc_autorelease(nint instance);

    [DllImport(ObjC)]
    private static extern void objc_release(nint instance);

    [DllImport(ObjC)]
    private static extern nint objc_initWeak(nint location, nint instance);

    [DllImport(ObjC)]
    private static extern nint objc_storeWeak(nint location, nint instance);

    [DllImport(ObjC)]
    private static extern nint objc_loadWeakRetained(nint location);

    [DllImport(ObjC)]
    private static extern void objc_destroyWeak(nint location);
}
