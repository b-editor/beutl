using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;

namespace Beutl.Services;

// A Windows shortcut (.lnk), read and written through the shell's own ShellLink object, which keeps every part of the
// file that Beutl does not change. ShellLink's threading model is Both, so it works on the thread pool's MTA threads.
// Dispose releases the COM object at once.
[SupportedOSPlatform("windows")]
[ExcludeFromCodeCoverage(Justification = "Shell link COM runs only on Windows; CI collects coverage on Linux.")]
internal sealed partial class WindowsShellLink : IDisposable
{
    // The longest path that GetPath and GetIconLocation return, the terminating null included.
    private const int MaxPath = 260;
    private const uint StgmRead = 0;
    private const uint ClsctxInprocServer = 1;

    private static readonly Guid s_shellLinkClsid = new("00021401-0000-0000-C000-000000000046");
    private static readonly Guid s_iunknownIid = new("00000000-0000-0000-C000-000000000046");
    private static readonly StrategyBasedComWrappers s_comWrappers = new();

    private readonly ComObject _object;
    private readonly IShellLinkW _link;
    private readonly IPersistFile _file;

    private WindowsShellLink(ComObject comObject)
    {
        _object = comObject;
        // ComObject is sealed, so the cast goes through object; at run time it asks the object for the interface.
        _link = (IShellLinkW)(object)comObject;
        _file = (IPersistFile)(object)comObject;
    }

    // An empty shortcut, to be given a target and saved.
    public static WindowsShellLink Create()
    {
        Marshal.ThrowExceptionForHR(
            CoCreateInstance(in s_shellLinkClsid, 0, ClsctxInprocServer, in s_iunknownIid, out nint unknown)
        );
        try
        {
            // A unique instance, so that Dispose can release it without waiting for a finalizer.
            return new WindowsShellLink(
                (ComObject)s_comWrappers.GetOrCreateObjectForComInstance(unknown, CreateObjectFlags.UniqueInstance)
            );
        }
        finally
        {
            Marshal.Release(unknown);
        }
    }

    // Reads the shortcut at path. It does not resolve the target, which could search the disk for a moved file.
    public static WindowsShellLink Load(string path)
    {
        WindowsShellLink link = Create();
        try
        {
            link._file.Load(path, StgmRead);
            return link;
        }
        catch
        {
            link.Dispose();
            throw;
        }
    }

    // The target's path, or an empty string when the shortcut points at something that is not a file.
    public unsafe string GetTargetPath()
    {
        char* buffer = stackalloc char[MaxPath];
        buffer[0] = '\0';
        _link.GetPath(buffer, MaxPath, 0, 0);
        return new string(buffer);
    }

    public void SetTargetPath(string path) => _link.SetPath(path);

    // The icon's file and index. An empty file means the target's own icon.
    public unsafe (string Path, int Index) GetIconLocation()
    {
        char* buffer = stackalloc char[MaxPath];
        buffer[0] = '\0';
        _link.GetIconLocation(buffer, MaxPath, out int index);
        return (new string(buffer), index);
    }

    public void SetIconLocation(string path, int index) => _link.SetIconLocation(path, index);

    public void Save(string path) => _file.Save(path, true);

    public void Dispose() => _object.FinalRelease();

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(
        in Guid clsid,
        nint outer,
        uint context,
        in Guid iid,
        out nint instance
    );

    // shobjidl_core.h, every method in order.
    [GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    internal unsafe partial interface IShellLinkW
    {
        void GetPath(char* file, int cch, nint findData, uint flags);

        void GetIDList(out nint idList);

        void SetIDList(nint idList);

        void GetDescription(char* name, int cch);

        void SetDescription(string name);

        void GetWorkingDirectory(char* directory, int cch);

        void SetWorkingDirectory(string directory);

        void GetArguments(char* arguments, int cch);

        void SetArguments(string arguments);

        void GetHotkey(out ushort hotkey);

        void SetHotkey(ushort hotkey);

        void GetShowCmd(out int showCmd);

        void SetShowCmd(int showCmd);

        void GetIconLocation(char* iconPath, int cch, out int index);

        void SetIconLocation(string iconPath, int index);

        void SetRelativePath(string relativePath, uint reserved);

        void Resolve(nint window, uint flags);

        void SetPath(string file);
    }

    // objidl.h: IPersist's one method, then IPersistFile's.
    [GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
    [Guid("0000010B-0000-0000-C000-000000000046")]
    internal partial interface IPersistFile
    {
        void GetClassID(out Guid classId);

        [PreserveSig]
        int IsDirty();

        void Load(string fileName, uint mode);

        void Save(string? fileName, [MarshalAs(UnmanagedType.Bool)] bool remember);

        void SaveCompleted(string fileName);

        void GetCurFile(out nint fileName);
    }
}
