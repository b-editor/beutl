using Avalonia.Data.Converters;
using Beutl.Editor.Components.Converters;

namespace Beutl.Editor.Components.VersionControlTab.ViewModels;

// What a selected version's change list compares the version with. The order is the switch's.
internal enum VersionCommitChangesMode
{
    // Its first parent: the changes the version recorded.
    InThisVersion,

    // The working tree: what changed since the version.
    FromNow,
}

internal static class VersionCommitChangesModes
{
    public static IValueConverter IndexConverter { get; } =
        new EnumIndexConverter<VersionCommitChangesMode>(VersionCommitChangesMode.InThisVersion);
}
