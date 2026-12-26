using Beutl.Media;

namespace Beutl.Editor.VersionControl.Changes;

// One side of a comparison. Keys are repository-relative paths with forward slashes.
// A path that is absent, or mapped to null, does not exist on that side.
internal sealed class ProjectFileSnapshot(IReadOnlyDictionary<string, byte[]?> files)
{
    public IReadOnlyDictionary<string, byte[]?> Files { get; } = files;
}

internal sealed record SceneDescriptor(string ScenePath, string Name);

// Scenes of the open project, so element files can be grouped by the scene whose folder holds them.
internal sealed record ProjectChangeContext(IReadOnlyList<SceneDescriptor> Scenes);

internal sealed record ProjectChangeSet(IReadOnlyList<SceneChanges> Scenes, IReadOnlyList<OtherFileChange> OtherFiles)
{
    public bool IsEmpty => Scenes.Count == 0 && OtherFiles.Count == 0;
}

internal sealed record SceneChanges(
    string ScenePath,
    string SceneName,
    IReadOnlyList<ProjectChange> SceneItems,
    IReadOnlyList<ElementChanges> Elements
);

internal enum ElementChangeStatus
{
    Added,
    Removed,
    Modified,
}

internal sealed record ElementChanges(
    Guid ElementId,
    ElementChangeStatus Status,
    string Name,
    string ElementPath,
    int Layer,
    MediaTime Start,
    MediaTime Length,
    Color AccentColor,
    IReadOnlyList<ProjectChange> Items
);

internal enum ProjectChangeKind
{
    ElementAdded,
    ElementRemoved,
    Moved,
    Trimmed,
    ElementSettingChanged,
    ObjectAdded,
    ObjectRemoved,
    ObjectReordered,
    ObjectReplaced,
    PropertyChanged,
    AnimationAdded,
    AnimationRemoved,
    KeyFrameAdded,
    KeyFrameRemoved,
    KeyFrameMoved,
    KeyFrameValueChanged,
    KeyFrameEasingChanged,
    ExpressionSet,
    ExpressionChanged,
    ExpressionRemoved,
    MarkerAdded,
    MarkerRemoved,
    MarkerChanged,
    LayerSettingChanged,
    GroupChanged,
    SceneAdded,
    SceneRemoved,
    SceneSettingChanged,
    ElementInclusionChanged,
    NodeGraphChanged,
    Other,
}

internal sealed record ProjectChange(
    ProjectChangeKind Kind,
    string Title,
    string? Path,
    ProjectChangeValue? OldValue,
    ProjectChangeValue? NewValue,
    MediaTime? Time,
    IReadOnlyList<Guid> ObjectPath,
    string? PropertyName,
    Guid? KeyFrameId = null,
    Guid? MarkerId = null,
    int Count = 1
);

// A value to show. When Time is set the view formats it with the user's time display setting.
internal sealed record ProjectChangeValue(string Text, Color? Color = null, MediaTime? Time = null);

internal sealed record OtherFileChange(string Path, FileChangeStatus Status, bool IsText);
