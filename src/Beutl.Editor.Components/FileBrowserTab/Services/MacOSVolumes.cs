using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using Beutl.Controls;

namespace Beutl.Editor.Components.FileBrowserTab.Services;

// The volumes that Finder shows. The folder /Volumes also has hidden ones, such as Recovery, and folders that Time Machine
// keeps for itself.
[ExcludeFromCodeCoverage(Justification = "CI collects coverage on Linux.")]
[SupportedOSPlatform("macos")]
internal static class MacOSVolumes
{
    // Takes some milliseconds, and longer where a network drive does not answer.
    public static IReadOnlyList<(string Path, string Name)> Find()
    {
        const nint SkipHiddenVolumes = 1 << 1;

        nint pool = ObjCRuntime.Send(
            ObjCRuntime.Send(ObjCRuntime.GetClass("NSAutoreleasePool"), ObjCRuntime.Selector("alloc")), ObjCRuntime.Selector("init"));
        try
        {
            nint manager = ObjCRuntime.Send(ObjCRuntime.GetClass("NSFileManager"), ObjCRuntime.Selector("defaultManager"));
            nint urls = ObjCRuntime.Send(
                manager, ObjCRuntime.Selector("mountedVolumeURLsIncludingResourceValuesForKeys:options:"), 0, SkipHiddenVolumes);
            nint count = ObjCRuntime.Send(urls, ObjCRuntime.Selector("count"));
            var volumes = new List<(string Path, string Name)>();
            for (nint i = 0; i < count; i++)
            {
                nint path = ObjCRuntime.Send(ObjCRuntime.Send(urls, ObjCRuntime.Selector("objectAtIndex:"), i), ObjCRuntime.Selector("path"));
                if (ObjCRuntime.ToManagedString(path) is not { Length: > 0 } root || IsTimeMachine(root)) continue;

                string? name = ObjCRuntime.ToManagedString(ObjCRuntime.Send(manager, ObjCRuntime.Selector("displayNameAtPath:"), path));
                volumes.Add((root, string.IsNullOrEmpty(name) ? Path.GetFileName(root) : name));
            }

            return volumes;
        }
        finally
        {
            ObjCRuntime.SendVoid(pool, ObjCRuntime.Selector("drain"));
        }
    }

    // A volume that has only backups, which apps are not allowed to look into.
    private static bool IsTimeMachine(string root) => File.Exists(Path.Combine(root, "backup_manifest.plist"));
}
