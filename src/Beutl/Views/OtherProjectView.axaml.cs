using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Beutl.Api.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Services.PrimitiveImpls;
using Beutl.ViewModels;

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

    // The key of the editor for a scene of this computer.
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || (DataContext as OtherProjectViewModel)?.ExportPanel.Value is not { } panel
            || AppHelper.GetContextCommandManager?.Invoke()?.GetDefinitions<SceneEditorExtension>()
                .FirstOrDefault(entry => entry.Definition.Id == SceneEditorExtension.ExportCommandId) is not { } export
            || !ContextCommandManager.Matches(export, e))
            return;

        panel.Toggle();
        e.Handled = true;
    }

    private void OnActionClick(object? sender, RoutedEventArgs e) => (DataContext as OtherProjectViewModel)?.Notice.Value?.Action?.Invoke();
}
