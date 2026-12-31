using System.Collections;
using System.ComponentModel;
using System.Globalization;
using System.Text.Json.Serialization;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Extensions;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Workspace;
using Beutl.Animation;
using Beutl.Editor;
using Beutl.Engine;
using Beutl.JsonConverters;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Utilities;
using ModelContextProtocol.Server;
using NuGet.Versioning;

namespace Beutl.AgentToolkit.Tools;

public sealed record SceneSummary(string SceneId, string Name, int Width, int Height, string Start, string Duration, int Elements)
{
    public string? SceneFile { get; init; }
}

public sealed record SessionSummary(IReadOnlyList<SceneSummary> Scenes);

public sealed record RecoveryIncident(
    string SceneId,
    string SceneName,
    string ElementFile,
    string Reason,
    string? TypeName,
    string? Message);

public sealed record OpenProjectResponse(string Session, string Source, SessionSummary Summary)
{
    public IReadOnlyList<string> Warnings { get; init; } = [];

    public IReadOnlyList<RecoveryIncident> RecoveryIncidents { get; init; } = [];

    /// <summary>
    /// The Beutl version that last saved the project, as its project file records it, or <see langword="null"/>
    /// when the file records none or the value is not a version.
    /// </summary>
    public string? LastSavedWith { get; init; }
}

public sealed record CreateProjectResponse(string Session, string SavedPath, SessionSummary Summary)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Warnings { get; init; }
}

public sealed record AddSceneResponse(string SceneId, string Session, SessionSummary Summary);

public sealed record SaveProjectResponse(string SavedPath)
{
    public bool Saved { get; init; } = true;

    public string? Session { get; init; }

    public string? Source { get; init; }

    public string? Message { get; init; }
}

public sealed record OperationStatusResponse(
    bool HasActiveSession,
    string? Session,
    string? Source,
    bool? IsDirty,
    bool SaveProjectSupported,
    bool HasLongRunningOperation,
    string Message);

