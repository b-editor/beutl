using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Beutl.CefWorker.Interop;

/// <summary>
/// Reference counting of the native objects CEF shares with the worker, and the strings that cross the boundary.
/// </summary>
/// <remarks>
/// An object the worker implements is a block of native memory: the struct CEF reads, then the handle of the managed
/// object that answers its callbacks, then the reference count. CEF owns the references it takes; the worker owns the one
/// it started with. A reference passed to CEF as an argument, or returned from a callback, is one the callee takes over,
/// so it is added first. The same holds the other way round: CEF adds a reference to each object it passes to a callback
/// (the browser, a frame, a request, a callback object), and the callback releases it when it is done. Not <c>self</c>,
/// strings, rectangles or paint buffers, which CEF lends for the call and which are no references.
/// </remarks>
internal static unsafe class CefObjects
{
    private const int TrailerSize = 16;

    public static void* Allocate(int structSize, object owner)
    {
        int trailerOffset = (structSize + 7) & ~7;
        byte* memory = (byte*)NativeMemory.AllocZeroed((nuint)(trailerOffset + TrailerSize));
        *(nint*)(memory + trailerOffset) = GCHandle.ToIntPtr(GCHandle.Alloc(owner));
        *(int*)(memory + trailerOffset + 8) = 1;

        var header = (cef_base_ref_counted_t*)memory;
        header->size = (nuint)structSize;
        header->add_ref = &AddRefThunk;
        header->release = &ReleaseThunk;
        header->has_one_ref = &HasOneRefThunk;
        header->has_at_least_one_ref = &HasAtLeastOneRefThunk;
        return memory;
    }

    /// <summary>The managed object that implements the native object <paramref name="self"/>.</summary>
    public static T Owner<T>(void* self)
        where T : class
        => (T)GCHandle.FromIntPtr(*(nint*)Trailer(self)).Target!;

    public static void AddRef(void* obj)
    {
        if (obj != null)
        {
            ((cef_base_ref_counted_t*)obj)->add_ref((cef_base_ref_counted_t*)obj);
        }
    }

    public static void Release(void* obj)
    {
        if (obj != null)
        {
            ((cef_base_ref_counted_t*)obj)->release((cef_base_ref_counted_t*)obj);
        }
    }

    private static byte* Trailer(void* self)
    {
        nuint size = ((cef_base_ref_counted_t*)self)->size;
        return (byte*)self + (((int)size + 7) & ~7);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void AddRefThunk(cef_base_ref_counted_t* self)
        => Interlocked.Increment(ref *(int*)(Trailer(self) + 8));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReleaseThunk(cef_base_ref_counted_t* self)
    {
        byte* trailer = Trailer(self);
        if (Interlocked.Decrement(ref *(int*)(trailer + 8)) != 0)
        {
            return 0;
        }

        GCHandle handle = GCHandle.FromIntPtr(*(nint*)trailer);
        object? owner = handle.Target;
        handle.Free();
        NativeMemory.Free(self);
        if (owner is IDisposable disposable)
        {
            try
            {
                disposable.Dispose();
            }
            catch (Exception ex)
            {
                WorkerLog.Warning("A CEF handler failed during disposal.", ex);
            }
        }

        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HasOneRefThunk(cef_base_ref_counted_t* self)
        => Volatile.Read(ref *(int*)(Trailer(self) + 8)) == 1 ? 1 : 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HasAtLeastOneRefThunk(cef_base_ref_counted_t* self)
        => Volatile.Read(ref *(int*)(Trailer(self) + 8)) >= 1 ? 1 : 0;

    // ---- strings ----

    /// <summary>The text of a string CEF lends for the duration of a call.</summary>
    public static string? ToManaged(cef_string_t* value)
        => value == null || value->str == null ? null : new string(value->str, 0, (int)value->length);

    /// <summary>The text of a string CEF handed over, which is freed here.</summary>
    public static string? Consume(cef_string_t* userFree)
    {
        if (userFree == null)
        {
            return null;
        }

        try
        {
            return ToManaged(userFree);
        }
        finally
        {
            CefLibrary.cef_string_userfree_utf16_free(userFree);
        }
    }

    /// <summary>Copies <paramref name="value"/> into <paramref name="destination"/>, which then has to be cleared.</summary>
    public static void Set(cef_string_t* destination, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            CefLibrary.cef_string_utf16_clear(destination);
            return;
        }

        fixed (char* chars = value)
        {
            CefLibrary.cef_string_utf16_set(chars, (nuint)value.Length, destination, 1);
        }
    }
}

/// <summary>A CEF string that is cleared when the scope ends. It lives on the stack, so its address is stable.</summary>
internal unsafe ref struct ScopedCefString
{
    private cef_string_t _value;

    public ScopedCefString(string? value)
    {
        _value = default;
        CefObjects.Set((cef_string_t*)Unsafe.AsPointer(ref _value), value);
    }

    public readonly cef_string_t* Pointer => (cef_string_t*)Unsafe.AsPointer(ref Unsafe.AsRef(in _value));

    public readonly void Dispose() => CefLibrary.cef_string_utf16_clear(Pointer);
}

/// <summary>
/// A native object the worker implements, whose callbacks are answered by <c>this</c> object.
/// </summary>
/// <typeparam name="TNative">The struct of the CEF interface.</typeparam>
internal abstract unsafe class CefHandler<TNative>
    where TNative : unmanaged
{
    protected CefHandler()
    {
        Native = (TNative*)CefObjects.Allocate(sizeof(TNative), this);
        // The derived class fills in its callbacks; none runs before CEF is given the object.
        // ReSharper disable once VirtualMemberCallInConstructor
        Fill(Native);
    }

    /// <summary>The object, without a reference added.</summary>
    public TNative* Native { get; }

    /// <summary>The object with a reference added, for the callee that takes it over.</summary>
    public TNative* Share()
    {
        CefObjects.AddRef(Native);
        return Native;
    }

    /// <summary>Gives up the reference the object started with.</summary>
    public void Release() => CefObjects.Release(Native);

    protected abstract void Fill(TNative* native);

    protected static T Of<T>(void* self)
        where T : class
        => CefObjects.Owner<T>(self);
}
