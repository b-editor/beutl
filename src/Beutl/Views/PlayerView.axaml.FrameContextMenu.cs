using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Helpers;
using Beutl.IO;
using Beutl.Media;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.ViewModels;
using Beutl.ViewModels.Dialogs;
using Beutl.Views.Dialogs;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using AvaPoint = Avalonia.Point;
using FluentIconSource = FluentIcons.Avalonia.Fluent.FluentIconSource;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Views;

public partial class PlayerView
{
    private FAMenuFlyoutItem _saveElementAsImage = null!;
    private FAMenuFlyoutItem _sendFrameToAgent = null!;

    private void ConfigureFrameContextMenu(Control control)
    {
        _saveElementAsImage = new FAMenuFlyoutItem
        {
            Text = Strings.SaveSelectedElementAsImage,
            IsEnabled = false
        };
        _saveElementAsImage.Click += OnSaveElementAsImageClick;
        var saveFrameAsImage = new FAMenuFlyoutItem
        {
            Text = Strings.SaveFrameAsImage,
            IconSource = new FluentIconSource
            {
                Icon = Icon.Image
            },
        };
        saveFrameAsImage.Click += OnSaveFrameAsImageClick;
        _sendFrameToAgent = new FAMenuFlyoutItem
        {
            Text = AgentStrings.SendFrameToAgent,
            IconSource = new FluentIconSource { Icon = Icon.Bot }
        };
        _sendFrameToAgent.Click += OnSendFrameToAgentClick;
        var fitPreview = new FAMenuFlyoutItem
        {
            Text = Strings.PreviewZoomFit
        };
        fitPreview.Click += OnFitPreviewClick;
        var frameOnly = new FAMenuFlyoutItem();
        frameOnly.Click += (_, _) => (DataContext as PlayerViewModel)?.ToggleFrameOnlyView();
        var addMarkerHere = new FAMenuFlyoutItem
        {
            Text = Strings.AddMarkerHere,
            IconSource = new FluentIconSource { Icon = Icon.LocationAdd },
        };
        addMarkerHere.Click += OnAddMarkerHereClick;
        var addMarkerSeparator = new FAMenuFlyoutSeparator();
        var openScene = new FAMenuFlyoutItem
        {
            Text = Strings.OpenScene,
            IconSource = new FluentIconSource { Icon = Icon.Open },
        };
        openScene.Click += (_, _) =>
        {
            if (DataContext is PlayerViewModel { Selection.Value.Drawable: { } placement } viewModel)
                PlacedScene.Open(viewModel.EditViewModel, placement);
        };
        var openSceneSeparator = new FAMenuFlyoutSeparator();
        var selectionSeparator = new FAMenuFlyoutSeparator();
        FAMenuFlyoutItemBase[] selectionItems = [.. CreateSelectionItems()];
        var showBar = new FAToggleMenuFlyoutItem { Text = Strings.PreviewBar_Show };
        ToolTip.SetTip(showBar, Strings.PreviewBar_Description);
        showBar.Click += (_, _) => (DataContext as PlayerViewModel)?.ShowsPreviewBar.Value = showBar.IsChecked;

        var menu = new FAMenuFlyout()
        {
            Items =
            {
                openScene,
                openSceneSeparator,
                addMarkerHere,
                addMarkerSeparator,
                saveFrameAsImage,
                _saveElementAsImage,
                _sendFrameToAgent,
                fitPreview,
                frameOnly,
                showBar
            }
        };
        int selectionIndex = menu.Items.IndexOf(addMarkerHere);
        for (int i = 0; i < selectionItems.Length; i++) menu.Items.Insert(selectionIndex + i, selectionItems[i]);
        menu.Items.Insert(selectionIndex + selectionItems.Length, selectionSeparator);
        menu.Opening += (sender, e) =>
        {
            AvaPoint? pressed = _rightPressImagePoint;
            SceneMarker? pin = _rightPressPin;
            TakeMenuFramePoint();
            if (_textEdit is not null)
            {
                ((System.ComponentModel.CancelEventArgs)e).Cancel = true;
                ShowTextMenu();
                return;
            }

            if (OpenPinMenu(pin) || (pressed is { } point && OpenMotionPathMenu(point)))
            {
                ((System.ComponentModel.CancelEventArgs)e).Cancel = true;
                return;
            }

            bool isFrameOnly = IsFrameOnlyView;
            // The camera tool takes the right button, but the frame-only view has no tools.
            if (!isFrameOnly && DataContext is PlayerViewModel viewModel && viewModel.IsCameraMode.Value)
            {
                ((System.ComponentModel.CancelEventArgs)e).Cancel = true;
                return;
            }

            SelectForMenu();
            PreviewSelectionViewModel? selection = isFrameOnly ? null : (DataContext as PlayerViewModel)?.Selection.Value;
            selection?.Refresh();
            foreach (FAMenuFlyoutItemBase item in selectionItems)
            {
                var action = (PreviewAction)item.Tag!;
                item.IsVisible = selection?.Actions.Contains(action) == true;
                item.IsEnabled = selection?.IsEnabled(action) == true;
                switch (item)
                {
                    case FAMenuFlyoutItem command:
                        command.InputGesture = PreviewSelectionBar.GetGesture(action);
                        break;
                    case FAMenuFlyoutSubItem choices:
                        choices.Items.Clear();
                        if (selection?.Fit is not { } fit) break;
                        foreach (FARadioMenuFlyoutItem choice in CreateFitItems(fit)) choices.Items.Add(choice);
                        break;
                }
            }

            selectionSeparator.IsVisible = selection is not null;
            openScene.IsVisible = openSceneSeparator.IsVisible
                = selection is { Drawable: { } placement } && DataContext is PlayerViewModel player && PlacedScene.CanOpen(player.EditViewModel, placement);

            // The frame-only view selects nothing and edits nothing, so only what looks at the frame stays.
            _saveElementAsImage.IsVisible = !isFrameOnly;
            _sendFrameToAgent.IsVisible = !isFrameOnly;
            showBar.IsVisible = !isFrameOnly;
            showBar.IsChecked = DataContext is PlayerViewModel { ShowsPreviewBar.Value: true };
            addMarkerHere.IsVisible = !isFrameOnly;
            addMarkerSeparator.IsVisible = !isFrameOnly;
            // A pin goes on the point the menu was opened at, on the frame shown, which playback would move away from.
            addMarkerHere.IsEnabled = _menuFramePoint is not null
                                      && DataContext is PlayerViewModel { Scene: not null, IsPlaybackActive: false };
            _saveElementAsImage.IsEnabled = _lastSelected.TryGetTarget(out _);
            _sendFrameToAgent.IsEnabled = AgentComposerLauncher.IsAvailable((DataContext as PlayerViewModel)?.EditViewModel);
            fitPreview.InputGesture = GetPreviewCommandGesture(SceneEditorExtension.PreviewZoomFitCommandId);
            frameOnly.Text = isFrameOnly ? Strings.ExitPreviewFrameOnly : Strings.PreviewFrameOnly;
            frameOnly.IconSource = new FluentIconSource { Icon = isFrameOnly ? Icon.FullScreenMinimize : Icon.FullScreenMaximize };
            frameOnly.InputGesture = GetPreviewCommandGesture(SceneEditorExtension.TogglePreviewFrameOnlyCommandId);
        };
        control.ContextFlyout = menu;
    }