[McpServerToolType]
public sealed partial class SessionTools(
    IProjectSessionGateway projects,
    AgentSessionManager sessions,
    DestructiveGuard destructiveGuard,
    RenderJobManager renderJobs,
    IInstalledExtensionPackages? extensionPackages = null,
    DecoderRegistry? decoders = null,
    ProjectTemplateLocation? templates = null) : ToolBase
{
    internal const string OpenProjectToolName = "open_project";

    [McpServerTool(Name = OpenProjectToolName)]
    [Description("Opens a Beutl .bep project from an absolute local path and returns its scene IDs. Live MCP calls must still pass sceneId on each subsequent scene operation; stdio selects a file-backed session. In the in-app host this loads the project into the instance's Beutl window, which shows it only while it shows no project (a project it has loaded already, shown or kept in the background, is used as it is; live tools reach the scenes of every loaded project, and the session is LiveEditor), and a project that another window has is refused with the instanceId of that window; in the stdio host it opens a file-backed session, and warns, naming the instance, when a running Beutl has the project loaded too: that editor reads what the session saves once reload_from_disk is called there.")]
    public ValueTask<ToolResult<OpenProjectResponse>> OpenProject(
        [Description("Absolute path of the .bep project file.")]
        string path,
        [Description("File-backed sessions only: ID of the scene that later calls edit, by default the project's first. To go to another scene of the open project, call save_project, then open_project with its sceneId. A running editor takes sceneId on each call instead.")]
        string? sceneId = null,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(async () =>
        {
            string fullPath = ToolPaths.RequireAbsolute(path, nameof(path));
            ValidateProjectFileExtension(fullPath, nameof(path));
            if (!File.Exists(fullPath))
            {
                throw new ReconcileException(new ToolError(ErrorCode.MediaNotFound, $"Project file not found: {fullPath}", fullPath));
            }

            Guid? scene = null;
            if (sceneId is not null)
            {
                if (!Guid.TryParse(sceneId, out Guid id) || id == Guid.Empty)
                    throw new ReconcileException(new ToolError(ErrorCode.ValidationRejected, "Supply a valid scene ID.", nameof(sceneId)));
                scene = id;
            }

            ProjectSessionResult result = await (projects is FileProjectSessionGateway files
                ? files.OpenProjectAsync(fullPath, scene, cancellationToken)
                : projects.OpenProjectAsync(fullPath, cancellationToken)).ConfigureAwait(false);
            return DescribeOpened(result);
        });
    }

    private OpenProjectResponse DescribeOpened(ProjectSessionResult result)
    {
        DeserializationWarningCollection recovery = result.Session.ReadOnSession(
            () => CollectDeserializationWarnings(result.Project, extensionPackages?.Packages ?? []));
        return new OpenProjectResponse(
            result.Session.SessionId,
            result.Session.Source.ToString(),
            CreateSummary(result.Session, result.Project))
        {
            Warnings = [.. recovery.Warnings, .. result.Warnings],
            RecoveryIncidents = recovery.RecoveryIncidents,
            LastSavedWith = result.Session.ReadOnSession(() => RootFileVersions.GetLastSavedVersion(result.Project)),
        };
    }

    private const string KeptUnknownDataConsequence =
        "Beutl keeps that data when it saves the project, but does not show or use it, and documents leave out "
        + "the members it does not know. The lastSavedWith field names the version that last saved the "
        + "project, when the project file records one.";

    private static DeserializationWarningCollection CollectDeserializationWarnings(
        Project project, IReadOnlyList<InstalledExtensionPackage> installedPackages)
    {
        var warnings = new List<string>();
        var incidents = new List<RecoveryIncident>();
        foreach (Scene scene in project.Items.OfType<Scene>())
        {
            foreach (Element element in scene.Children)
            {
                IFallback[] fallbacks = SerializedGraphTraversal.Enumerate(element)
                    .OfType<IFallback>()
                    .ToArray();

                string elementFile = DescribeElementFile(scene, element);
                AddFallbackIncidents(scene, elementFile, fallbacks, incidents);
                AddSuppressedRecoveryIncidents(scene, elementFile, element, incidents);
            }
        }

        // The objects whose types belong to an installed package that this host could not use: the package did not load, or
        // one of its types did not. The warning names that package and why; the extension is installed, so it is not said
        // to be missing.
        IReadOnlyList<(InstalledExtensionPackage Package, int Objects)> held =
            InstalledExtensionPackageNotes.FindUnresolved(installedPackages, incidents);
        // A project that a newer Beutl saved can also hold members this build does not know, which make no recovery
        // incident, so its incidents alone do not show that all of its unknown data is of those packages.
        bool onlyHeld = held.Count > 0
                        && held.Sum(entry => entry.Objects) == incidents.Count
                        && !WasSavedByNewerBeutl(project);
        string heldNotes = InstalledExtensionPackageNotes.Describe(held);
        if (onlyHeld)
        {
            warnings.Add(
                $"This project contains data of installed extension packages whose types this host could not load: {heldNotes}. "
                + "render_still, render_storyboard and export_video draw the project without those objects. "
                + KeptUnknownDataConsequence);
        }
        else
        {
            // The notice the editor shows when it opens the project. The version it names comes from the file, so it
            // is returned in LastSavedWith rather than in this text.
            if (RootFileVersions.HasKeptUnknownData(project))
            {
                warnings.Add(
                    "This project contains data from a newer version of Beutl or from an extension that is not installed. "
                    + KeptUnknownDataConsequence);
            }

            if (held.Count > 0)
            {
                warnings.Add(
                    $"Some of that data is of installed extension packages whose types this host could not load: {heldNotes}. "
                    + "render_still, render_storyboard and export_video draw the project without those objects.");
            }
        }

        return new DeserializationWarningCollection(warnings, incidents);
    }

    private static bool WasSavedByNewerBeutl(Project project)
    {
        return RootFileVersions.GetLastSavedVersion(project) is { } saved
               && NuGetVersion.TryParse(saved, out NuGetVersion? savedVersion)
               && NuGetVersion.TryParse(BeutlApplication.Version, out NuGetVersion? running)
               && savedVersion > running;
    }

    private static string DescribeElementFile(Scene scene, Element element)
    {
        return element.Uri is { IsFile: true } uri
            && scene.Uri is { IsFile: true } sceneUri
            ? Path.GetRelativePath(
                Path.GetDirectoryName(sceneUri.LocalPath)!,
                uri.LocalPath).Replace('\\', '/')
            : element.Name.Value;
    }

    private static void AddFallbackIncidents(
        Scene scene,
        string elementFile,
        IFallback[] fallbacks,
        List<RecoveryIncident> incidents)
    {
        foreach (IFallback fallback in fallbacks)
        {
            fallback.TryGetTypeName(out string? typeName);
            if (string.Equals(
                    typeName,
                    IdentityHelper.WriteDiscriminator(fallback.GetType()),
                    StringComparison.Ordinal))
            {
                typeName = null;
            }

            incidents.Add(new RecoveryIncident(
                scene.Id.Value.ToString(),
                scene.Name.Value,
                elementFile,
                fallback.Reason.ToString(),
                typeName,
                fallback.ErrorMessage));
        }
    }

    private static void AddSuppressedRecoveryIncidents(
        Scene scene,
        string elementFile,
        Element element,
        List<RecoveryIncident> incidents)
    {
        if (element.SuppressedStorageSource is { HasNonFallbackIncidents: true } source)
        {
            foreach (SuppressedRecoveryIncident recoveryIncident in source.RecoveryIncidents!)
            {
                incidents.Add(new RecoveryIncident(
                    scene.Id.Value.ToString(),
                    scene.Name.Value,
                    elementFile,
                    recoveryIncident.Reason,
                    recoveryIncident.TypeName,
                    recoveryIncident.Message));
            }
        }
    }

    private sealed record DeserializationWarningCollection(
        IReadOnlyList<string> Warnings,
        IReadOnlyList<RecoveryIncident> RecoveryIncidents);

    [McpServerTool(Name = "create_project")]
    [Description("Creates and saves a new Beutl .bep project with one scene and returns its scene ID. Live MCP calls must still pass sceneId on each subsequent scene operation; stdio selects a file-backed session. In the in-app host the project is loaded into the instance's Beutl window, which shows it only while it shows no project (LiveEditor session); in the stdio host it becomes a file-backed session. Paths without an extension are saved as .bep; .beutl is reserved for project packages.")]
    public ValueTask<ToolResult<CreateProjectResponse>> CreateProject(
        [Description("Absolute project file path; project files use path, while render/export outputs use outputPath/outputDirectory.")]
        string path,
        int width,
        int height,
        int frameRate,
        [Description("The scene's length, which must be positive: " + AgentTime.Forms + ".")]
        string duration,
        [Description("Frame-rate denominator: frameRate 30000 with 1001 makes 29.97 fps.")]
        int frameRateDenominator = 1,
        bool confirmOverwrite = false,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(async () =>
        {
            ValidateProjectSettings(width, height, frameRate, frameRateDenominator);
            string writePath = NormalizeProjectPath(path, nameof(path));
            destructiveGuard.EnsureOverwriteAllowed(writePath, confirmOverwrite);

            ProjectSessionResult result = await projects.CreateProjectAsync(
                new ProjectCreateOptions(
                    writePath,
                    width,
                    height,
                    ReduceFrameRate(frameRate, frameRateDenominator),
                    ParsePositiveTimeSpan(duration, nameof(duration))),
                cancellationToken).ConfigureAwait(false);
            return new CreateProjectResponse(
                result.Session.SessionId,
                result.Project.Uri!.LocalPath,
                CreateSummary(result.Session, result.Project))
            {
                Warnings = result.Warnings.Count == 0 ? null : result.Warnings
            };
        });
    }

    [McpServerTool(Name = "add_scene")]
    [Description("Adds a scene to the targeted project. Live MCP targets an existing scene with sceneId and returns the new sceneId; later calls must still specify their target. File-backed sessions persist it with save_project; in the in-app host the scene is saved immediately without selecting its editor tab.")]
    public ValueTask<ToolResult<AddSceneResponse>> AddScene(
        string session,
        int width,
        int height,
        [Description("Where the scene starts on the timeline, which cannot be negative: " + AgentTime.Forms + ".")]
        string start,
        [Description("The scene's length, which must be positive: " + AgentTime.Forms + ".")]
        string duration,
        string? name = null,
        [Description("Optional frame-rate numerator for the new scene (defaults to 30).")]
        int? frameRate = null,
        [Description("Frame-rate denominator: frameRate 30000 with 1001 makes 29.97 fps.")]
        int frameRateDenominator = 1,
        [Description("Optional audio sample rate in Hz for the new scene (defaults to 44100).")]
        int? sampleRate = null,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(async () =>
        {
            IEditingSession activeSession = RequireActiveSession(session);
            ValidateProjectSettings(width, height, frameRate ?? 1, frameRate.HasValue ? frameRateDenominator : 1);
            if (sampleRate is <= 0)
            {
                throw new ReconcileException(new ToolError(
                    ErrorCode.ValidationRejected,
                    "Sample rate must be positive.",
                    nameof(sampleRate)));
            }

            ProjectSceneResult result = await projects.AddSceneAsync(
                activeSession,
                new SceneCreateOptions(
                    width,
                    height,
                    ParseNonNegativeTimeSpan(start, nameof(start)),
                    ParsePositiveTimeSpan(duration, nameof(duration)),
                    name,
                    frameRate is { } num ? ReduceFrameRate(num, frameRateDenominator) : null,
                    sampleRate),
                cancellationToken).ConfigureAwait(false);
            return new AddSceneResponse(
                result.Scene.Id.Value.ToString(),
                result.Session.SessionId,
                CreateSummary(result.Session, result.Project));
        });
    }

    [McpServerTool(Name = "save_project")]
    [Description("Saves the current file-backed .bep project. Call after each major successful apply_edit in file-backed sessions so partial progress is durable, and again after final revisions. Optional paths without an extension are saved as .bep; .beutl is reserved for project packages.")]
    public ToolResult<SaveProjectResponse> SaveProject(
        string? session = null,
        [Description("Optional absolute path to save the project to instead of its current file.")]
        string? path = null,
        bool confirmOverwrite = false)
    {
        return Execute(() =>
        {
            IEditingSession activeSession = sessions.RequireSession();
            string sessionId = string.IsNullOrWhiteSpace(session)
                ? activeSession.SessionId
                : session;

            if (activeSession is { Source: EditingSessionSource.LiveEditor } liveSession)
            {
                if (!string.Equals(liveSession.SessionId, sessionId, StringComparison.Ordinal))
                {
                    throw new ReconcileException(new ToolError(
                        ErrorCode.StaleHandle,
                        $"Session '{sessionId}' is not active.",
                        sessionId));
                }

                return new SaveProjectResponse(string.Empty)
                {
                    Saved = false,
                    Session = liveSession.SessionId,
                    Source = liveSession.Source.ToString(),
                    Message = "Live editor sessions apply edits directly to the open editor; save_project is not required or supported by the Agent Editing Toolkit for LiveEditor. Save from the Beutl UI if you need to persist the open project."
                };
            }

            FileEditingSession fileSession = RequireFileSession(sessionId);
            bool savedAs = false;
            if (!string.IsNullOrWhiteSpace(path))
            {
                string writePath = NormalizeProjectPath(path, nameof(path));
                string currentPath = fileSession.Project.Uri?.LocalPath ?? string.Empty;
                if (!FilePathComparison.AreSameCanonicalPath(currentPath, writePath))
                {
                    destructiveGuard.EnsureOverwriteAllowed(writePath, confirmOverwrite);
                    fileSession.SaveAs(writePath, skipConflictCheck: confirmOverwrite);
                    savedAs = true;
                }
            }

            if (!savedAs)
            {
                fileSession.Save(skipConflictCheck: false);
            }

            return new SaveProjectResponse(fileSession.Project.Uri!.LocalPath)
            {
                Saved = true,
                Session = fileSession.SessionId,
                Source = fileSession.Source.ToString(),
                Message = "File-backed project saved."
            };
        });
    }

    [McpServerTool(Name = "read_operation_status")]
    [Description("Reports the targeted scene context and whether save_project is supported. Live MCP accepts optional sceneId; omitting it reports no scene context and never inherits an earlier call. Stdio reports its current file session. Use this when a workflow needs a quick status response before continuing or stopping.")]
    public ToolResult<OperationStatusResponse> ReadOperationStatus()
    {
        return Execute(() =>
        {
            IEditingSession? session = sessions.CurrentSession;
            if (session is null)
            {
                return new OperationStatusResponse(
                    HasActiveSession: false,
                    Session: null,
                    Source: null,
                    IsDirty: null,
                    SaveProjectSupported: false,
                    HasLongRunningOperation: renderJobs.HasRunningJobs,
                    Message: "No scene was targeted for this call. In live MCP, pass sceneId from list_scenes; in stdio MCP, call create_project/open_project for a file-backed session.");
            }

            bool fileBacked = session.Source == EditingSessionSource.File;
            return new OperationStatusResponse(
                HasActiveSession: true,
                Session: session.SessionId,
                Source: session.Source.ToString(),
                IsDirty: session.IsDirty,
                SaveProjectSupported: fileBacked,
                HasLongRunningOperation: renderJobs.HasRunningJobs,
                Message: fileBacked
                    ? "Active file-backed session. Call save_project after major successful apply_edit stages."
                    : "Active LiveEditor session. Edits are already applied to the open editor and save_project is not required or supported.");
        });
    }

    private FileEditingSession RequireFileSession(string sessionId)
    {
        if (RequireActiveSession(sessionId) is not FileEditingSession session)
        {
            throw new SessionUnavailableException();
        }

        return session;
    }

    private IEditingSession RequireActiveSession(string sessionId)
    {
        IEditingSession session = sessions.RequireSession();
        if (!string.Equals(session.SessionId, sessionId, StringComparison.Ordinal))
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.StaleHandle,
                $"Session '{sessionId}' is not active.",
                sessionId));
        }

        return session;
    }

    private static SessionSummary CreateSummary(IEditingSession session, Project project)
    {
        return session.ReadOnSession(() => CreateSummary(project));
    }

    private static SessionSummary CreateSummary(Project project)
    {
        return new SessionSummary(project.Items
            .OfType<Scene>()
            .Select(scene => new SceneSummary(
                scene.Id.Value.ToString(),
                scene.Name.Value,
                scene.FrameSize.Value.Width,
                scene.FrameSize.Value.Height,
                scene.Start.Value.ToTimeSpan().ToString("c", CultureInfo.InvariantCulture),
                scene.Duration.Value.ToTimeSpan().ToString("c", CultureInfo.InvariantCulture),
                scene.Children.Count)
            {
                SceneFile = scene.Uri is { IsFile: true } uri ? uri.LocalPath : null
            })
            .ToArray());
    }

    // A bare number is seconds, as in a document; TimeSpan alone would read it as days.
    private static TimeSpan ParseTimeSpan(string value, string field)
    {
        if (AgentTime.TryParse(value, out TimeSpan result))
        {
            return result;
        }

        throw new ReconcileException(new ToolError(
            ErrorCode.ValidationRejected,
            $"'{field}' is not a time: write {AgentTime.Forms}.",
            field));
    }

    // Scene.Start/Duration do not clamp, so a negative or zero value would persist a scene whose
    // range sampling and export read before the timeline instead of rejecting the request.
    private static TimeSpan ParseNonNegativeTimeSpan(string value, string field)
    {
        TimeSpan result = ParseTimeSpan(value, field);
        if (result < TimeSpan.Zero)
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.ValidationRejected,
                $"'{field}' must be a non-negative time span.",
                field));
        }

        return result;
    }

    private static TimeSpan ParsePositiveTimeSpan(string value, string field)
    {
        TimeSpan result = ParseTimeSpan(value, field);
        if (result <= TimeSpan.Zero)
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.ValidationRejected,
                $"'{field}' must be a positive time span.",
                field));
        }

        return result;
    }

    private static void ValidateProjectSettings(int width, int height, int frameRate, int frameRateDenominator = 1)
    {
        if (width <= 0 || height <= 0 || frameRate <= 0 || frameRateDenominator <= 0)
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.ValidationRejected,
                "Width, height, and frame rate must be positive."));
        }
    }

    // Reduced, since a whole rate such as 60/2 is written as its numerator.
    private static Rational ReduceFrameRate(long numerator, long denominator)
    {
        long divisor = MathUtilities.GreatestCommonDivisor(numerator, denominator);
        return new Rational(numerator / divisor, denominator / divisor);
    }

    internal static string NormalizeProjectPath(string requestedPath, string target)
    {
        string candidate = ToolPaths.RequireAbsolute(requestedPath, target);
        string extension = Path.GetExtension(candidate);
        if (string.IsNullOrEmpty(extension))
        {
            candidate = $"{candidate}.{EditorConstants.ProjectFileExtension}";
        }
        else
        {
            ValidateProjectFileExtension(candidate, target);
        }

        // Resolve the final file (extension already appended) so the extension is checked on the
        // path actually written, after following any symlink.
        string resolved = ToolPaths.ResolveForWrite(candidate, target);
        ValidateProjectFileExtension(resolved, target);
        return resolved;
    }

    private static void ValidateProjectFileExtension(string path, string target)
    {
        string expected = $".{EditorConstants.ProjectFileExtension}";
        string actual = Path.GetExtension(path);
        if (string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        throw new ReconcileException(new ToolError(
            ErrorCode.ValidationRejected,
            $"File-backed Beutl projects must use the '{expected}' extension. The '.{EditorConstants.ProjectPackageExtension}' extension is reserved for exported project packages.",
            target,
            $"Use a path ending in '{expected}', for example 'example{expected}'."));
    }
}
