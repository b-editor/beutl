using Avalonia;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Editor.Components.FileBrowserTab;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.WebBrowserTab;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.TimelineTab.Views;

public sealed partial class TimelineTabView
{
    private readonly CaptionTemplateChooser _captionTemplateChooser = new();

    // Stands for what is dragged over the timeline, which is no element yet, with the type it was made for.
    private (string? Type, Element Element)? _dropPlaceholder;

    private async void TimelinePanel_Drop(object? sender, DragEventArgs e)
    {
        var storage = e.DataTransfer.TryGetValue(StorageDragData.Format);
        using var consumption = storage?.Consumption?.Claim();
        if (ViewModel == null)
            return;
        TimelinePanel.Cursor = Cursors.Arrow;
        TimelineTabViewModel viewModel = ViewModel;
        HideDropOnGroups();
        Point pt = e.GetPosition(TimelinePanel);

        SetClickedPosition(viewModel, pt);

        if (e.DataTransfer.TryGetValue(BrowserDownloadDragData.Format) is { } download)
        {
            e.Handled = true;
            await AddDroppedDownloadAsync(
                viewModel,
                download,
                viewModel.ClickedFrame,
                viewModel.CalculateClickedLayer()
            );
            return;
        }

        if (storage != null)
        {
            e.Handled = true;
            await AddDroppedFilesAsync(viewModel, [], storage);
            return;
        }

        if (
            e.DataTransfer.TryGetValue(BeutlDataFormats.ObjectTemplate) is { } id
            && Guid.TryParse(id, out Guid templateId)
            && viewModel.GetRequiredService<ObjectTemplateService>().FindById(templateId) is { } template
        )
        {
            if (ElementTemplateResolver.CanCreateDescription(template))
            {
                ElementDescription description = ElementTemplateResolver.CreateDescription(
                    template,
                    viewModel.ClickedFrame,
                    viewModel.CalculateClickedLayer()
                );
                viewModel.AddElement.Execute(
                    PlaceDrop(viewModel, viewModel.ClickedFrame, viewModel.CalculateClickedLayer())(description)
                );
            }

            e.Handled = true;
        }
        else if (e.DataTransfer.Contains(BeutlDataFormats.ClipTransition))
        {
            // A transition dropped on an element goes to the edge nearer the pointer.
            string? libraryItemId = e.DataTransfer.TryGetValue(BeutlDataFormats.LibraryItemId);
            if (
                e.DataTransfer.TryGetValue(BeutlDataFormats.ClipTransition) is { } transitionTypeName
                && TypeFormat.ToType(transitionTypeName) is { } transitionType
                && ElementTransitionEdits.IsTransitionType(
                    transitionType,
                    viewModel.GetRequiredService<Beutl.Services.LibraryService>(),
                    libraryItemId
                )
                && FindTransitionDropTarget(viewModel, e, pt) is { } target
            )
            {
                target.Element.ApplyTransition(target.Edge, transitionType, libraryItemId);
            }

            e.Handled = true;
        }
        else if (
            e.DataTransfer.TryGetValue(BeutlDataFormats.EngineObject) is { } typeName
            && TypeFormat.ToType(typeName) is { } type
        )
        {
            string? libraryItemId = e.DataTransfer.TryGetValue(BeutlDataFormats.LibraryItemId);
            AddEngineObjectAtClick(
                viewModel,
                viewModel.GetRequiredService<Beutl.Services.LibraryService>(),
                libraryItemId,
                type,
                PlaceDrop(viewModel, viewModel.ClickedFrame, viewModel.CalculateClickedLayer())
            );

            e.Handled = true;
        }
        else if (SceneFileDrop.GetLocalPaths(e.DataTransfer.TryGetFiles()) is { Length: > 0 } files)
        {
            e.Handled = true;
            await AddDroppedFilesAsync(viewModel, files);
        }
    }

    private Task AddDroppedFilesAsync(
        TimelineTabViewModel viewModel,
        string[] files,
        StorageDragData? storage = null
    ) =>
        SceneFileDrop.AddAsync(
            viewModel.EditorContext,
            viewModel.Scene,
            files,
            viewModel.ClickedFrame,
            viewModel.CalculateClickedLayer(),
            TimelinePanel,
            _captionTemplateChooser,
            viewModel,
            storage: storage,
            place: PlaceDrop(viewModel, viewModel.ClickedFrame, viewModel.CalculateClickedLayer())
        );

    // What is dropped goes into the group that it is dropped in, or on whose folded bar.
    private static Func<ElementDescription, ElementDescription> PlaceDrop(
        TimelineTabViewModel viewModel,
        MediaTime start,
        int layer
    ) =>
        viewModel.FindFoldedTarget(layer, start) is { } folded
            ? description => description with { Group = folded.Id.Value, TakesInNextLayer = false }
            : description => description with { JoinsGroups = true };

