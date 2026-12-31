using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Beutl.RemoteControl;

// Exports that a linked computer makes for the client. The client sends what an export is made from as contents
// (RemoteContentMethods), with a RemoteComputerExportJob that says what each of them is, or names a scene of the host. From the
// start on the host goes on by itself, whether the client stays or not, and keeps what came of it for a day.
public static class RemoteComputerExportMethods
{
    public const string Capability = "computers.exports";

    // Request: RemoteComputerExportNeeds; result: RemoteComputerExportProblems.
    public const string Check = "computers/exports/check";
    // Request: RemoteComputerExportInstallParams; result: RemoteComputerExportInstallResult. Installs what the check has found
    // missing. The same request again changes nothing, and waits for the installation that the first one has started.
    public const string Install = "computers/exports/install";
    // Request: RemoteComputerExportStartParams; result: RemoteComputerExport. The same request again changes nothing, so
    // it can be repeated when the answer was lost. ContentsChanged names contents that the host does not have.
    public const string Start = "computers/exports/start";
    // Request: RemoteComputerExportParams; result: RemoteComputerExport. ExportNotFound when there is none, and
    // CapabilityNotNegotiated when the computer that asks is not linked any more.
    public const string Status = "computers/exports/status";
    // Request: RemoteComputerExportParams; no result. Stops the export when it has not ended, and deletes what came of it.
    public const string Remove = "computers/exports/remove";
    // Notification from the host: RemoteComputerExport.
    public const string Changed = "computers/exports/changed";

    // The host also exports the scenes that it has itself, and checks them: RemoteComputerExportNeeds.Scene.
    public const string SceneCapability = "computers.exports.scenes";
    // Request: RemoteComputerExportSceneParams; result: RemoteComputerExport. The same request again changes nothing. From then on it is an
    // export like the others.
    public const string StartScene = "computers/exports/startScene";
}

[Description("The parameters of computers/exports/check: what an export needs of the host. Nothing has been sent for it yet.")]
public sealed record RemoteComputerExportNeeds(
    [property: Description("The oldest version of Beutl that can read the project.")] string MinAppVersion,
    [property: Description("The types that the project file names, as it writes them.")] IReadOnlyList<string> Types,
    [property: Description("The endings of the media files, such as \".mov\".")] IReadOnlyList<string> MediaTypes,
    [property: Description("What the export writes.")] RemoteComputerExportFormat Format,
    [property: Description("The scene, when it is one of the host, which then looks for its media instead; absent for one that the client sends.")] RemoteComputerExportScene? Scene = null);

[Description("A part of a scene.")]
public sealed record RemoteComputerExportRange(
    [property: Description("Where it starts, in seconds from the scene's start.")] double Start,
    [property: Description("Its length in seconds.")] double Length);

[Description("A scene that the host has itself.")]
public sealed record RemoteComputerExportScene(
    [property: Description("The project's ID from projects/list.")] string ProjectId,
    [property: Description("The scene's path from projects/open.")] string Scene,
    [property: Description("The part that is exported; absent for all of it.")] RemoteComputerExportRange? Range = null);

[Description("The result of computers/exports/check.")]
public sealed record RemoteComputerExportProblems(
    [property: Description("What keeps the host from making the export; empty when nothing does.")] IReadOnlyList<RemoteComputerExportProblem> Problems,
    [property: Description("Whether the host gives the sound of an export the loudness that is asked for. Hosts before 2.0.0-preview.26 do not, and leave it as it is mixed.")] bool SetsLoudness = false);

[JsonConverter(typeof(JsonStringEnumConverter<RemoteComputerExportProblemKind>))]
public enum RemoteComputerExportProblemKind
{
    // The project needs a newer Beutl.
    [JsonStringEnumMemberName("outdated")] Outdated,
    // Names has the types that the host does not know, as it lacks an extension or has another version of it.
    [JsonStringEnumMemberName("types")] Types,
    // Names has the IDs of software that Beutl would first have to install, such as "ffmpeg".
    [JsonStringEnumMemberName("component")] Component,
    // The host cannot write the format.
    [JsonStringEnumMemberName("format")] Format,
    // Names has the paths of the files that the host cannot open, and only their names for a scene of its own.
    [JsonStringEnumMemberName("media")] Media,
    // The drive of the host is full.
    [JsonStringEnumMemberName("storage")] Storage,
    // Message says what went wrong.
    [JsonStringEnumMemberName("other")] Other,
}

[Description("Why the host cannot make an export, or why one failed.")]
public sealed record RemoteComputerExportProblem(
    [property: Description("What kind of problem it is.")] RemoteComputerExportProblemKind Kind,
    [property: Description("What it is about, depending on the kind.")] IReadOnlyList<string>? Names = null,
    [property: Description("What the host says about it, in its user's language.")] string? Message = null);

