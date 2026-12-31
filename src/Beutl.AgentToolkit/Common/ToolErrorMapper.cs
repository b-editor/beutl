using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Workspace;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Editor.VersionControl;
using Beutl.Graphics.Rendering;
using Beutl.IO;
using Beutl.Language;
using Beutl.Logging;
using Beutl.Media.Decoding;
using Beutl.Serialization;
using Beutl.Utilities;
using Microsoft.Extensions.Logging;

namespace Beutl.AgentToolkit.Common;

internal static class ToolErrorMapper
{
    private static readonly ILogger s_logger = Log.CreateLogger(typeof(ToolErrorMapper));

    public static ToolError Map(Exception exception)
    {
        // A project, or a file it references, that needs a newer Beutl is refused when it is read,
        // possibly from inside a parallel read that wraps the refusal. The version comes from the file, so
        // only its display form reaches the agent, never the text the file recorded.
        if (ExceptionHelpers.Find<UnsupportedFileVersionException>(exception) is { } unsupported)
        {
            return new ToolError(
                ErrorCode.UnsupportedFileVersion,
                unsupported.Message,
                unsupported.Location,
                unsupported.DisplayVersion is { } version
                    ? $"Open it with Beutl {version} or later."
                    : "The file's minAppVersion is not a version string. Restore the file from a backup.");
        }

        if (ExceptionHelpers.Find<RenderTargetAllocationException>(exception) is { } allocation)
        {
            // This sealed exception builds its message from sizes only. Keep its backend cause and any wrapper text
            // in the server log; those may contain paths or other details unrelated to the allocation size.
            s_logger.LogWarning(exception, "Render-target allocation failed.");
            return new ToolError(
                ErrorCode.RenderTargetAllocationFailed,
                allocation.Message,
                null,
                "Reduce the render scale or the affected content's size, then retry.");
        }

        return exception switch
        {
            // A cancellation the caller asked for is an expected end to the call, not a failure:
            // reporting it as internal_error makes a normal stop look like a server fault. Only the request's own
            // token tells that apart from an unrelated cancellation, such as a timeout during a render job.
            OperationCanceledException when ToolCallCancellationContext.RequestToken.IsCancellationRequested => new ToolError(
                ErrorCode.Cancelled,
                "The call was cancelled.",
                null,
                "Do not retry unless the task still needs the result."),
            ReconcileException ex => ex.Error,
            DestructiveIntentException ex => new ToolError(
                ex.Code,
                ex.Message,
                ex.Target,
                "Pass confirmOverwrite when the overwrite is intentional."),
            SchemaVersionMismatchException ex => new ToolError(ex.Code, ex.Message, ex.Version),
            ProjectConflictException ex => new ToolError(
                ex.Code,
                ex.Message,
                ex.Path,
                "Reload the project or save to a different path."),
            ProjectAssetPlanChangedException => new ToolError(ErrorCode.StaleHandle, ProjectAssetsStrings.PlanChanged),
            ProjectAssetValidationException ex => new ToolError(ErrorCode.ValidationRejected,
                string.Format(ProjectAssetsStrings.ValidationFailed, Path.GetFileName(ex.Path)), ex.Path),
            SessionUnavailableException ex => ex.ToError(),
            UserEditingException ex => ex.ToError(),
            GitIdentityRequiredException ex => new ToolError(ErrorCode.ValidationRejected, ex.Message, "project",
                "Configure the Git identity from the Version Control tab and retry."),
            GitInteractiveSigningException ex => new ToolError(ErrorCode.ValidationRejected, ex.Message, "project"),
            VersionControlConflictedException ex => new ToolError(ErrorCode.ValidationRejected, ex.Message, "project"),
            DetachedHeadNotSupportedException ex => new ToolError(ErrorCode.ValidationRejected, ex.Message, "project"),
            GitOperationException { IsRepositoryLockFailure: true } => new ToolError(
                ErrorCode.WorkspaceBusy, "Git could not acquire a repository lock.", "project",
                "Wait for the active Git operation, or use the Version Control tab for lock recovery."),
            OutputOperationBusyException ex => new ToolError(
                ex.Code,
                ex.Message,
                null,
                "Retry after the conflicting workspace operation completes."),
            RenderingUnavailableException ex => new ToolError(ex.Code, ex.Message),
            StagedOutputFile.UnpublishedOutputException { InnerException: StagedOutputFile.ExistingOutputException existing } ex => new ToolError(
                ErrorCode.OutputNotPublished,
                $"The export finished, but '{existing.ExistingPath}' exists already, so nothing was replaced; the output is kept in '{ex.KeptPath}'.",
                existing.ExistingPath,
                "Move the kept output, or export again to another path or with confirmOverwrite when the overwrite is intentional."),
            StagedOutputFile.UnpublishedOutputException ex => new ToolError(
                ErrorCode.OutputNotPublished,
                $"The export finished, but it could not be written to its destination; the output is kept in '{ex.KeptPath}'.",
                ex.KeptPath,
                "Close any app that has the destination open, then move the kept output there or export again."),
            CodecUnavailableException ex => new ToolError(ex.Code, ex.Message),
            AudioRhythmException { Kind: AudioRhythmError.MediaNotFound } ex => new ToolError(
                ErrorCode.MediaNotFound, ex.Message, ex.Target),
            AudioRhythmException { Kind: AudioRhythmError.ValidationRejected } ex => new ToolError(
                ErrorCode.ValidationRejected, ex.Message, ex.Target, ex.Hint),
            AudioRhythmException ex => new ToolError(ErrorCode.CodecUnavailable, ex.Message),
            UnsupportedMediaException ex => new ToolError(ErrorCode.MediaUnsupported, ex.Message, ex.FileName),
            FileNotFoundException ex => new ToolError(ErrorCode.MediaNotFound, ex.Message, ex.FileName),
            _ => MapUnexpected(exception)
        };
    }

    private static ToolError MapUnexpected(Exception exception)
    {
        // exception.Message can embed absolute filesystem paths; keep it server-side and expose
        // only structured facts: the type, the throw site, and any parameter name.
        s_logger.LogError(exception, "Unmapped tool exception.");
        return new ToolError(
            "internal_error",
            $"An internal error occurred ({DescribeUnexpected(exception)}).",
            null,
            "The full exception was logged to the MCP server log (stderr).");
    }

    private static string DescribeUnexpected(Exception exception)
    {
        string detail = exception.GetType().Name;
        if (exception.TargetSite is { } site && site.DeclaringType is { } declaringType)
        {
            detail += $" in {declaringType.Name}.{site.Name}";
        }

        if (exception is ArgumentException { ParamName: { Length: > 0 } paramName })
        {
            detail += $", parameter '{paramName}'";
        }

        return detail;
    }
}
