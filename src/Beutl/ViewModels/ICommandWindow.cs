namespace Beutl.ViewModels;

// The view model of a window that has commands of its own, such as the main window. MainViewExtension's commands run on it:
// a key finds it as the DataContext of the view that the key reaches, and the command palette is given it.
internal interface ICommandWindow : IContextCommandStateNotifier
{
    WindowCommands Commands { get; }

    IObservable<Unit> IContextCommandStateNotifier.CanExecuteChanged => Commands.EditorAvailabilityChanges;
}
