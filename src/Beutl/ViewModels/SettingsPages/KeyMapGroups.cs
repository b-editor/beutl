using Beutl.Api.Services;
using Beutl.Editor.Components.GraphEditorTab;
using Beutl.Editor.Components.NodeGraphTab;
using Beutl.Editor.Components.PathEditorTab;
using Beutl.Editor.Components.TimelineTab;
using Beutl.Services.PrimitiveImpls;

namespace Beutl.ViewModels.SettingsPages;

// Which group of the key map a command is in: what one does with it, and for a command of an extension the extension.
internal static class KeyMapGroups
{
    private static readonly HashSet<string> s_playback =
    [
        "editor.playPause", "editor.renderAndPlay", "editor.next", "editor.previous", "editor.seekStart", "editor.seekEnd",
        "editor.nextMarker", "editor.previousMarker", "editor.nextKeyFrame", "editor.previousKeyFrame",
        "editor.shuttleForward", "editor.shuttleForwardFine", "editor.shuttleBackward", "editor.shuttleBackwardFine", "editor.shuttleStop",
        "editor.toggleLoop", "editor.gotoTimecode",
        "timeline.previousEditPoint", "timeline.nextEditPoint", "timeline.playAroundEditPoint", "timeline.goToNextGap", "timeline.goToPreviousGap",
    ];

    // The tools and the view of the timeline. What else it has edits the elements.
    private static readonly HashSet<string> s_timeline =
    [
        "timeline.zoomIn", "timeline.zoomOut", "timeline.resetZoom", "timeline.fitAll", "timeline.fitSelection",
        "timeline.toggleRazorMode", "timeline.exitRazorMode", "timeline.toggleRippleMode", "timeline.toggleSlipMode", "timeline.exitSlipMode",
        "timeline.toggleRollMode", "timeline.exitRollMode", "timeline.toggleSlideMode", "timeline.exitSlideMode", "timeline.deselectEditPoint",
        "timeline.deleteFrameCache", "timeline.deleteAllFrameCache",
    ];

    private static readonly HashSet<string> s_scene3D =
    [
        SceneEditorExtension.GizmoTranslateCommandId, SceneEditorExtension.GizmoRotateCommandId, SceneEditorExtension.GizmoScaleCommandId,
        SceneEditorExtension.ToggleGizmoSpaceCommandId, SceneEditorExtension.ToggleViewport3DSnapCommandId, SceneEditorExtension.FrameSelected3DCommandId,
        SceneEditorExtension.ToggleViewport3DOrthoCommandId,
        SceneEditorExtension.Viewport3DFrontViewCommandId, SceneEditorExtension.Viewport3DBackViewCommandId, SceneEditorExtension.Viewport3DRightViewCommandId,
        SceneEditorExtension.Viewport3DLeftViewCommandId, SceneEditorExtension.Viewport3DTopViewCommandId, SceneEditorExtension.Viewport3DBottomViewCommandId,
    ];

    private static readonly HashSet<string> s_editing = ["main.undo", "main.redo", "editor.toggleMarker", "editor.recordNarration"];

    // Every other command stands where its extension has it.
    public static bool IsFirst(ContextCommandEntry command) => command.Definition.Id is "main.undo" or "main.redo";

    // Groups with a lower order come first, and those of extensions last.
    public static (int Order, string Title) Find(ContextCommandEntry command, Extension extension)
    {
        string id = command.Definition.Id;
        if (s_playback.Contains(id)) return (0, SettingsStrings.Keymap_Playback);
        if (s_editing.Contains(id)) return (1, Strings.Edit);
        if (s_timeline.Contains(id)) return (2, Strings.Timeline);

        return extension switch
        {
            TimelineTabExtension => (1, Strings.Edit),
            SceneEditorExtension when id == "editor.export" => (6, SettingsStrings.Keymap_FilesAndWindows),
            SceneEditorExtension => s_scene3D.Contains(id) ? (4, "3D") : (3, Strings.Preview),
            GraphEditorTabExtension or PathEditorTabExtension or NodeGraphTabExtension => (5, extension.DisplayName),
            MainViewExtension or ExtensionsToolWindowExtension => (6, SettingsStrings.Keymap_FilesAndWindows),
            _ => (7, extension.DisplayName),
        };
    }
}
