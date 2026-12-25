using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Beutl.Editor.Components.Helpers;

namespace Beutl.Editor.Components.AgentTab.Views;

// The composer in the middle of the start screen, with the notices that the Agent tab shows around its own.
internal sealed partial class AgentStartComposerView : AgentComposerHost
{
    public static readonly StyledProperty<Control?> ProjectFormatProperty =
        AgentComposerView.ProjectFormatProperty.AddOwner<AgentStartComposerView>();

    public AgentStartComposerView()
    {
        InitializeComponent();
        // A first message says more than a later one.
        Composer.PromptBox.MinHeight = 68;
        Composer.PromptBox.MaxHeight = 240;
        AddHandler(KeyDownEvent, OnShortcutKeyDown, RoutingStrategies.Tunnel);
    }

    // A picker for the format of the project that the message makes.
    public Control? ProjectFormat
    {
        get => GetValue(ProjectFormatProperty);
        set => SetValue(ProjectFormatProperty, value);
    }

    private protected override AgentComposerView ComposerView => Composer;

    // Those of the tab's shortcuts that need no thread.
    private async void OnShortcutKeyDown(object? sender, KeyEventArgs e)
    {
        if (ViewModel is not { } viewModel || AgentTabView.IsComposing(e))
            return;

        if (e is { Key: Key.Tab, KeyModifiers: KeyModifiers.Shift } && Composer.IsKeyboardFocusWithin && viewModel.CanConfigure
            && !Composer.HasOpenSuggestions && !Composer.PromptTakesTab)
        {
            e.Handled = true;
            await viewModel.CyclePermissionModeAsync();
        }
        else if (e.Key == Key.M && e.KeyModifiers == KeyGestureHelper.GetCommandModifier() && viewModel.CanChooseModel)
        {
            e.Handled = true;
            Composer.OpenModelPicker();
        }
    }
}