[Description("The parameters of computers/exports/install, which has one of them.")]
public sealed record RemoteComputerExportInstallParams(
    [property: Description("The ID of software that Beutl installs, such as \"ffmpeg\".")] string? Component = null,
    [property: Description("The package of an extension. The host has it as contents, which the client has sent.")] RemoteContent? Extension = null);

[JsonConverter(typeof(JsonStringEnumConverter<RemoteComputerExportInstallState>))]
public enum RemoteComputerExportInstallState
{
    // Exports can use it now.
    [JsonStringEnumMemberName("installed")] Installed,
    // Exports can use the extension once Beutl has been started again on the host.
    [JsonStringEnumMemberName("restart")] Restart,
    // The host has another version of the extension, which stays.
    [JsonStringEnumMemberName("otherVersion")] OtherVersion,
    // The extension needs a newer Beutl than that of the host.
    [JsonStringEnumMemberName("outdated")] Outdated,
    [JsonStringEnumMemberName("failed")] Failed,
}

[Description("The result of computers/exports/install.")]
public sealed record RemoteComputerExportInstallResult(
    [property: Description("What came of it.")] RemoteComputerExportInstallState State,
    [property: Description("With \"otherVersion\", the version of the extension that the host has; absent for a build that has none.")] string? Version = null);

[Description("What an export writes. A host that has the client's encoder uses it with its settings, and any other host an encoder of its own for the same format.")]
public sealed record RemoteComputerExportFormat(
    [property: Description("The ending of the file, such as \".mp4\".")] string FileType,
    [property: Description("The type of the client's encoder.")] string Encoder,
    [property: Description("The picture; absent when the file has none.")] RemoteComputerExportVideo? Video = null,
    [property: Description("The sound; absent when the file has none.")] RemoteComputerExportAudio? Audio = null);

[Description("The picture that an export writes.")]
public sealed record RemoteComputerExportVideo(
    [property: Description("Its width in pixels.")] int Width,
    [property: Description("Its height in pixels.")] int Height,
    [property: Description("Frames per second as a fraction, such as \"30000/1001\".")] string FrameRate,
    [property: Description("Such as \"H.264\", \"HEVC\" or \"ProRes 422\"; absent when the file type decides it.")] string? Codec = null,
    [property: Description("Bits per second; absent when the picture decides it.")] int? BitRate = null,
    [property: Description("Frames from one key frame to the next; absent when the encoder decides it.")] int? KeyframeInterval = null,
    [property: Description("\"Sdr\", \"Hdr10\" or \"Hlg\"; absent when the settings are none of these.")] string? DynamicRange = null);

[Description("The sound that an export writes.")]
public sealed record RemoteComputerExportAudio(
    [property: Description("Samples per second.")] int SampleRate,
    [property: Description("The number of channels.")] int Channels,
    [property: Description("Such as \"AAC\", \"MP3\" or \"PCM\"; absent when the file type decides it.")] string? Codec = null,
    [property: Description("Bits per second; absent when nothing is lost.")] int? BitRate = null);

[Description("A file of an export.")]
public sealed record RemoteComputerExportFile(
    [property: Description("Its path in the folder of the export, with \"/\" between the parts.")] string Path,
    [property: Description("Its contents.")] RemoteContent Content,
    [property: Description("What the export reads from a media file on the client, which the host has to be able to read as well: \"Video\", \"Audio\" or \"AudioVideo\".")] string? Streams = null);

[Description("A face of a font as the client knows it.")]
public sealed record RemoteComputerExportFontFace(
    [property: Description("Its PostScript name.")] string Name,
    [property: Description("Its family.")] string Family,
    [property: Description("Its weight: 400 is regular, and 700 is bold.")] int Weight,
    [property: Description("\"Normal\", \"Italic\" or \"Oblique\".")] string Style);

[Description("How the client knows the fonts of an export. Every system reads the families and the weights of a font in its own way, and has a default font of its own.")]
public sealed record RemoteComputerExportFonts(
    [property: Description("The faces of the fonts among the files.")] IReadOnlyList<RemoteComputerExportFontFace> Faces,
    [property: Description("The family of a text that names none.")] string Default,
    [property: Description("The families that stand in for characters that a font lacks, in this order. They come with Beutl.")] IReadOnlyList<string> Fallback,
    [property: Description("The family of emoji, which comes with Beutl; absent when there is none.")] string? Emoji = null);

