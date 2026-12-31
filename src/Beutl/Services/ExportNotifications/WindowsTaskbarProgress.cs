using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;
using Avalonia.Controls;

namespace Beutl.Services.ExportNotifications;

// Windows: the bar in the button that a window has in the taskbar.
[SupportedOSPlatform("windows")]
[ExcludeFromCodeCoverage(Justification = "The taskbar is on Windows only; CI collects coverage on Linux.")]
internal sealed partial class WindowsTaskbarProgress(Window window) : IExportProgressDisplay
{
    private const uint InProcess = 1;
    private const int NoProgress = 0;
    private const int Normal = 2;
    private const ulong Total = 100;

    private ITaskbarList3? _taskbar;

    public void Show(double ratio)
    {
        if (Handle is not (not 0 and var handle)) return;

        ITaskbarList3 taskbar = GetTaskbar();
        Marshal.ThrowExceptionForHR(taskbar.SetProgressState(handle, Normal));
        // Nothing at all shows for zero.
        Marshal.ThrowExceptionForHR(taskbar.SetProgressValue(handle, (ulong)Math.Max(1, ratio * Total), Total));
    }

    public void Clear()
    {
        if (Handle is not (not 0 and var handle)) return;

        Marshal.ThrowExceptionForHR(GetTaskbar().SetProgressState(handle, NoProgress));
    }

    private nint Handle => window.TryGetPlatformHandle()?.Handle ?? 0;

    private ITaskbarList3 GetTaskbar()
    {
        if (_taskbar is not null) return _taskbar;

        Marshal.ThrowExceptionForHR(CoCreateInstance(
            new Guid("56FDF344-FD6D-11D0-958A-006097C9A090"), 0, InProcess, typeof(ITaskbarList3).GUID, out ITaskbarList3 taskbar));
        Marshal.ThrowExceptionForHR(taskbar.HrInit());
        return _taskbar = taskbar;
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid type, nint outer, uint context, in Guid id, out ITaskbarList3 instance);

    // With the methods of ITaskbarList and ITaskbarList2, which it goes on from.
    [GeneratedComInterface]
    [Guid("EA1AFB91-9E28-4B86-90E9-9E9F8A5EEFAF")]
    internal partial interface ITaskbarList3
    {
        [PreserveSig]
        int HrInit();

        [PreserveSig]
        int AddTab(nint window);

        [PreserveSig]
        int DeleteTab(nint window);

        [PreserveSig]
        int ActivateTab(nint window);

        [PreserveSig]
        int SetActiveAlt(nint window);

        [PreserveSig]
        int MarkFullscreenWindow(nint window, [MarshalAs(UnmanagedType.Bool)] bool isFullscreen);

        [PreserveSig]
        int SetProgressValue(nint window, ulong completed, ulong total);

        [PreserveSig]
        int SetProgressState(nint window, int state);
    }
}
