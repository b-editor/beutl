using Beutl.Animation;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.Editor.Components.SceneInputs.ViewModels;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.PropertyEditors.Services;

// Where the keyframes of a property are edited in full: a graph editor tab, and the inline view on the timeline.
internal static class KeyFrameEditing
{
    // The inline view lies on the timeline track of an element; a copy that stands for several or an input has none.
    public static bool HasInlineView(PropertyEditorViewModel editor)
        => !editor.EditsSeveralElements && editor.GetService<Element>() is not null;

    public static void OpenGraphEditor(PropertyEditorViewModel editor)
    {
        if (editor is not { IsDisposed: false, CanEditProperty.Value: true, PropertyAdapter: IAnimatablePropertyAdapter property }
            || editor.GetService<IEditorContext>() is not { } editorContext)
        {
            return;
        }

        PrepareToEdit(editor);

        var animation = property.Animation as IKeyFrameAnimation;
        // The value of an input, or a property of an object that is its value.
        SceneInput? input = editor.EngineProperties is [var first, ..]
            ? (first.GetOwnerObject() as IHierarchical)?.FindHierarchicalParent<SceneInput>()
            : null;
        Element? element = input is null ? editor.GetService<Element>() : null;
        GraphEditorTabViewModel graphEditorTab =
            GraphEditorTabViewModel.FindReusable(editorContext, (Hierarchical?)input ?? element, animation)
            ?? new GraphEditorTabViewModel(editorContext);
        graphEditorTab.Element.Value = element;
        graphEditorTab.Input.Value = input;
        graphEditorTab.Select(animation);
        editorContext.OpenToolTab(graphEditorTab);
    }

    public static void OpenInlineView(PropertyEditorViewModel editor)
    {
        if (editor is not { IsDisposed: false, CanEditProperty.Value: true, PropertyAdapter: IAnimatablePropertyAdapter property }
            || editor.GetService<IEditorContext>() is not { } editorContext
            || editor.GetService<Element>() is not { } element)
        {
            return;
        }

        PrepareToEdit(editor);

        if (property.Animation is IKeyFrameAnimation
            && editor.InlineProperty is { } inlineProperty
            && FindOrOpenTimeline(editorContext) is { } timeline)
        {
            timeline.AttachInline(inlineProperty, element);
        }
    }

    private static void PrepareToEdit(PropertyEditorViewModel editor)
    {
        editor.PrepareToEditAnimation();
        // Both show what the element has, which the scene's own keyframes are not.
        editor.GetService<IPlacedSceneInputCommands>()?.Keep();
    }

    // The inline view lives in the timeline, so a closed timeline is opened first, the way the graph editor's tab is.
    private static TimelineTabViewModel? FindOrOpenTimeline(IEditorContext editorContext)
    {
        if (editorContext.FindToolTab<TimelineTabViewModel>() is { } timeline)
        {
            // It can be behind another tab, such as the graph editor, which opens in the same dock.
            editorContext.OpenToolTab(timeline);
            return timeline;
        }

        var created = new TimelineTabViewModel(editorContext);
        if (editorContext.OpenToolTab(created))
            return created;

        created.Dispose();
        return null;
    }
}