// Not a message: the client sends it as contents of its own, since it can be larger than a message may be.
[Description("What an export is made from.")]
public sealed record RemoteComputerExportJob(
    [property: Description("The name of the file that the export writes.")] string FileName,
    [property: Description("The path of the project file, which is one of the files. Its references to the others are \"beutl-media:export/\" followed by their paths.")] string Project,
    [property: Description("The ID of the scene that is exported, from its start to its end.")] Guid Scene,
    [property: Description("The files, which the host has as contents.")] IReadOnlyList<RemoteComputerExportFile> Files,
    [property: Description("What the export writes.")] RemoteComputerExportFormat Format,
    [property: Description("The settings that the client's encoder has for the picture, as it writes them.")] JsonElement? VideoSettings = null,
    [property: Description("The settings that the client's encoder has for the sound, as it writes them.")] JsonElement? AudioSettings = null,
    [property: Description("How the frames of the scene fill a picture with another aspect ratio: \"Letterbox\", \"Crop\" or \"BlurredBackground\".")] string FrameFit = "Letterbox",
    [property: Description("How many times larger the scene is rendered in each direction.")] int Supersampling = 1,
    [property: Description("How many bytes the file may have; absent for any number.")] long? SizeLimit = null,
    [property: Description("The IDs of objects that the client cannot read either, such as those of an extension that is not installed. The export leaves them out.")] IReadOnlyList<Guid>? Unreadable = null,
    [property: Description("The fonts of the texts.")] RemoteComputerExportFonts? Fonts = null,
    [property: Description("The loudness that the sound gets, in LUFS; absent to leave it as it is mixed.")] double? Loudness = null,
    [property: Description("What no peak of a sound with a loudness goes above, in dBTP; absent for -1.")] double? PeakLimit = null)
{
    // The name of the folder of the export in references to its files.
    public const string FolderName = "export";
}

[Description("The parameters of computers/exports/start.")]
public sealed record RemoteComputerExportStartParams(
    [property: Description("The export's ID, which the client chooses.")] Guid Id,
    [property: Description("The contents of a RemoteComputerExportJob.")] RemoteContent Job);

[Description("The parameters of computers/exports/startScene. The host exports the scene as it is when it gets them.")]
public sealed record RemoteComputerExportSceneParams(
    [property: Description("The export's ID, which the client chooses.")] Guid Id,
    [property: Description("Another one each time that the user asks for the export. The same one again gets what has begun, also when the scene has changed since.")] Guid Request,
    [property: Description("The scene that is exported.")] RemoteComputerExportScene Scene,
    [property: Description("The name of the file that the export writes.")] string FileName,
    [property: Description("What the export writes.")] RemoteComputerExportFormat Format,
    [property: Description("The settings that the client's encoder has for the picture, as it writes them.")] JsonElement? VideoSettings = null,
    [property: Description("The settings that the client's encoder has for the sound, as it writes them.")] JsonElement? AudioSettings = null,
    [property: Description("How the frames of the scene fill a picture with another aspect ratio: \"Letterbox\", \"Crop\" or \"BlurredBackground\".")] string FrameFit = "Letterbox",
    [property: Description("How many times larger the scene is rendered in each direction.")] int Supersampling = 1,
    [property: Description("How many bytes the file may have; absent for any number.")] long? SizeLimit = null,
    [property: Description("The loudness that the sound gets, in LUFS; absent to leave it as it is mixed.")] double? Loudness = null,
    [property: Description("What no peak of a sound with a loudness goes above, in dBTP; absent for -1.")] double? PeakLimit = null);

[Description("The parameters of computers/exports/status and computers/exports/remove.")]
public sealed record RemoteComputerExportParams(
    [property: Description("The export's ID.")] Guid Id);

[JsonConverter(typeof(JsonStringEnumConverter<RemoteComputerExportState>))]
public enum RemoteComputerExportState
{
    // Another export has to end first.
    [JsonStringEnumMemberName("waiting")] Waiting,
    [JsonStringEnumMemberName("running")] Running,
    [JsonStringEnumMemberName("completed")] Completed,
    [JsonStringEnumMemberName("failed")] Failed,
    // The host's user stopped it.
    [JsonStringEnumMemberName("stopped")] Stopped,
}

[Description("An export that the host makes for the client.")]
public sealed record RemoteComputerExport(
    [property: Description("The export's ID.")] Guid Id,
    [property: Description("What it is doing.")] RemoteComputerExportState State,
    [property: Description("How much of it is done, from 0 to 1, while it runs.")] double? Ratio = null,
    [property: Description("How many seconds the rest will take, once that can be told.")] double? RemainingSeconds = null,
    [property: Description("The contents of a RemoteComputerExportResults, once it is completed. The client gets them on the direct connection, and those of the files with them.")] RemoteContent? Results = null,
    [property: Description("Why it failed.")] RemoteComputerExportProblem? Problem = null);

// Not a message either: an export can write thousands of pictures.
[Description("What came of an export.")]
public sealed record RemoteComputerExportResults(
    [property: Description("The files that it wrote. The first one is the one that was asked for.")] IReadOnlyList<RemoteComputerExportFile> Files,
    [property: Description("How loud the sound came out in LUFS, when the job asked for a loudness.")] double? Loudness = null);
