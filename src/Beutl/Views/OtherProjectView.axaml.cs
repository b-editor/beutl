using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Beutl.Api.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Extensibility;
using Beutl.Services.PrimitiveImpls;
using Beutl.ViewModels;
using Reactive.Bindings;

namespace Beutl.Views;

// A project on another computer, in place of an editor.
internal sealed partial class OtherProjectView : UserControl
{
    public OtherProjectView()
    {
        InitializeComponent();
        // A click beside its parts lets the keys through.
        Focusable = true;
    }

    // The keys of the editor for a scene of this computer, for what there is of it here.
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || DataContext is not OtherProjectViewModel model || AppHelper.GetContextCommandManager?.Invoke() is not { } commands) return;

        bool isWriting = ContextCommandInput.IsFromTextInput(e);
        foreach (ContextCommandEntry entry in commands.GetDefinitions<SceneEditorExtension>())
        {
            if (!ContextCommandManager.Matches(entry, e) || FindCommand(model, entry.Definition.Id, isWriting) is not { } command) continue;

            command();
            e.Handled = true;
            return;
        }
    }

    private static Action? FindCommand(OtherProjectViewModel model, string id, bool isWriting)
    {
        OtherProjectPlayback playback = model.Playback;
        return id switch
        {
            SceneEditorExtension.ExportCommandId when model.ExportPanel.Value is { } panel => panel.Toggle,
            _ when isWriting => null,
            "editor.playPause" => playback.TogglePlaying,
            "editor.next" => Execute(playback.Next),
            "editor.previous" => Execute(playback.Previous),
            "editor.seekStart" => Execute(playback.Start),
            "editor.seekEnd" => Execute(playback.End),
            "editor.toggleLoop" => () => playback.IsLoopEnabled.Value = !playback.IsLoopEnabled.Value,
            "editor.gotoTimecode" => playback.RequestTimeEdit,
            SceneEditorExtension.TogglePreviewFrameOnlyCommandId => () => playback.IsFrameOnly.Value = !playback.IsFrameOnly.Value,
            _ => null,
        };
    }

    private static Action Execute(ReactiveCommandSlim command) => () =>
    {
        if (command.CanExecute()) command.Execute();
    };

    private void OnActionClick(object? sender, RoutedEventArgs e) => (DataContext as OtherProjectViewModel)?.Notice.Value?.Action?.Invoke();
}
