using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Beutl.Controls;

namespace Beutl.Editor.Components.FileBrowserTab.Services;

internal enum FileTrashResult
{
    Moved,

    // The user refused what the system asked, such as to delete a file that its drive keeps no trash for.
    Refused,

    // The system has no trash for the file.
    Unavailable,

    // The file could not be moved, such as one that is open in another app.
    Failed,
}

// Moves files and folders to the trash of the system, from where the user can take them back.
[ExcludeFromCodeCoverage(Justification = "Each system runs only its own part.")]
internal static partial class FileTrash
{
    public static Task<FileTrashResult> MoveAsync(string path)
    {
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (OperatingSystem.IsWindows())
            return RunOnShellThread(path);
        if (OperatingSystem.IsMacOS())
            return RunOnMacOS(path);

        return MoveOnLinuxAsync(path);
    }

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    // The shell can show a dialog and use COM, for which the threads of the pool are not set up.
    [SupportedOSPlatform("windows")]
    private static Task<FileTrashResult> RunOnShellThread(string path)
    {
        var completion = new TaskCompletionSource<FileTrashResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                completion.SetResult(MoveOnWindows(path));
            }
            catch (Exception ex)
            {
                completion.SetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "Beutl.FileTrash",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    [SupportedOSPlatform("windows")]
    private static unsafe FileTrashResult MoveOnWindows(string path)
    {
        const uint FO_DELETE = 3;
        const ushort FOF_SILENT = 0x4;
        const ushort FOF_NOCONFIRMATION = 0x10;
        const ushort FOF_ALLOWUNDO = 0x40;
        const ushort FOF_NOERRORUI = 0x400;
        // Asks before a file is deleted for good, as one on a network drive is.
        const ushort FOF_WANTNUKEWARNING = 0x4000;

        // A list of paths, each with a null at its end, and one more at the end of the list.
        fixed (char* from = path + "\0")
        {
            var operation = new ShellFileOperation
            {
                Function = FO_DELETE,
                From = from,
                Flags = FOF_SILENT | FOF_NOCONFIRMATION | FOF_ALLOWUNDO | FOF_NOERRORUI | FOF_WANTNUKEWARNING,
            };
            int error = SHFileOperation(&operation);
            if (!Exists(path))
                return FileTrashResult.Moved;

            // Where there is no trash, the system has asked by itself.
            return error == 0 && operation.AnyOperationsAborted != 0 ? FileTrashResult.Refused : FileTrashResult.Failed;
        }
    }

    [SupportedOSPlatform("macos")]
    private static Task<FileTrashResult> RunOnMacOS(string path) => Task.Run(() => MoveOnMacOS(path));

    [SupportedOSPlatform("macos")]
    private static unsafe FileTrashResult MoveOnMacOS(string path)
    {
        // NSFeatureUnsupportedError, for a volume without a trash.
        const nint Unsupported = 3328;

        nint pool = ObjCRuntime.Send(
            ObjCRuntime.Send(ObjCRuntime.GetClass("NSAutoreleasePool"), ObjCRuntime.Selector("alloc")), ObjCRuntime.Selector("init"));
        try
        {
            nint url = ObjCRuntime.Send(
                ObjCRuntime.GetClass("NSURL"), ObjCRuntime.Selector("fileURLWithPath:"), ObjCRuntime.AutoreleasedString(path));
            nint manager = ObjCRuntime.Send(ObjCRuntime.GetClass("NSFileManager"), ObjCRuntime.Selector("defaultManager"));
            nint error = 0;
            if (ObjCRuntime.SendBool(manager, ObjCRuntime.Selector("trashItemAtURL:resultingItemURL:error:"), url, 0, (nint)(&error)))
                return FileTrashResult.Moved;

            return error != 0 && ObjCRuntime.Send(error, ObjCRuntime.Selector("code")) == Unsupported
                ? FileTrashResult.Unavailable
                : FileTrashResult.Failed;
        }
        finally
        {
            ObjCRuntime.SendVoid(pool, ObjCRuntime.Selector("drain"));
        }
    }

    // gio comes with GLib. It asks the portal from inside a Flatpak. A name alone would also start one in the current directory.
    private static async Task<FileTrashResult> MoveOnLinuxAsync(string path)
    {
        string? gio = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator)
            .Where(Path.IsPathFullyQualified)
            .Select(directory => Path.Combine(directory, "gio"))
            .FirstOrDefault(File.Exists);
        if (gio == null) return FileTrashResult.Unavailable;

        try
        {
            var startInfo = new ProcessStartInfo(gio)
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            startInfo.ArgumentList.Add("trash");
            startInfo.ArgumentList.Add("--");
            startInfo.ArgumentList.Add(path);
            using Process process = Process.Start(startInfo)!;
            await Task.WhenAll(
                process.StandardError.ReadToEndAsync(), process.StandardOutput.ReadToEndAsync(), process.WaitForExitAsync());
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return FileTrashResult.Unavailable;
        }

        return Exists(path) ? FileTrashResult.Unavailable : FileTrashResult.Moved;
    }

    [LibraryImport("shell32.dll", EntryPoint = "SHFileOperationW")]
    private static unsafe partial int SHFileOperation(ShellFileOperation* operation);

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct ShellFileOperation
    {
        public nint Window;
        public uint Function;
        public char* From;
        public char* To;
        public ushort Flags;
        public int AnyOperationsAborted;
        public nint NameMappings;
        public char* ProgressTitle;
    }
}
