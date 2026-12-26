using System.Collections.Frozen;

namespace Beutl.AgentToolkit.Live;

/// <summary>
/// The tools that take a <c>sceneId</c> inside a running editor: headless tools whose counterpart
/// there takes a scene instead of a file session. The editor's scene router and the installed server
/// share this set, so the schema the server advertises is exactly what the editor accepts.
/// </summary>
public static class AgentHostSceneRouting
{
    public const string SceneIdArgument = "sceneId";

    // What the editor and the installed server answer a call that does not name a valid scene.
    public const string InvalidSceneMessage = "Pass a valid sceneId on every scene tool call.";
    public const string InvalidSceneHint = "Call list_scenes on the target instance to discover scene IDs.";

    // Scene-bound tools: the editor requires sceneId on them.
    public static readonly FrozenSet<string> SceneRequired = FrozenSet.ToFrozenSet(
        [
            "read_document_summary",
            "search_elements",
            "read_document",
            "apply_edit",
            "duplicate_object",
            "list_markers",
            "add_marker",
            "edit_marker",
            "remove_marker",
            "split_elements",
            "slip_elements",
            "ripple_delete",
            "ripple_trim",
            "close_gap",
            "duplicate_elements",
            "roll_elements",
            "slide_elements",
            "split_on_silence",
            "split_on_cuts",
            "find_gaps",
            "close_all_gaps",
            "save_element_template",
            "add_element_from_template",
            "save_object_template",
            "apply_object_template",
            "read_version_control_status",
            "read_version_control_history",
            "commit_project",
            "read_node_graph",
            "edit_node_graph",
            "read_scene3d",
            "generate_proxies",
            "read_proxy_status",
            "remove_proxies",
            "scan_missing_media",
            "relink_missing_media",
            "import_subtitles",
            "list_subtitles",
            "export_subtitles",
            "plan_composition",
            "apply_composition",
            "measure_object_bounds",
            "undo",
            "redo",
            "read_history",
            "reload_from_disk",
            "render_still",
            "render_storyboard",
            "measure_frame_differences",
            "compare_scene_with_media",
            "check_scene",
            "export_video",
            "add_scene",
            "save_project",
        ],
        StringComparer.Ordinal
    );

    // Tools that accept sceneId but also work without one. get_started summarizes the Elements of the
    // scene it is given.
    public static readonly FrozenSet<string> SceneOptional = FrozenSet.ToFrozenSet(
        [
            "get_started",
            "read_operation_status",
            "list_compositions",
            "render_composition_patch",
            "measure_audio_loudness",
            "detect_cuts",
        ],
        StringComparer.Ordinal
    );

    public static bool AcceptsScene(string toolName) =>
        SceneRequired.Contains(toolName) || SceneOptional.Contains(toolName);
}
