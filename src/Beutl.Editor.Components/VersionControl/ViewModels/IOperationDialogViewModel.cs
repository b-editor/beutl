using Reactive.Bindings;

namespace Beutl.Editor.Components.VersionControl.ViewModels;

internal interface IOperationDialogViewModel
{
    ReactivePropertySlim<bool> IsBusy { get; }

    bool IsCanceled { get; }

    Task<bool> RunAsync();

    void Cancel();
}
