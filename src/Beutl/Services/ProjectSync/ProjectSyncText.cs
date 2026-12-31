using Beutl.Editor.Components.OutputTab;
using Beutl.RemoteControl;
using Beutl.ViewModels;
using FluentIcons.Common;

namespace Beutl.Services.ProjectSync;

// What the user reads about projects on other computers.
internal static class ProjectSyncText
{
    public static ProjectSyncLine Preparing { get; } = new(ExportStrings.Preparing);

    // The line below the name of a project on another computer whose agents do something there.
    public static ProjectSyncLine? Describe(RemoteAgentState state) => state switch
    {
        RemoteAgentState.NeedsApproval => new ProjectSyncLine(SyncStrings.Agent_Waiting, Icon.Warning, IsCaution: true),
        RemoteAgentState.Working => new ProjectSyncLine(SyncStrings.Agent_Working, Icon.Bot),
        _ => null,
    };

    // The line below the name of a project, about the computer for which there is most to say. Null for one that nobody shares.
    public static ProjectSyncLine? Describe(IReadOnlyList<SyncedStatus> statuses, Func<RemotePublicKey, string> getName)
    {
        if (statuses.Count == 0) return null;

        SyncedStatus status = statuses.MinBy(GetRank)!;
        string name = getName(status.Computer);
        // What keeps the other computer from getting something, or this one.
        bool isThere = status.State is SyncedState.Unsent or SyncedState.Sending;
        string? problem = (isThere ? status.ProblemThere : status.Problem) is { } known ? Explain(known, name, isThere) : null;
        return status.State switch
        {
            SyncedState.Sending when problem is not null => Tell(SyncStrings.Unsent, name, Icon.Warning, problem) with { IsCaution = true },
            SyncedState.Sending => new ProjectSyncLine(string.Format(ExportStrings.Sending, ExportFormat.Part(status.Done, status.Total)), Progress: GetRatio(status)),
            SyncedState.Receiving => new ProjectSyncLine(string.Format(ExportStrings.Receiving, ExportFormat.Part(status.Done, status.Total)), Progress: GetRatio(status)),
            SyncedState.Both => new ProjectSyncLine(SyncStrings.Both, Icon.Warning, IsCaution: true, Detail: SyncStrings.Both_Tip),
            SyncedState.New when problem is not null => Tell(SyncStrings.New, name, Icon.Warning, problem) with { IsCaution = true },
            SyncedState.New => Tell(SyncStrings.New, name) with { IsNew = true },
            SyncedState.Unsent when problem is not null => Tell(SyncStrings.Unsent, name, Icon.Warning, problem) with { IsCaution = true },
            SyncedState.Unsent => Tell(
                SyncStrings.Unsent, name,
                detail: !status.IsAutomatic ? null : status.IsOnline ? SyncStrings.Unsent_Tip : string.Format(SyncStrings.Unsent_Offline_Tip, name)),
            _ when !status.IsOnline => Tell(SyncStrings.Offline, name, Icon.PlugDisconnected),
            _ when problem is not null => Tell(SyncStrings.CannotSynchronize, name, Icon.Warning, problem) with { IsCaution = true },
            _ => Tell(SyncStrings.Same, string.Join(ExportFormat.Separator, statuses.Where(other => other.IsOnline).Select(other => getName(other.Computer)))),
        };
    }

    private static ProjectSyncLine Tell(string text, string computer, Icon icon = Icon.ArrowSync, string? detail = null)
        => new(string.Format(text, computer), icon, Detail: detail, Computer: computer);

    private static int GetRank(SyncedStatus status) => status.State switch
    {
        SyncedState.Both => 0,
        SyncedState.Receiving => 1,
        SyncedState.Sending => 2,
        SyncedState.New => 3,
        SyncedState.Unsent => status.ProblemThere is null ? 5 : 4,
        _ => status.IsOnline ? status.Problem is null ? 6 : 4 : 7,
    };

    private static double GetRatio(SyncedStatus status) => status.Total > 0 ? Math.Clamp((double)status.Done / status.Total, 0, 1) : 0;

    // Why a project does not get from one computer to the other. isThere is set when the other computer is the one that gets it.
    public static string Explain(ProjectSyncProblem problem, string computer, bool isThere) => problem switch
    {
        ProjectSyncProblem.NoDirectConnection
            => $"{string.Format(ExportStrings.Computer_NotReached, computer)}\n{ExportStrings.Computer_NotReached_Detail}\n{SyncStrings.GoesOn}",
        ProjectSyncProblem.StorageFull => isThere ? string.Format(ExportStrings.Computer_NoSpace, computer) : SyncStrings.Here_NoSpace,
        ProjectSyncProblem.Outdated => isThere ? string.Format(ExportStrings.Computer_CannotOpen, computer) : SyncStrings.Here_TooOld,
        ProjectSyncProblem.Unsupported => string.Format(SyncStrings.There_TooOld, computer),
        ProjectSyncProblem.Unreadable => SyncStrings.Unreadable,
        _ => isThere ? string.Format(SyncStrings.There_Failed, computer) : SyncStrings.Here_Failed,
    };

    // For what the user has asked for.
    public static string Explain(Exception exception, string computer) => exception switch
    {
        RemoteComputerException { Error: RemoteComputerError.NoDirectConnection } => Explain(ProjectSyncProblem.NoDirectConnection, computer, isThere: false),
        RemoteComputerException { Error: RemoteComputerError.StorageFull } => SyncStrings.Here_NoSpace,
        RemoteComputerException { Error: RemoteComputerError.Unsupported } => Explain(ProjectSyncProblem.Unsupported, computer, isThere: true),
        RemoteComputerException { Error: RemoteComputerError.NotLinked } => string.Format(ExportStrings.Computer_Unlinked, computer),
        RemoteComputerException => string.Format(ExportStrings.Computer_Offline, computer),
        ProjectSyncException failed => Explain(failed.Problem, computer, isThere: false),
        ProjectNotSyncableException file => string.Format(file.Reason switch
        {
            ProjectNotSyncableReason.Outside => SyncStrings.File_Outside,
            ProjectNotSyncableReason.Name => SyncStrings.File_Name,
            ProjectNotSyncableReason.Copy => SyncStrings.File_Copy,
            _ => SyncStrings.File_Unreadable,
        }, file.Reason == ProjectNotSyncableReason.Name ? GetPlace(file.File) : Path.GetFileName(file.File)),
        RemoteRpcException { Code: RemoteErrorCodes.ProjectUnreadable } => string.Format(SyncStrings.There_Unreadable, computer),
        _ => MessageStrings.OperationFailed,
    };

    // The name of its folder can be what the matter is.
    private static string GetPlace(string file) => $"{Path.GetFileName(Path.GetDirectoryName(file))}/{Path.GetFileName(file)}";
}
