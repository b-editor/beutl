namespace Beutl.AgentToolkit.Common;

public static class ErrorCode
{
    public const string ValidationRejected = "validation_rejected";
    public const string MediaNotFound = "media_not_found";
    public const string MediaUnsupported = "media_unsupported";
    public const string UnknownType = "unknown_type";
    public const string StaleHandle = "stale_handle";
    public const string RenderingUnavailable = "rendering_unavailable";
    public const string RenderTargetAllocationFailed = "render_target_allocation_failed";
    public const string CodecUnavailable = "codec_unavailable";
    public const string SchemaVersionMismatch = "schema_version_mismatch";
    public const string UnsupportedFileVersion = "unsupported_file_version";
    public const string NoActiveEditorSession = "no_active_editor_session";
    public const string DestructiveIntent = "destructive_intent";
    public const string ProjectConflict = "project_conflict";
    public const string WorkspaceBusy = "workspace_busy";
    public const string AiUnavailable = "ai_unavailable";
    public const string AiGenerationFailed = "ai_generation_failed";
    public const string AiJobNotFound = "ai_job_not_found";
    public const string ExtensionToolUnavailable = "extension_tool_unavailable";
    public const string ExtensionToolFailed = "extension_tool_failed";
    public const string InstanceUnavailable = "instance_unavailable";
    public const string LiveUnavailable = "live_unavailable";
    public const string UserEditing = "user_editing";
    public const string Cancelled = "cancelled";
    public const string StoppedByUser = "stopped_by_user";
    public const string OutputNotPublished = "output_not_published";
    public const string BrowserUnavailable = "browser_unavailable";
    public const string BrowserPermissionDenied = "browser_permission_denied";
    public const string BrowserPageChanged = "browser_page_changed";
    public const string BrowserScriptFailed = "browser_script_failed";
    public const string BrowserDownloadFailed = "browser_download_failed";
    public const string FeedbackRateLimited = "feedback_rate_limited";
    public const string FeedbackUnavailable = "feedback_unavailable";
}
