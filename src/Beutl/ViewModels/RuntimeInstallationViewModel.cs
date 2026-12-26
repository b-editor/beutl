using Beutl.Editor.Components.Helpers;
using Beutl.RuntimeComponents;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.ViewModels;

// What the installer of a component is doing, as the title bar's status and the settings show it. Made and used on the UI thread, which
// alone has the language of the app.
internal sealed class RuntimeInstallationViewModel : IDisposable
{
    private readonly CompositeDisposable _disposables = [];
    private readonly ReactivePropertySlim<bool> _isStopping = new();

    public RuntimeInstallationViewModel(RuntimeComponentInstaller installer)
    {
        Installer = installer;
        Status = Observable
            .FromEvent<RuntimeComponentStatus>(
                handler => installer.StatusChanged += handler,
                handler => installer.StatusChanged -= handler
            )
            .Merge(Observable.Return(installer.Status))
            .ObserveOnUIDispatcher()
            // The latest by now. What was reported while this was subscribed is then not shown over what came after it.
            .Select(_ => installer.Status)
            .ToReadOnlyReactivePropertySlim(installer.Status)
            .DisposeWith(_disposables);

        IsBusy = Status.Select(status => status.IsBusy).ToReadOnlyReactivePropertySlim().DisposeWith(_disposables);
        IsFailed = Status
            .Select(status => status.Failure is not null)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);
        Text = Status.Select(Describe).ToReadOnlyReactivePropertySlim("").DisposeWith(_disposables);
        Ratio = Status
            .Select(status => status.Progress.Fraction ?? 0)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);
        IsIndeterminate = Status
            .Select(status => status.IsBusy && status.Progress.Fraction is null)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);
        CanCancel = Status
            .CombineLatest(_isStopping, (status, stopping) =>
                status.State == RuntimeComponentState.Installing && !stopping
            )
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);
        IsBusy.Where(busy => !busy).Subscribe(_ => _isStopping.Value = false).DisposeWith(_disposables);
    }

    public RuntimeComponentInstaller Installer { get; }

    public string Name => Installer.Component.DisplayName;

    public ReadOnlyReactivePropertySlim<RuntimeComponentStatus> Status { get; }

    public ReadOnlyReactivePropertySlim<bool> IsBusy { get; }

    public ReadOnlyReactivePropertySlim<bool> IsFailed { get; }

    // What is being done, or why it failed.
    public ReadOnlyReactivePropertySlim<string> Text { get; }

    public ReadOnlyReactivePropertySlim<double> Ratio { get; }

    public ReadOnlyReactivePropertySlim<bool> IsIndeterminate { get; }

    public ReadOnlyReactivePropertySlim<bool> CanCancel { get; }

    public void Cancel()
    {
        if (!CanCancel.Value)
            return;

        // A package manager takes a moment to end, so the click shows at once.
        _isStopping.Value = true;
        Installer.Cancel();
    }

    public void Retry() => _ = Installer.RetryAsync();

    public void Dispose() => _disposables.Dispose();

    public static string Describe(RuntimeComponentStatus status) =>
        status switch
        {
            { State: RuntimeComponentState.Installing } => RuntimeComponentText.DescribeProgress(status.Progress),
            { State: RuntimeComponentState.Uninstalling } => ComponentStrings.Uninstalling,
            { Failure: { } failure } => RuntimeComponentText.DescribeFailure(failure),
            _ => "",
        };
}
