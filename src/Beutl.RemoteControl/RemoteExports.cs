using System.ComponentModel;
using System.Text.Json.Serialization;

namespace Beutl.RemoteControl;

// Exporting a project from the phone (#49): start an export, follow its progress, then download the finished video
// through files/downloadBegin with the exported OfferId.
public static class RemoteExportMethods
{
    public const string Capability = "exports";

    // Request: RemoteExportStartParams; result: RemoteExport.
    public const string Start = "exports/start";

    // Request: RemoteExportParams; result: RemoteExport.
    public const string Status = "exports/status";

    // Request: RemoteExportParams; result: RemoteExport.
    public const string Cancel = "exports/cancel";

    // Notification from the host: RemoteExport.
    public const string Changed = "exports/changed";
}

[JsonConverter(typeof(JsonStringEnumConverter<RemoteExportState>))]
public enum RemoteExportState
{
    [JsonStringEnumMemberName("running")]
    Running,

    [JsonStringEnumMemberName("completed")]
    Completed,

    [JsonStringEnumMemberName("failed")]
    Failed,

    [JsonStringEnumMemberName("cancelled")]
    Cancelled,
}

[Description("The parameters of exports/start: export a scene of a loaded project on the host.")]
public sealed record RemoteExportStartParams(
    [property: Description("The project's ID from projects/list.")] string ProjectId,
    [property: Description("The scene file path from projects/open; the project's opening scene when absent.")]
        string? Scene = null
);

[Description("The parameters of exports/status and exports/cancel.")]
public sealed record RemoteExportParams([property: Description("The export's ID from exports/start.")] string ExportId);

[Description("An export of a project scene, as the host reports its progress.")]
public sealed record RemoteExport(
    [property: Description("The export's ID.")] string ExportId,
    [property: Description("The project's ID.")] string ProjectId,
    [property: Description("The scene file path that was exported.")] string Scene,
    [property: Description("What the export is doing.")] RemoteExportState State,
    [property: Description("Frames written so far.")] int CompletedFrames,
    [property: Description("Frames in the exported scene.")] int TotalFrames,
    [property: Description("The finished file's name, once completed.")] string? FileName = null,
    [property: Description("The finished file's media type, once completed.")] string? MediaType = null,
    [property: Description("The offer ID for files/downloadBegin, once completed.")] string? OfferId = null,
    [property: Description("Why the export failed or was cancelled; absent otherwise.")] string? Message = null
);
