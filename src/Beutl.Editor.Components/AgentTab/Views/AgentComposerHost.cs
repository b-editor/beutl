using Avalonia.Controls;
using Beutl.Editor.Components.AgentTab.ViewModels;

namespace Beutl.Editor.Components.AgentTab.Views;

// A view around a composer: the Agent tab, or the start screen's. The cards beside the composer find it here, and its view
// model.
internal abstract class AgentComposerHost : UserControl
{
    internal AgentTabViewModel? ViewModel => DataContext as AgentTabViewModel;

    private protected abstract AgentComposerView ComposerView { get; }

    internal void FocusComposer() => ComposerView.FocusPrompt();

    internal void OpenModelPicker() => ComposerView.OpenModelPicker();
}
