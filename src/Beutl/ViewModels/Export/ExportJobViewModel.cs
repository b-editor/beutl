using Beutl.Api.Services;
using Beutl.Editor.Components.OutputTab;
using Beutl.ViewModels.Tools;
using Reactive.Bindings;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.ViewModels.Export;

internal enum ExportJobState
{
    // It has been exported, or that failed or was stopped.
    Past,

    // It was added and has never been exported.
    Added,
    Waiting,
    Running,
}

// An entry of the queue.
internal sealed class ExportJobViewModel(OutputProfileItem item, ExportPanelViewModel panel)
{
    public OutputProfileItem Item => item;

    public ExportPanelViewModel Panel => panel;

    public ExportJobState State { get; private set; }

    public ReactivePropertySlim<string> Title { get; } = new("");

    public ReactivePropertySlim<string> Status { get; } = new("");

    // The size, the time it took and the folder of an export that is done.
    public ReactivePropertySlim<string> Facts { get; } = new("");

    public ReactivePropertySlim<double> Ratio { get; } = new();

    // Nothing is heard of the other computer that makes it.
    public ReactivePropertySlim<bool> IsCutOff { get; } = new();

    // A frame of what it exports, or an icon where there is none.
    public ReactivePropertySlim<Avalonia.Media.IImage?> Image { get; } = new();

    public ReactivePropertySlim<bool> HasPicture { get; } = new(true);

    public Icon Icon => item.Context is OutputViewModel ? Icon.MusicNote2 : Icon.PuzzlePiece;

    // Its picture is being drawn or has been. False again where it could not be drawn.
    internal bool IsDrawn { get; set; }

    public ReactivePropertySlim<bool> IsRunning { get; } = new();

    public ReactivePropertySlim<bool> IsAdded { get; } = new();

    public ReactivePropertySlim<bool> IsPast { get; } = new();

    public ReactivePropertySlim<bool> IsCompleted { get; } = new();

    // Its chapters can be copied for a description.
    public ReactivePropertySlim<bool> HasChapters { get; } = new();

    // It is done and there is a file to show.
    public ReactivePropertySlim<bool> HasFile { get; } = new();

    public ReactivePropertySlim<bool> IsFailed { get; } = new();

    // It can be tried again: it failed, or was stopped.
    public ReactivePropertySlim<bool> CanRetry { get; } = new();

    public ReactivePropertySlim<bool> IsFolderAtFault { get; } = new();

    public ReactivePropertySlim<string?> Detail { get; } = new();

    public void Show(OutputProgress progress)
    {
        if (State != ExportJobState.Running) return;

        Ratio.Value = progress.Ratio ?? 0;
        Status.Value = Join(ComputerName, ExportFormat.Progress(progress));
        IsCutOff.Value = progress.Elsewhere is { IsCutOff: true };
    }

    // Of another computer that makes it.
    private string? ComputerName => item.Elsewhere?.ComputerName;

    public void Update(ExportJobState state)
    {
        bool goesOn = State == ExportJobState.Running && state == ExportJobState.Running;
        State = state;
        OutputResult? result = item.Result;
        var output = item.Context as OutputViewModel;
        string? file = (item.Context as IOutputDestination)?.DestinationFile;
        Title.Value = file is not null ? Path.GetFileName(file)
            : item.Context.Name.Value is { Length: > 0 } name ? name
            : ExtensionGuard.DisplayName(item.Context.Extension);
        HasPicture.Value = output is not null && output.Controller.Value?.IsVideoEnabled != false;
        IsRunning.Value = state == ExportJobState.Running;
        IsAdded.Value = state == ExportJobState.Added;
        IsPast.Value = state == ExportJobState.Past;
        OutputEnd? end = IsPast.Value ? result?.End : null;
        IsCompleted.Value = end == OutputEnd.Finished;
        HasChapters.Value = IsCompleted.Value && result!.Chapters is not null;
        HasFile.Value = IsCompleted.Value && result!.File is not null;
        IsFailed.Value = end == OutputEnd.Failed;
        CanRetry.Value = end is OutputEnd.Failed or OutputEnd.Stopped;
        IsFolderAtFault.Value = IsFailed.Value && result!.IsFolderAtFault && output is not null;
        Detail.Value = IsFailed.Value ? result!.Detail : null;
        Facts.Value = IsCompleted.Value ? DescribeFacts(result!) : "";
        // The figures of a run come with its progress.
        if (goesOn) return;

        Ratio.Value = 0;
        IsCutOff.Value = false;
        Status.Value = state switch
        {
            ExportJobState.Running => Join(ComputerName, ComputerName is null ? ExportFormat.Percent(0) : ExportStrings.Preparing),
            ExportJobState.Waiting or ExportJobState.Added when ComputerName is { } computer => Join(computer, ExportStrings.Waiting),
            ExportJobState.Waiting or ExportJobState.Added => output is not null && panel.Estimate(output) is { } time
                ? string.Format(ExportStrings.WaitingAbout, ExportFormat.About(ExportFormat.Time(time)))
                : ExportStrings.Waiting,
            _ when end == OutputEnd.Failed => result!.Error ?? ExportStrings.Failed,
            _ when end == OutputEnd.Finished => Join(
                ExportFormat.Moment(result!.At), result.Bytes > 0 ? ExportFormat.Size(result.Bytes) : null,
                result.Loudness is { } loudness ? ExportFormat.Loudness(loudness) : null, result.Computer),
            _ => ExportStrings.Stopped,
        };
    }

    private static string DescribeFacts(OutputResult result) => Join(
        result.Bytes > 0 ? ExportFormat.Size(result.Bytes) : null,
        // Not known of one that was made while Beutl was closed.
        result.Took > TimeSpan.Zero ? ExportFormat.Time(result.Took) : null,
        result.File is { } path ? Path.GetFileName(Path.GetDirectoryName(path)) : null);

    private static string Join(params string?[] parts) => string.Join(ExportFormat.Separator, parts.Where(part => !string.IsNullOrEmpty(part)));

    public void Stop() => panel.Stop(item);

    public void Remove() => panel.Remove(item);

    public void Edit() => panel.Edit(item);

    public void Export() => panel.ExportEntry(item);
}