    // What the bar offers, except for the button that opens this menu.
    private IEnumerable<FAMenuFlyoutItemBase> CreateSelectionItems()
    {
        foreach (PreviewAction action in Enum.GetValues<PreviewAction>().Except([PreviewAction.More]))
        {
            if (action == PreviewAction.Fit)
            {
                yield return new FAMenuFlyoutSubItem
                {
                    Text = PreviewSelectionBar.GetName(action),
                    IconSource = PreviewSelectionBar.GetIcon(action),
                    Tag = action,
                };
                continue;
            }

            var item = new FAMenuFlyoutItem
            {
                Text = PreviewSelectionBar.GetName(action),
                IconSource = PreviewSelectionBar.GetIcon(action),
                Tag = action,
            };
            item.Click += (_, _) => Perform(action, null);
            yield return item;
        }
    }

    // The menu is for the element that it is opened on. Beside all of them, it is for those that are selected.
    private void SelectForMenu()
    {
        if (_menuFramePoint is not { } point
            || DataContext is not PlayerViewModel { IsPlaybackActive: false, AreEditingHandlesShown.Value: true, Scene: { } scene } viewModel)
        {
            return;
        }

        MediaTime time = viewModel.DisplayedTime;
        SceneRenderer renderer = viewModel.EditViewModel.Renderer.Value;
        if (QueryRenderThread(
                () => renderer.IsDisposed ? null : renderer.HitTest(renderer.Compositor.EvaluateGraphics(time), point), null) is not { } drawable
            || FindElementOf(scene, drawable, time) is not { } element)
        {
            return;
        }

        if (!viewModel.SelectedElements.Contains(element))
        {
            _lastSelected.SetTarget(drawable);
            viewModel.SelectHere(() => viewModel.EditViewModel.GetRequiredService<IEditorSelection>().SelectOnly([element]));
            UpdateTransformHandles();
        }
        // Another object of the element.
        else if (viewModel.SelectedElements is [_] selected && element.Objects.Contains(drawable)
            && !ReferenceEquals(viewModel.Selection.Value?.Drawable, drawable))
        {
            _lastSelected.SetTarget(drawable);
            UpdateTransformHandles();
            viewModel.ShowSelection(selected, drawable);
        }

        // The handles of what has just been selected are still on their way, but the menu opens now.
        if (viewModel.Selection.Value?.Elements.SequenceEqual(viewModel.SelectedElements) != true)
            viewModel.ShowSelection(viewModel.SelectedElements, drawable);
    }

