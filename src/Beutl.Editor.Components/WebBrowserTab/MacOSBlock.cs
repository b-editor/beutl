using System.Runtime.InteropServices;

namespace Beutl.Editor.Components.WebBrowserTab;

// Objective-C blocks whose body is an unmanaged callback. The callback gets the block first, and reads its state from it.
internal static unsafe partial class MacOSBlock
{
    private const string SystemLibrary = "/usr/lib/libSystem.B.dylib";
    private static readonly nint s_stackBlockClass = NativeLibrary.GetExport(
        NativeLibrary.Load(SystemLibrary),
        "_NSConcreteStackBlock"
    );
    private static readonly nint s_descriptor = CreateDescriptor();

    // Not beforefieldinit, so the libSystem lookup above runs only on first use, which is on macOS.
    static MacOSBlock() { }

    // The caller releases the block with BlockRelease, and whoever was given it keeps its own reference.
    internal static nint CreateBlock(nint callback, nint state)
    {
        var block = new Block
        {
            Isa = s_stackBlockClass,
            Invoke = callback,
            Descriptor = s_descriptor,
            State = state,
        };
        return BlockCopy(ref block);
    }

    internal static nint GetState(nint block) => ((Block*)block)->State;

    private static nint CreateDescriptor()
    {
        nint* descriptor = (nint*)NativeMemory.AllocZeroed((nuint)(2 * sizeof(nint)));
        descriptor[1] = sizeof(Block);
        return (nint)descriptor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Block
    {
        internal nint Isa;
        internal int Flags;
        internal int Reserved;
        internal nint Invoke;
        internal nint Descriptor;
        internal nint State;
    }

    [LibraryImport(SystemLibrary, EntryPoint = "_Block_copy")]
    private static partial nint BlockCopy(ref Block block);

    [LibraryImport(SystemLibrary, EntryPoint = "_Block_release")]
    internal static partial void BlockRelease(nint block);
}
