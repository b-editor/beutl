using Avalonia.Media;
using Avalonia.Media.Immutable;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Editor.VersionControl.Changes;
using Beutl.ProjectSystem;
using FluentIcons.Common;

namespace Beutl.Editor.Components.VersionControlTab.ViewModels;

// Writes times as the user's time display setting does, at the frame rate of the scene a change belongs to.
internal sealed class VersionChangeRowFormatter(TimeDisplayFormat format, Func<string, Rational> frameRateOf)
{
    public string FormatTime(string scenePath, MediaTime time) =>
        TimeDisplayFormatter.Format(time, frameRateOf(scenePath), format);

    public string FormatValue(string scenePath, ProjectChangeValue value) =>
        value.Time is { } time ? FormatTime(scenePath, time) : value.Text;
}

// Turns a change set into the rows of the list: per scene the scene's own items, then its elements with their changes,
// then the other files and what was left out.
internal static class VersionChangeRowBuilder
{
    public static List<VersionChangeRowViewModel> Build(
        VersionChangeListContent content,
        VersionChangeRowFormatter formatter,
        Func<string, bool> isExpanded,
        Func<string, bool> isDiffExpanded,
        Action<VersionChangeElementRowViewModel> expandedChanged,
        Action<VersionChangeFileRowViewModel> diffExpandedChanged
    )
    {
        var rows = new List<VersionChangeRowViewModel>();
        if (content.IsFileListOnly)
        {
            rows.Add(new VersionChangeNoteRowViewModel("note:files-only", Strings.VersionChange_FileListOnly));
        }

        IReadOnlyList<SceneChanges> scenes = content.Changes.Scenes;
        foreach (SceneChanges scene in scenes)
        {
            if (scenes.Count > 1)
            {
                rows.Add(new VersionChangeSceneRowViewModel(scene.ScenePath, scene.SceneName));
            }

            if (scene.SceneItems.Count > 0)
            {
                rows.Add(
                    new VersionChangeSectionRowViewModel(
                        $"section:{scene.ScenePath}:scene",
                        Strings.VersionChange_SceneSection
                    )
                );
                for (int i = 0; i < scene.SceneItems.Count; i++)
                {
                    rows.Add(CreateItem(scene, null, scene.SceneItems[i], i, formatter));
                }
            }

            if (scene.Elements.Count > 0)
            {
                rows.Add(
                    new VersionChangeSectionRowViewModel(
                        $"section:{scene.ScenePath}:elements",
                        Format(Strings.VersionChange_ElementsFormat, scene.Elements.Count)
                    )
                );
                foreach (ElementChanges element in scene.Elements)
                {
                    rows.Add(CreateElement(scene, element, formatter, isExpanded, expandedChanged));
                }
            }
        }

        IReadOnlyList<OtherFileChange> files = content.Changes.OtherFiles;
        if (files.Count > 0)
        {
            rows.Add(
                new VersionChangeSectionRowViewModel(
                    "section:files",
                    Format(Strings.VersionChange_OtherFilesFormat, files.Count)
                )
            );
            foreach (OtherFileChange file in files)
            {
                rows.Add(
                    new VersionChangeFileRowViewModel(
                        file,
                        isDiffExpanded(VersionChangeFileRowViewModel.FileKey(file.Path)),
                        diffExpandedChanged
                    )
                );
            }
        }

        if (content.OmittedFileCount > 0)
        {
            rows.Add(
                new VersionChangeNoteRowViewModel(
                    "note:omitted",
                    Format(Strings.VersionChange_MoreFilesFormat, content.OmittedFileCount)
                )
            );
        }

        return rows;
    }

    // "Scenes 1 · Elements 8 · Markers 1 · Files 2", leaving out what did not change.
    public static string Summarize(VersionChangeListContent content)
    {
        int scenes = 0;
        int elements = 0;
        int markers = 0;
        int sceneSettings = 0;
        foreach (SceneChanges scene in content.Changes.Scenes)
        {
            elements += scene.Elements.Count;
            foreach (ProjectChange item in scene.SceneItems)
            {
                if (item.Kind is ProjectChangeKind.SceneAdded or ProjectChangeKind.SceneRemoved)
                {
                    scenes += item.Count;
                }
                else if (
                    item.Kind
                    is ProjectChangeKind.MarkerAdded
                        or ProjectChangeKind.MarkerRemoved
                        or ProjectChangeKind.MarkerChanged
                )
                {
                    markers += item.Count;
                }
                else
                {
                    sceneSettings += item.Count;
                }
            }
        }

        var parts = new List<string>(5);
        if (scenes > 0)
            parts.Add(Format(Strings.VersionChange_ScenesFormat, scenes));
        if (elements > 0)
            parts.Add(Format(Strings.VersionChange_ElementsFormat, elements));
        if (markers > 0)
            parts.Add(Format(Strings.VersionChange_MarkersFormat, markers));
        if (sceneSettings > 0)
            parts.Add(Format(Strings.VersionChange_SceneSettingsFormat, sceneSettings));
        if (content.Changes.OtherFiles.Count > 0)
        {
            parts.Add(Format(Strings.VersionChange_FilesFormat, content.Changes.OtherFiles.Count));
        }

        return string.Join(" · ", parts);
    }

