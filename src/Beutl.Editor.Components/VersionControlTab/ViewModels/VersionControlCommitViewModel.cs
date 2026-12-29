using Beutl.Editor.VersionControl;
using Reactive.Bindings;

namespace Beutl.Editor.Components.VersionControlTab.ViewModels;

internal sealed class VersionControlCommitViewModel : IDisposable
{
    private readonly VersionControlTabViewModel _owner;

    internal VersionControlCommitViewModel(
        VersionControlTabViewModel owner,
        CommitInfo commit,
        VersionControlRelativeTimeFormatter relativeTimeFormatter)
    {
        _owner = owner;
        Commit = commit;
        KindText = GetKindText(commit.Kind);
        DisplayMessage = commit.Kind != SnapshotKind.Sync ? commit.Subject
            : commit.UsedComputer is { } computer ? string.Format(CultureInfo.CurrentCulture, Strings.VersionControl_UsedVersion, computer) : Strings.VersionControl_UsedVersionHere;
        AuthorAndRelativeDate = string.Format(
            CultureInfo.CurrentCulture,
            "{0} · {1}",
            commit.AuthorName,
            relativeTimeFormatter.Format(commit.AuthorDate));
        AbsoluteLocalDate = relativeTimeFormatter.FormatAbsoluteLocal(commit.AuthorDate);
        OpenOnWebCommand = new AsyncReactiveCommand(IsHostedGitRemote.AsObservable())
            .WithSubscribe(() => _owner.RunCommandAsync(() => _owner.OpenOnWebAsync(Commit.Sha), nameof(OpenOnWebCommand)));
        RestoreCommand = new AsyncReactiveCommand()
            .WithSubscribe(() => _owner.RunCommandAsync(
                () => _owner.RestoreAsync(Commit),
                nameof(RestoreCommand)));
        RestoreToNewBranchCommand = new AsyncReactiveCommand()
            .WithSubscribe(() => _owner.RunCommandAsync(
                () => _owner.RestoreToNewBranchAsync(Commit),
                nameof(RestoreToNewBranchCommand)));
        // The history list's combine mode starts here; its bar holds the confirmation.
        CombineHistoryCommand = new ReactiveCommandSlim(owner.CanCombineHistory.AsObservable())
            .WithSubscribe(() => _owner.EnterCombineMode(this));
        ShowsCombineHeader = IsCombineBoundary
            .CombineLatest(owner.CombineHeaderText, static (isBoundary, text) => isBoundary && text.Length > 0)
            .ToReadOnlyReactivePropertySlim();
    }

    public CommitInfo Commit { get; }

    public string KindText { get; }

    public bool IsSafety => Commit.Kind == SnapshotKind.Safety;

    public bool IsRestore => Commit.Kind is SnapshotKind.Restore or SnapshotKind.Recovery;

    public string DisplayMessage { get; }

    public string AuthorAndRelativeDate { get; }

    // Goes on with the computer that made the version, unless it is this one.
    public string ComputerSeparator => Commit.Computer is null ? "" : " · ";

    public string AbsoluteLocalDate { get; }

    // A narrow panel has no room for all of it.
    public string OriginToolTip => AbsoluteLocalDate + ComputerSeparator + Commit.Computer;

    public ReadOnlyReactivePropertySlim<bool> IsHostedGitRemote => _owner.IsHostedGitRemote;

    public AsyncReactiveCommand OpenOnWebCommand { get; }

    public AsyncReactiveCommand RestoreCommand { get; }

    public AsyncReactiveCommand RestoreToNewBranchCommand { get; }

    public ReactiveCommandSlim CombineHistoryCommand { get; }

    // In the combine mode: inside the frame, its top row, and the row the frame ends on.
    public ReactivePropertySlim<bool> IsInCombineRange { get; } = new();

    public ReactivePropertySlim<bool> IsCombineBoundary { get; } = new();

    public ReactivePropertySlim<bool> IsCombineRangeEnd { get; } = new();

    // The older rows the picked one absorbs are dimmed.
    public ReactivePropertySlim<double> CombineContentOpacity { get; } = new(1);

    public ReactivePropertySlim<string> CombineHeaderText => _owner.CombineHeaderText;

    public ReadOnlyReactivePropertySlim<bool> ShowsCombineHeader { get; }

    internal void SetCombineState(bool inRange, bool isBoundary, bool isLast)
    {
        IsInCombineRange.Value = inRange;
        IsCombineBoundary.Value = isBoundary;
        IsCombineRangeEnd.Value = inRange && isLast;
        CombineContentOpacity.Value = inRange && !isBoundary ? 0.4 : 1;
    }

    public void Dispose()
    {
        OpenOnWebCommand.Dispose();
        RestoreCommand.Dispose();
        RestoreToNewBranchCommand.Dispose();
        CombineHistoryCommand.Dispose();
        IsInCombineRange.Dispose();
        IsCombineBoundary.Dispose();
        IsCombineRangeEnd.Dispose();
        CombineContentOpacity.Dispose();
        ShowsCombineHeader.Dispose();
    }

    private static string GetKindText(SnapshotKind kind)
    {
        return kind switch
        {
            SnapshotKind.Save => Strings.VersionControl_SnapshotSave,
            SnapshotKind.Close => Strings.VersionControl_SnapshotClose,
            SnapshotKind.Safety => Strings.VersionControl_SnapshotSafety,
            SnapshotKind.Restore => Strings.VersionControl_SnapshotRestore,
            SnapshotKind.Recovery => Strings.VersionControl_SnapshotRecovery,
            SnapshotKind.Init => Strings.VersionControl_SnapshotInit,
            SnapshotKind.Sync => Strings.VersionControl_SnapshotSync,
            _ => Strings.VersionControl_SnapshotManual,
        };
    }
}
