using Reactive.Bindings;

namespace Beutl.ViewModels;

public partial class MenuBarViewModel
{
    // WindowCommandHandlers runs these, as they take the window for what they open or change. The ones for debugging are run
    // by MainView.
    public ReactiveCommandSlim ShowSettings { get; } = new();

    public ReactiveCommandSlim<ToolWindowExtension> OpenToolWindow { get; } = new();

    public ReactiveCommandSlim ShowTutorials { get; } = new();

    public ReactiveCommandSlim ShowInformation { get; } = new();

    public ReactiveCommandSlim CollectGarbage { get; } = new();

    public ReactiveCommandSlim MonitorKeyModifiers { get; } = new();

    public ReactiveCommandSlim ThrowUnhandledException { get; } = new();

    public ReactiveCommandSlim StartWindowCapture { get; } = new();

    public ReactiveCommandSlim StopWindowCapture { get; } = new();

    public ReactiveCommandSlim CloseTab { get; } = new();

    public ReactiveCommandSlim MinimizeWindow { get; } = new();

    public ReactiveCommandSlim ZoomWindow { get; } = new();

    public ReactiveCommandSlim ToggleFullScreen { get; } = new();

    // WindowCommands runs these.
    public ReactiveCommandSlim<ToolTabExtension> OpenToolTab { get; } = new();

    public ReactiveCommandSlim<EditorExtension> SwitchEditor { get; } = new();
}
