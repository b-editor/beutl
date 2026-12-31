using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings.Extensions;
using AvaRect = Avalonia.Rect;
using AvaSize = Avalonia.Size;
using Point = Beutl.Graphics.Point;
using Size = Beutl.Graphics.Size;
using TextBlock = Beutl.Graphics.Shapes.TextBlock;

namespace Beutl.Views;

// What is selected in the preview: the boxes around several elements, and the bar with what can be done with them.
public partial class PlayerView
{
    // Between the bar and what it belongs to, which leaves the handles free.
    private const double BarGap = 14;

    // Between the bar and the edge of the preview.
    private const double BarInset = 4;

    // Between the bar and the top of an element that leaves no room above or below it.
    private const double BarOverlap = 8;

    private void SetupSelectionBar()
    {
        selectionBar.ActionRequested += Perform;
        previewViewport.SizeChanged += (_, _) =>
        {
            UpdateSelectionBar();
            ShowTextEdit();
            PlaceInputOverlay();
            PlaceAgentMarks();
            PlaceSubjectOverlay();
            PlaceCroppedPicture();
        };
    }

    private void SubscribeSelectionBar(PlayerViewModel viewModel)
    {
        viewModel.EditViewModel.GetRequiredService<IEditorSelection>().SelectedElements.CollectionChangedAsObservable()
            .ObserveOnUIDispatcher()
            .Subscribe(_ =>
            {
                if (_textEdit is { } edit && !viewModel.SelectedElements.Contains(edit.Element)) edit.End();
                UpdateTransformHandles();
            })
            .DisposeWith(_disposables);
        viewModel.IsSelectedHere.Select(_ => 0)
            .Merge(viewModel.ShowsPreviewBar.Select(_ => 0))
            .ObserveOnUIDispatcher()
            .Subscribe(_ => UpdateSelectionBar())
            .DisposeWith(_disposables);
        Disposable.Create(() =>
        {
            EndTextEdit();
            selectionBar.DataContext = null;
        }).DisposeWith(_disposables);
    }

