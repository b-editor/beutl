using Avalonia.Media;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.OutputTab.ViewModels;

// A running export as the title bar's status and the Agent tab show it. Made and used on the UI thread, which alone has
// the language of the app.
internal sealed class RunningOutputViewModel : IDisposable
{
    private readonly CompositeDisposable _disposables = [];
    private readonly ReactivePropertySlim<bool> _isStopping = new();

    internal RunningOutputViewModel(IRunningOutput output)
    {
        Output = output;
        Picture = (output.Picture ?? Observable.Return<IImage?>(null)).ToReadOnlyReactivePropertySlim().DisposeWith(_disposables);
        ReadOnlyReactivePropertySlim<OutputProgress> progress = output.Progress
            .ObserveOnUIDispatcher()
            .ToReadOnlyReactivePropertySlim(output.Progress.Value)
            .DisposeWith(_disposables);

        Ratio = progress
            .Select(current => current.Ratio ?? 0)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        IsIndeterminate = progress
            .Select(current => current is { Stage: OutputStage.Running, Ratio: null })
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        IsCutOff = progress
            .Select(current => current.Elsewhere is { IsCutOff: true })
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        CanStop = progress
            .CombineLatest(_isStopping, (current, stopping) => !stopping && current.Stage != OutputStage.Published)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        FileStatus = progress
            .CombineLatest(_isStopping, (current, stopping) => DescribeFile(current, stopping, output.Computer))
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        Status = FileStatus
            .Select(status => status ?? Strings.Encoding)
            .Select(status => output.IsByAgent ? $"{AgentStrings.Title} · {status}" : status)
            .ToReadOnlyReactivePropertySlim("")
            .DisposeWith(_disposables);

        FileTitle = progress
            .Select(current => current.Stage == OutputStage.Waiting
                ? output.Name
                : string.Format(CultureInfo.CurrentCulture, AgentStrings.ExportingFile, output.Name))
            .ToReadOnlyReactivePropertySlim("")
            .DisposeWith(_disposables);
    }

    internal IRunningOutput Output { get; }

    public string Title => Output.Title;

    public ReadOnlyReactivePropertySlim<IImage?> Picture { get; }

    // "Exporting <file>" once it runs.
    public ReadOnlyReactivePropertySlim<string> FileTitle { get; }

    // What goes beside the file title, and so null while that says all there is.
    public ReadOnlyReactivePropertySlim<string?> FileStatus { get; }

    // What goes under the title, with who runs the export.
    public ReadOnlyReactivePropertySlim<string> Status { get; }

    public ReadOnlyReactivePropertySlim<double> Ratio { get; }

    public ReadOnlyReactivePropertySlim<bool> IsIndeterminate { get; }

    // Nothing is heard of the other computer that makes it.
    public ReadOnlyReactivePropertySlim<bool> IsCutOff { get; }

    public ReadOnlyReactivePropertySlim<bool> CanStop { get; }

    public void Stop()
    {
        if (!CanStop.Value)
            return;

        // The encoder may still be busy with a frame, so the click shows at once.
        _isStopping.Value = true;
        Output.Stop();
    }

    public void Dispose() => _disposables.Dispose();

    // With the other computer, which matters more than the figures.
    private static string? DescribeFile(OutputProgress progress, bool stopping, string? computer)
    {
        if (computer is not null)
            return computer + ExportFormat.Separator + (stopping ? Strings.Output_Stopping : ExportFormat.Progress(progress));
        if (stopping)
            return Strings.Output_Stopping;

        return progress switch
        {
            { Stage: OutputStage.Waiting } => Strings.Output_Waiting,
            { Stage: OutputStage.Publishing or OutputStage.Published } => Strings.Output_Finishing,
            { Stage: OutputStage.Downloading or OutputStage.Analyzing or OutputStage.AnalyzingMotion or OutputStage.Measuring } => ExportFormat.Progress(progress),
            { Ratio: null } => null,
            { Ratio: { } ratio, Remaining: null } => FormatRatio(ratio),
            { Ratio: { } ratio, Remaining: { } remaining } =>
                $"{FormatRatio(ratio)} · {string.Format(CultureInfo.CurrentCulture, Strings.Output_TimeLeft, FormatTime(remaining))}",
        };
    }

    // Rounded down, so that 100% is left to an export that is done.
    private static string FormatRatio(double ratio)
        => (Math.Floor(Math.Clamp(ratio, 0, 1) * 100) / 100).ToString("P0", CultureInfo.CurrentCulture);

    // Rounded up, as an export that runs still takes a moment.
    private static string FormatTime(TimeSpan time)
    {
        time = TimeSpan.FromSeconds(Math.Max(1, Math.Ceiling(time.TotalSeconds)));
        return time.TotalHours >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{(long)time.TotalHours}:{time:mm\\:ss}")
            : time.ToString(@"m\:ss", CultureInfo.InvariantCulture);
    }
}
