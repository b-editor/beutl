using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Beutl.Configuration;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.PropertyEditors.Views;

internal static class MediaSourceEditorHelper
{
    // The picker offers what the editor's decoders open, else the decoders its window passes down.
    public static void UpdateFileTypes(
        Control editor,
        StorageFileEditor fileEditor,
        TextBlock message,
        string fileTypeName,
        Func<IDecoderInfo, IEnumerable<string>> extensions
    )
    {
        DecoderRegistry? decoders = CoreObjectPickerHelper.GetDecoders(editor, editor.DataContext);
        string[] fileExtensions = decoders?.FileExtensions.GetFilePatterns(extensions) ?? [];
        message.IsVisible = fileExtensions.Length == 0;
        message.Text = MessageStrings.NoSupportedExtensionsFound;

        fileEditor.OpenOptions = new FilePickerOpenOptions
        {
            FileTypeFilter = [new FilePickerFileType(fileTypeName) { Patterns = fileExtensions }],
        };
    }

    public static void MatchElementToOriginalDuration(PropertyEditorViewModel vm)
    {
        // While the element property tab edits several elements, its editors edit a copy that lies on no timeline, and
        // the new media reached the selected elements instead: each of them, or only one for a node graph's input.
        if (vm.GetService<MultiElementEditSession>() is { } session)
        {
            MatchElementsToOriginalDuration(vm, session.ReachedByLastValueEdit);
            return;
        }

        if (vm.GetService<Element>() is not { } element)
            return;

        // An open timeline also animates the clip to its new length.
        TimelineTabViewModel? timeline = vm.GetService<IEditorContext>()?.FindToolTab<TimelineTabViewModel>();
        if (timeline?.GetViewModelFor(element) is { } elmViewModel)
        {
            elmViewModel.ChangeToOriginalDuration.Execute();
            return;
        }

        if (
            element.FindHierarchicalParent<Scene>() is { } scene
            && vm.GetService<IElementResizeService>() is { } resizeService
        )
        {
            resizeService.ResizeToOriginalDuration(
                scene,
                element,
                vm.GetRequiredService<GlobalConfiguration>().EditorConfig.IsRippleEnabled.Value
            );
        }
    }

    // Each element takes the length of its own new media, all of them in one undo step, as the replacement of the media
    // was one.
    private static void MatchElementsToOriginalDuration(PropertyEditorViewModel vm, IReadOnlyList<Element> elements)
    {
        if (vm.GetService<IElementResizeService>() is not { } resizeService)
            return;

        bool ripple = vm.GetRequiredService<GlobalConfiguration>().EditorConfig.IsRippleEnabled.Value;
        TimelineTabViewModel? timeline = vm.GetService<IEditorContext>()?.FindToolTab<TimelineTabViewModel>();
        foreach (
            IGrouping<Scene, Element> group in elements
                .Select(element => (Element: element, Scene: element.FindHierarchicalParent<Scene>()))
                .Where(entry => entry.Scene is not null)
                .GroupBy(entry => entry.Scene!, entry => entry.Element)
        )
        {
            // An open timeline also animates the clips to their new lengths.
            (ElementViewModel ViewModel, ElementViewModel.PrepareAnimationContext Context)[] animations = timeline
                is null
                ? []
                :
                [
                    .. group
                        .Select(timeline.GetViewModelFor)
                        .OfType<ElementViewModel>()
                        .Select(viewModel => (viewModel, viewModel.PrepareAnimation())),
                ];

            if (resizeService.ResizeToOriginalDuration(group.Key, [.. group], ripple))
            {
                foreach ((ElementViewModel viewModel, ElementViewModel.PrepareAnimationContext context) in animations)
                {
                    _ = viewModel.AnimationRequest(context);
                }
            }
        }
    }
}
