using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;

namespace Beutl.Views;

public partial class PlayerView
{
    internal PresentationWindow? Presentation { get; private set; }

    private void OnPresentationClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control button || TopLevel.GetTopLevel(this) is not Window owner)
            return;

        var menu = new FAMenuFlyout();
        if (Presentation is { } existing)
        {
            var fullscreen = new FAMenuFlyoutItem { Text = Strings.PresentationToggleFullScreen };
            fullscreen.Click += (_, _) => existing.ToggleFullScreen();
            var close = new FAMenuFlyoutItem { Text = Strings.PresentationClose };
            close.Click += (_, _) => existing.Close();
            menu.Items.Add(fullscreen);
            menu.Items.Add(close);
        }
        else
        {
            var windowed = new FAMenuFlyoutItem { Text = Strings.PresentationWindowed };
            windowed.Click += (_, _) => OpenPresentation(owner.Screens.ScreenFromWindow(owner), false);
            menu.Items.Add(windowed);
            int number = 0;
            foreach (Screen screen in owner.Screens.All)
            {
                number++;
                string name = screen.DisplayName ?? string.Format(Strings.PresentationDisplay, number);
                var item = new FAMenuFlyoutItem
                {
                    Text = $"{Strings.PresentationFullScreen}: {name} ({screen.Bounds.Width} × {screen.Bounds.Height})",
                };
                item.Click += (_, _) => OpenPresentation(screen, true);
                menu.Items.Add(item);
            }
        }
        menu.Items.Add(new FAMenuFlyoutSeparator());
        var mobile = new FAMenuFlyoutItem { Text = Strings.MobilePreview };
        mobile.Click += (_, _) => OpenMobilePreview();
        menu.Items.Add(mobile);
        menu.ShowAt(button);
    }

    internal void OpenMobilePreview()
    {
        if (DataContext is not PlayerViewModel player)
            return;
        var editor = player.EditViewModel;
        if (editor.FindToolTab<MobilePreviewTabViewModel>() is { } existing)
            editor.OpenToolTab(existing);
        else
        {
            var tab = new MobilePreviewTabViewModel(editor);
            if (!editor.OpenToolTab(tab))
                tab.Dispose();
        }
    }

    internal void OpenPresentation(Screen? screen, bool fullscreen)
    {
        if (DataContext is not PlayerViewModel player || TopLevel.GetTopLevel(this) is not Window owner)
            return;
        if (Presentation is { } existing)
        {
            existing.Activate();
            return;
        }

        var window = new PresentationWindow(player);
        Presentation = window;
        window.Closed += (_, _) => Presentation = null;
        // Its life follows the main window, and not the window of a scene of its own, which can give the scene back meanwhile.
        window.ShowOnScreen(player.EditViewModel.EditorService.Window ?? owner, screen, fullscreen);
    }
}