    private void OnFitPreviewClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PlayerViewModel viewModel)
        {
            viewModel.RequestPreviewZoom(PreviewZoomAction.Fit);
            _logger.LogInformation("Zoom reset to default.");
        }
    }

    private async void OnSendFrameToAgentClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PlayerViewModel viewModel)
            await AgentComposerLauncher.SendFrameAsync(viewModel.EditViewModel);
    }
    internal static async Task<IStorageFile?> SaveImageFilePicker(string name, IStorageProvider storage)
    {
        FilePickerSaveOptions options = SharedFilePickerOptions.SaveImage();
        options.SuggestedFileName = CreateImageFileName(name, DateTime.Now);
        options.SuggestedStartLocation = await storage.TryGetWellKnownFolderAsync(WellKnownFolder.Pictures);
        return await storage.SaveFilePickerAsync(options);
    }

    internal static string CreateImageFileName(string name, DateTime time) => string.Create(CultureInfo.InvariantCulture, $"{name} {time:yyyy-MM-dd HHmmss}.png");

    internal static Task SaveImage(IStorageFile file, Bitmap bitmap)
    {
        string extension = Path.GetExtension(file.Name).ToLowerInvariant();
        EncodedImageFormat format = extension switch
        {
            ".png" or "" => EncodedImageFormat.Png,
            ".jpg" or ".jpeg" => EncodedImageFormat.Jpeg,
            ".webp" => EncodedImageFormat.Webp,
            _ => throw new NotSupportedException($"{Strings.Unsupported}: {extension}"),
        };
        // Every desktop save picker hands out files with a local path.
        string path = file.TryGetLocalPath()
            ?? throw new NotSupportedException("Images can only be saved to a local file.");
        using var output = new StagedOutputFile(path);
        if (!bitmap.Save(output.TemporaryPath, format))
            throw new IOException(MessageStrings.FailedToSaveImage);
        output.Commit(CancellationToken.None);
        return Task.CompletedTask;
    }

    // Prompts for the output-resolution multiplier. Returns the chosen scale, or null on cancel.
    private static async Task<float?> PromptSaveScale(TopLevel topLevel, PixelSize baseSize)
    {
        using var dialogViewModel = new SaveFrameDialogViewModel(baseSize);
        var dialog = new SaveFrameDialog { DataContext = dialogViewModel };
        if (await dialog.ShowForViewAsync(topLevel) != FAContentDialogResult.Primary) return null;

        return dialogViewModel.SelectedScale.Value;
    }

    private async void OnSaveElementAsImageClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is { StorageProvider: { } storage } topLevel
            && DataContext is PlayerViewModel { Scene: Scene scene } viewModel
            && _lastSelected.TryGetTarget(out Drawable? drawable))
        {
            try
            {
                // Size the guard against the element's actual bounds.
                PixelSize elementSize = await viewModel.MeasureSelectedDrawable(drawable);

                // A 0x0 element cannot be rendered; report up-front.
                if (!SaveFrameScale.ProducesRenderableSurface(elementSize, 1f))
                {
                    Notifications.ShowInformation(
                        string.Empty, MessageStrings.SaveImageElementRendersNothing);
                    return;
                }

                if (await PromptSaveScale(topLevel, elementSize) is not { } scale) return;

                Type type = drawable.GetType();
                string additional = TypeDisplayHelpers.GetLocalizedName(type);
                IStorageFile? file = await SaveImageFilePicker(additional, storage);

                if (file != null)
                {
                    using Bitmap bitmap = await viewModel.DrawSelectedDrawable(drawable, scale);
                    await SaveImage(file, bitmap);
                    _logger.LogInformation("Selected element saved as image: {FilePath}", file.Path);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to save selected element as image.");
                Notifications.ShowError(MessageStrings.FailedToSaveImage, ex.Message);
            }
        }
    }

    private async void OnSaveFrameAsImageClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is { StorageProvider: { } storage } topLevel
            && DataContext is PlayerViewModel { Scene: Scene scene } viewModel)
        {
            try
            {
                if (await PromptSaveScale(topLevel, scene.FrameSize.Value) is not { } scale) return;

                string additional = Path.GetFileNameWithoutExtension(scene.Uri!.LocalPath);
                IStorageFile? file = await SaveImageFilePicker(additional, storage);

                if (file != null)
                {
                    using Bitmap bitmap = await viewModel.DrawFrameAtScale(scale);
                    await SaveImage(file, bitmap);
                    _logger.LogInformation("Frame saved as image: {FilePath}", file.Path);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to save frame as image.");
                Notifications.ShowError(MessageStrings.FailedToSaveImage, ex.Message);
            }
        }
    }
}