    private static VersionChangeElementRowViewModel CreateElement(
        SceneChanges scene,
        ElementChanges element,
        VersionChangeRowFormatter formatter,
        Func<string, bool> isExpanded,
        Action<VersionChangeElementRowViewModel> expandedChanged
    )
    {
        var children = new List<VersionChangeItemRowViewModel>(element.Items.Count);
        for (int i = 0; i < element.Items.Count; i++)
        {
            ProjectChange item = element.Items[i];
            // The badge of an added or removed element already says so.
            if (item.Kind is ProjectChangeKind.ElementAdded or ProjectChangeKind.ElementRemoved)
            {
                continue;
            }

            children.Add(CreateItem(scene, element, item, i, formatter));
        }

        string detail = string.Format(
            CultureInfo.CurrentCulture,
            Strings.VersionChange_ElementSpanFormat,
            element.Layer,
            formatter.FormatTime(scene.ScenePath, element.Start),
            formatter.FormatTime(scene.ScenePath, element.Start + element.Length)
        );
        return new VersionChangeElementRowViewModel(
            scene.ScenePath,
            element,
            detail,
            children,
            isExpanded(VersionChangeElementRowViewModel.ElementKey(scene.ScenePath, element.ElementId)),
            expandedChanged
        );
    }

    private static VersionChangeItemRowViewModel CreateItem(
        SceneChanges scene,
        ElementChanges? element,
        ProjectChange item,
        int index,
        VersionChangeRowFormatter formatter
    )
    {
        string owner = element is null
            ? $"scene:{scene.ScenePath}"
            : VersionChangeElementRowViewModel.ElementKey(scene.ScenePath, element.ElementId);
        bool live = element is not null && element.Status != ElementChangeStatus.Removed;
        return new VersionChangeItemRowViewModel(
            $"item:{owner}:{index}:{item.Kind}:{item.PropertyName}:{item.KeyFrameId}:{item.MarkerId}",
            new VersionChangeTarget(scene.ScenePath, element, item),
            GetIcon(item),
            item.Count > 1 ? $"{item.Title} ×{item.Count.ToString(CultureInfo.CurrentCulture)}" : item.Title,
            item.Time is { } time ? formatter.FormatTime(scene.ScenePath, time) : null,
            CreateValue(scene, item.OldValue, formatter),
            CreateValue(scene, item.NewValue, formatter),
            // The element's timing is edited on the timeline, not in Element Property.
            canRevealProperties: live
                && item.PropertyName is not null
                && item.Kind is not (ProjectChangeKind.Moved or ProjectChangeKind.Trimmed),
            // A removed key frame has nothing left to show in the Graph Editor.
            canOpenGraphEditor: live
                && item.KeyFrameId is not null
                && item.Kind
                    is ProjectChangeKind.KeyFrameAdded
                        or ProjectChangeKind.KeyFrameMoved
                        or ProjectChangeKind.KeyFrameValueChanged
                        or ProjectChangeKind.KeyFrameEasingChanged
        );
    }

    private static (string Text, IBrush? Swatch)? CreateValue(
        SceneChanges scene,
        ProjectChangeValue? value,
        VersionChangeRowFormatter formatter
    )
    {
        if (value is null)
        {
            return null;
        }

        IBrush? swatch = value.Color is { } color ? new ImmutableSolidColorBrush(color.ToAvaColor()) : null;
        return (formatter.FormatValue(scene.ScenePath, value), swatch);
    }

    private static Icon GetIcon(ProjectChange item) =>
        item.Kind switch
        {
            ProjectChangeKind.ElementAdded or ProjectChangeKind.ObjectAdded or ProjectChangeKind.SceneAdded => Icon.Add,
            ProjectChangeKind.ElementRemoved or ProjectChangeKind.ObjectRemoved or ProjectChangeKind.SceneRemoved =>
                Icon.Delete,
            ProjectChangeKind.Moved when item.PropertyName == nameof(Element.ZIndex) => Icon.ArrowSort,
            ProjectChangeKind.Moved => Icon.ArrowMove,
            ProjectChangeKind.Trimmed => Icon.ArrowAutofitWidth,
            ProjectChangeKind.ObjectReordered => Icon.ArrowSort,
            ProjectChangeKind.ObjectReplaced => Icon.ArrowSwap,
            ProjectChangeKind.PropertyChanged => Icon.Edit,
            ProjectChangeKind.AnimationAdded or ProjectChangeKind.AnimationRemoved => Icon.DataTrending,
            ProjectChangeKind.KeyFrameAdded
            or ProjectChangeKind.KeyFrameRemoved
            or ProjectChangeKind.KeyFrameMoved
            or ProjectChangeKind.KeyFrameValueChanged
            or ProjectChangeKind.KeyFrameEasingChanged => Icon.Diamond,
            ProjectChangeKind.ExpressionSet
            or ProjectChangeKind.ExpressionChanged
            or ProjectChangeKind.ExpressionRemoved => Icon.MathFormula,
            ProjectChangeKind.MarkerAdded or ProjectChangeKind.MarkerRemoved or ProjectChangeKind.MarkerChanged =>
                Icon.Flag,
            ProjectChangeKind.LayerSettingChanged => Icon.Layer,
            ProjectChangeKind.GroupChanged => Icon.Group,
            ProjectChangeKind.ElementSettingChanged or ProjectChangeKind.SceneSettingChanged => Icon.Settings,
            ProjectChangeKind.ElementInclusionChanged => Icon.Document,
            ProjectChangeKind.NodeGraphChanged => Icon.Organization,
            _ => Icon.Info,
        };

    private static string Format(string format, int count) => string.Format(CultureInfo.CurrentCulture, format, count);
}
