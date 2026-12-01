using Reactive.Bindings;

namespace Beutl.Editor.Components.VersionControlTab.ViewModels;

// The row pinned above the history while the working tree has changes.
internal sealed class VersionControlWorkingChangesRowViewModel(IReadOnlyReactiveProperty<string> summary)
{
    public string Title => Strings.VersionChange_SinceLastVersion;

    public string BadgeText => Strings.VersionChange_Working;

    public IReadOnlyReactiveProperty<string> Summary { get; } = summary;
}