    // The file does not exist yet when the button is dropped: wait for the browser to save it, then add it where the
    // pointer landed.
    private async Task AddDroppedDownloadAsync(
        TimelineTabViewModel viewModel,
        BrowserDownloadDragData download,
        MediaTime start,
        int layer
    )
    {
        if (await download.GetSavedFileAsync() is not { } file)
            return;
        await SceneFileDrop.AddAsync(
            viewModel.EditorContext,
            viewModel.Scene,
            [file],
            start,
            layer,
            TimelinePanel,
            _captionTemplateChooser,
            viewModel,
            place: PlaceDrop(viewModel, start, layer)
        );
    }

    // Shows which group the drop would go into, as for an element dragged on the timeline.
    private void ShowDropOnGroups(DragEventArgs e)
    {
        if (ViewModel is not { } viewModel || viewModel.Scene.GroupElements.Count == 0)
            return;

        string? type = e.DataTransfer.TryGetValue(BeutlDataFormats.EngineObject);
        if (_dropPlaceholder is not { } placeholder || placeholder.Type != type)
        {
            HideDropOnGroups();
            var element = new Element { Length = { Value = s_defaultElementLength } };
            // What the type gives a group decides whether the group takes in a part of it. One that only its library item
            // can make goes without.
            if (
                type is not null
                && TypeFormat.ToType(type) is { IsAbstract: false } found
                && found.GetConstructor(Type.EmptyTypes) is not null
                && Activator.CreateInstance(found) is EngineObject obj
            )
            {
                element.Objects.Add(obj);
            }

            _dropPlaceholder = placeholder = (type, element);
        }

        Point position = e.GetPosition(TimelinePanel);
        MediaTime start = position
            .X.PixelToTime(viewModel.Options.Value.Scale)
            .RoundToFrame(viewModel.Scene.GetFrameRate(), MidpointRounding.AwayFromZero);
        int layer = viewModel.ToLayerNumber(position.Y, addHeaders: false);
        var range = new Beutl.Media.TimeRange(start, s_defaultElementLength);
        if (viewModel.Scene.IsPlaceLocked(placeholder.Element, layer, range))
            viewModel.EndGroupDrag();
        else
            viewModel.DragGroups(
                [placeholder.Element],
                placeholder.Element,
                start,
                layer,
                viewModel.FindFoldedTarget(layer, start)
            );
    }

    private void HideDropOnGroups()
    {
        _dropPlaceholder = null;
        ViewModel?.EndGroupDrag();
    }

    private void TimelinePanel_DragOver(object? sender, DragEventArgs e)
    {
        if (!e.DataTransfer.Contains(BeutlDataFormats.ClipTransition))
            ShowDropOnGroups(e);

        if (e.DataTransfer.Contains(BrowserDownloadDragData.Format))
        {
            e.DragEffects = ViewModel is not null ? DragDropEffects.Copy : DragDropEffects.None;
            return;
        }
        if (e.DataTransfer.TryGetValue(StorageDragData.Format) is { } storage)
        {
            e.DragEffects = storage.IsCurrent() ? DragDropEffects.Copy : DragDropEffects.None;
            return;
        }
        if (e.DataTransfer.Contains(BeutlDataFormats.ClipTransition))
        {
            e.DragEffects =
                ViewModel is { } viewModel
                && FindTransitionDropTarget(viewModel, e, e.GetPosition(TimelinePanel))
                    is { Element.IsEditable.Value: true }
                    ? DragDropEffects.Copy
                    : DragDropEffects.None;
            return;
        }

        if (
            e.DataTransfer.Contains(BeutlDataFormats.ObjectTemplate)
            || e.DataTransfer.Contains(BeutlDataFormats.EngineObject)
            || e.DataTransfer.Contains(DataFormat.File)
        )
        {
            e.DragEffects = DragDropEffects.Copy;
        }
    }

    // The element under the pointer and the edge of it the pointer is nearer. The element whose view the
    // pointer is over wins, since clips that overlap on a layer are drawn one above the other.
    private static (ElementViewModel Element, ElementEdge Edge)? FindTransitionDropTarget(
        TimelineTabViewModel viewModel,
        DragEventArgs e,
        Point position
    )
    {
        MediaTime time = position.X.PixelToTime(viewModel.Options.Value.Scale);
        ElementViewModel? element =
            (e.Source as Visual)?.FindAncestorOfType<ElementView>(includeSelf: true)?.DataContext as ElementViewModel;
        if (element == null)
        {
            int layer = viewModel.ToLayerNumber(position.Y);
            Element? hit = viewModel.Scene.Children.FirstOrDefault(item =>
                item.ZIndex.Value == layer && item.Range.Contains(time)
            );
            element = hit is null ? null : viewModel.GetViewModelFor(hit);
        }

        if (element == null)
            return null;

        Element model = element.Model;
        MediaTime middle = model.Start.Value + new MediaTime(model.Length.Value.Flicks / 2);
        return (element, time < middle ? ElementEdge.Start : ElementEdge.End);
    }
}