    // For several elements, and for one that has no handles. The boxes come with the frame that shows them, as handles do.
    private void UpdateSelectionBoxes(PlayerViewModel viewModel, IReadOnlyList<Element> elements)
    {
        MediaTime time = viewModel.DisplayedTime;
        Drawable[] drawables = [.. elements.Where(element => element.Range.Contains(time)).Select(ResolveOverlayDrawable).OfType<Drawable>()];
        if (drawables.Length == 0)
        {
            ClearTransformHandleOverlay();
            return;
        }

        viewModel.ShowSelection(elements, drawables[0]);
        transformHandlesOverlay.Clear();
        UpdateGradient();
        int generation = Interlocked.Increment(ref _transformHandleGeneration);
        SceneRenderer renderer = viewModel.EditViewModel.Renderer.Value;
        Size frame = viewModel.EditViewModel.Scene.FrameSize.Value.ToSize(1);
        _ = UpdateAsync();

        async Task UpdateAsync()
        {
            try
            {
                // A newer request takes the place of this one while it waits.
                Point[][] boxes = await RenderThread.Dispatcher.InvokeAsync(
                    () => renderer.IsDisposed || generation != Volatile.Read(ref _transformHandleGeneration)
                        ? []
                        : drawables.Select(drawable => PlayerViewModel.FindCorners(renderer, drawable, frame)).OfType<Point[]>().ToArray());
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (generation != Volatile.Read(ref _transformHandleGeneration) || ViewportTransform is not { } viewport) return;

                    transformHandlesOverlay.ShowSelectionBoxes(
                        [.. boxes.Select(box => box.Select(corner => viewport.ToPreview(corner.ToAvaPoint())).ToArray())]);
                    UpdateSelectionBar();
                });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                _logger.LogError(ex, "Failed to find the boxes of the selected elements.");
            }
        }
    }

    // Shows the bar while nothing else goes on in the preview, or takes it away. What it was for stays in it while it fades out.
    private void UpdateSelectionBar()
    {
        if (DataContext is PlayerViewModel
            {
                IsPlaybackActive: false, AreEditingHandlesShown.Value: true, ShowsPreviewBar.Value: true, IsSelectedHere.Value: true,
                Selection.Value: { } selection,
            }
            && _mouseState is null or { IsDragging: false }
            && _textEdit is null && FindGradient() is null && !_showsAllPeople
            && transformHandlesOverlay.SelectedBounds is { } bounds
            && transformHandlesOverlay.TransformToVisual(previewViewport) is { } toViewport)
        {
            selectionBar.DataContext = selection;
            RevealMotion.SetIsShown(selectionBar, true);
            PlaceBar(selectionBar, bounds.TransformToAABB(toViewport), new AvaRect(transformHandlesOverlay.Bounds.Size).TransformToAABB(toViewport));
        }
        else
        {
            RevealMotion.SetIsShown(selectionBar, false);
        }
    }

    // Above what is selected, below it where the preview ends, or over its top when it fills the preview.
    private void PlaceBar(Control bar, AvaRect selected, AvaRect frame)
    {
        bar.Measure(AvaSize.Infinity);
        AvaSize size = bar.DesiredSize;
        AvaSize room = previewViewport.Bounds.Size;
        double top = selected.Top - BarGap - size.Height;
        if (top < BarInset) top = selected.Bottom + BarGap;
        if (top + size.Height > room.Height - BarInset) top = Math.Max(BarInset, Math.Max(frame.Top, selected.Top) + BarOverlap);

        Canvas.SetTop(bar, Math.Round(top));
        Canvas.SetLeft(bar, Math.Round(
            Math.Clamp(selected.Center.X - (size.Width / 2), BarInset, Math.Max(BarInset, room.Width - size.Width - BarInset))));
    }

    // The keys of the actions, Enter, which edits a text, and Escape, which closes the window of a brush, or selects nothing.
    private bool HandleSelectionKey(PlayerViewModel viewModel, KeyEventArgs e)
    {
        if (viewModel is not { IsPlaybackActive: false, AreEditingHandlesShown.Value: true, Selection.Value: { } selection }) return false;

        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None && !viewModel.IsEffectComparisonActive.Value)
        {
            if (viewModel.EditViewModel.GetRequiredService<OpenBrush>().Current.Value is { } brush)
                brush.RequestedWindow.Value = false;
            else
                viewModel.SelectHere(() => viewModel.EditViewModel.GetRequiredService<IEditorSelection>().SelectOnly([]));
            return true;
        }

        if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None && selection.HasText)
        {
            Perform(PreviewAction.EditText, null);
            return true;
        }

        selection.Refresh();
        if (PreviewSelectionBar.FindAction(e) is not { } action || !selection.Actions.Contains(action)) return false;

        // The color that is marked on the line of a gradient goes before the object does.
        if (action == PreviewAction.Delete && FindGradient() is { } gradient)
            RemoveSelectedColor(viewModel, gradient);
        else
            Perform(action, null);
        return true;
    }

    // The place is the button that asks for it, or null for the menu.
    private void Perform(PreviewAction action, Control? place)
    {
        if (DataContext is not PlayerViewModel { Selection.Value: { } selection } viewModel || !selection.IsEnabled(action)) return;

        switch (action)
        {
            case PreviewAction.EditText:
                BeginTextEdit(viewModel, selection.Elements[0], (TextBlock)selection.Drawable!);
                break;
            case PreviewAction.Fill:
                ToggleBrushWindow(viewModel, selection);
                break;
            case PreviewAction.EditPath:
                EditPath(viewModel, selection);
                break;
            case PreviewAction.Fit when place is not null:
                CreateFitMenu(selection.Fit!).ShowAt(place);
                break;
            case PreviewAction.Replace:
                _ = ReplaceSourceAsync(selection);
                break;
            case PreviewAction.FlipHorizontally:
                viewModel.FlipSelection();
                break;
            case PreviewAction.Center:
                CreateTransformHandlesHandler(viewModel, TransformHandlesOverlay.HandleKind.Center)
                    .MoveToMiddle(selection.Drawable!, selection.Elements[0]);
                break;
            case PreviewAction.Group:
                viewModel.GroupSelection();
                break;
            case PreviewAction.Duplicate:
                viewModel.DuplicateSelection();
                break;
            case PreviewAction.Delete:
                viewModel.DeleteSelection();
                break;
            case PreviewAction.More when place is not null && framePanel.ContextFlyout is FAMenuFlyout menu:
                menu.Placement = PlacementMode.BottomEdgeAlignedLeft;
                menu.ShowAt(place);
                break;
        }
    }

    // The window of the property panel, so that a brush never has two.
    private static void ToggleBrushWindow(PlayerViewModel viewModel, PreviewSelectionViewModel selection)
    {
        EditViewModel editor = viewModel.EditViewModel;
        Element element = selection.Elements[0];
        IProperty property = selection.Fill!.PropertyAdapter.GetEngineProperty()!;
        if (FindFill() is { IsWindowOpen.Value: true } open)
        {
            open.RequestedWindow.Value = false;
            return;
        }

        ShowPanel(viewModel, element)?.Reveal(selection.Drawable!, property.Name);
        FindFill()?.RequestedWindow.Value = true;

        BrushEditorViewModel? FindFill() => FindPanel(editor, element)?.FindEditor(selection.Drawable!, property.Name) as BrushEditorViewModel;
    }

    // The property panel with the element, which is opened when it is closed, and brought to the front.
    private static ElementPropertyTabViewModel? ShowPanel(PlayerViewModel viewModel, Element element)
    {
        viewModel.SelectHere(() => viewModel.EditViewModel.GetRequiredService<IEditorSelection>().Select(element, notifyIfSelected: true));
        return FindPanel(viewModel.EditViewModel, element);
    }

    private static ElementPropertyTabViewModel? FindPanel(EditViewModel editor, Element element)
        => editor.FindToolTab<ElementPropertyTabViewModel>(tab => tab.Element.Value == element);

    private static void EditPath(PlayerViewModel viewModel, PreviewSelectionViewModel selection)
    {
        if (selection.Drawable is GeometryShape { Data.Value: PathGeometry { Figures: [var figure, ..] } } shape
            && ShowPanel(viewModel, selection.Elements[0])?.FindEditor(shape, nameof(GeometryShape.Data)) is IGeometryEditorContext geometry)
        {
            geometry.ExpandForEditing();
            if (geometry.FindPathFigureContext(figure) is { } context) viewModel.PathEditor.StartEdit(context);
        }
    }

    internal static FAMenuFlyout CreateFitMenu(FrameFitEditorViewModel fit)
    {
        var menu = new FAMenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        foreach (FARadioMenuFlyoutItem item in CreateFitItems(fit)) menu.Items.Add(item);
        return menu;
    }

    private static IEnumerable<FARadioMenuFlyoutItem> CreateFitItems(FrameFitEditorViewModel fit)
    {
        foreach (FrameFit choice in (FrameFit[])[FrameFit.Fit, FrameFit.Fill, FrameFit.None])
        {
            var field = typeof(FrameFit).GetField(choice.ToString())!;
            var item = new FARadioMenuFlyoutItem
            {
                Text = TypeDisplayHelpers.GetLocalizedName(field),
                IsChecked = fit.Value.Value == choice,
            };
            ToolTip.SetTip(item, TypeDisplayHelpers.GetLocalizedDescription(field));
            item.Click += (_, _) => fit.ConfirmEdit(fit.Value.Value, choice);
            yield return item;
        }
    }

    // The element keeps its length and its place, which are what one has edited around.
    private async Task ReplaceSourceAsync(PreviewSelectionViewModel selection)
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;

        DecoderRegistry? decoders = CoreObjectPickerHelper.GetDecoders(this, selection.Source);
        FilePickerOpenOptions options = selection.Source is VideoSourceEditorViewModel
            ? MediaSourceEditorHelper.CreateOpenOptions(decoders, "Video File", decoder => decoder.VideoExtensions())
            : SharedFilePickerOptions.OpenImage();
        IReadOnlyList<IStorageFile> files = await storage.OpenFilePickerAsync(options);
        if (files is not [var file, ..] || file.TryGetLocalPath() is not { } path) return;

        switch (selection.Source)
        {
            case VideoSourceEditorViewModel video:
                video.Open(path);
                break;
            case ImageSourceEditorViewModel image:
                image.Open(path);
                break;
        }
    }
}
