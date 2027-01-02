using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.LibraryTab.ViewModels;

// Where an entry goes when it is added without a drag, or why it cannot go anywhere now.
internal readonly record struct LibraryAddTarget(bool CanAdd, string Text);

// Adds entries without a drag: an object goes to the playhead, an effect on the selected elements, a transition on the end
// of the selected element that is nearer the playhead, and an easing on the selected keyframes.
public sealed partial class LibraryTabViewModel
{
    private static readonly MediaTime s_defaultElementLength = MediaTime.FromSeconds(5);

    // The easing under the pointer, and the graph that shows where it would go.
    private (LibraryEntryViewModel? Entry, GraphEditorViewModel? Graph) _offered;

    private IEditorContext? EditorContext
        => _editor as IEditorContext ?? _editor?.GetService(typeof(IEditorContext)) as IEditorContext;

    private IReadOnlyList<Element> SelectedElements
        => _editor?.GetService(typeof(IEditorSelection)) is IEditorSelection selection ? [.. selection.SelectedElements] : [];

    internal LibraryAddTarget FindAddTarget(LibraryEntryViewModel entry) => entry.Kind switch
    {
        LibraryKind.Elements => CanBeElement(entry) && EditorContext?.GetService<Scene>() is not null
            ? new(true, Strings.Library_AddAtPlayhead)
            : new(false, Strings.Library_DragToUse),
        LibraryKind.Effects => FindEffectTarget(entry, Strings.Library_NoPicture),
        LibraryKind.Audio => FindEffectTarget(entry, Strings.Library_NoSound),
        LibraryKind.Transitions => FindTransitionTarget(),
        LibraryKind.Easings => FindSelectedKeyFrames() is not null
            ? new(true, Strings.Library_ApplyToKeyFrames)
            : new(false, Strings.Library_SelectKeyFrame),
        _ => new(false, Strings.Library_DragToUse),
    };

    // Returns whether it was added.
    internal async Task<bool> AddAsync(LibraryEntryViewModel entry)
    {
        if (!FindAddTarget(entry).CanAdd || EditorContext is not { } editorContext)
            return false;

        string? libraryItemId = entry.Item.LibraryItemId;
        switch (entry.Kind)
        {
            case LibraryKind.Elements:
                (MediaTime start, int layer) = PlayheadPlacement.Find(editorContext, editorContext.GetRequiredService<Scene>());
                if (!await ElementAdding.AddAndSelectAsync(editorContext, PlayheadPlacement.SkipLockedLayers(LibraryElementDescription.Create(
                        _libraryService, libraryItemId, entry.Type, start, s_defaultElementLength, layer)), editsText: true))
                {
                    return false;
                }

                break;

            case LibraryKind.Effects or LibraryKind.Audio:
                if (!ElementEffectEdits.Add(
                        SelectedElements, entry.Format, entry.Type, libraryItemId, _libraryService,
                        editorContext.GetRequiredService<HistoryManager>()))
                {
                    return false;
                }

                break;

            case LibraryKind.Transitions:
                Element element = SelectedElements[0];
                editorContext.GetRequiredService<IElementAttributeService>().ApplyTransition(
                    element, FindNearerEdge(element), entry.Type, libraryItemId);
                break;

            case LibraryKind.Easings:
                FindSelectedKeyFrames()!.SetEasingOfSelection(
                    () => (Animation.Easings.Easing)LibraryItemFactory.CreateInstance(_libraryService, libraryItemId, entry.Type));
                break;
        }

        UsageTelemetry.Current?.Record("tool.command", "Library", "Add." + Kinds[(int)entry.Kind].Id);
        return true;
    }

    // Marks in the graph editor what an easing under the pointer would change, until it is no longer shown.
    internal void OfferEasing(LibraryEntryViewModel entry, bool isOffered)
    {
        // The pointer can be on the next one already.
        if (!isOffered && !ReferenceEquals(_offered.Entry, entry)) return;

        GraphEditorViewModel? graph = isOffered ? FindGraph() : null;
        if (!ReferenceEquals(graph, _offered.Graph) && _offered.Graph is { IsDisposed: false } last) last.IsEasingOffered.Value = false;
        graph?.IsEasingOffered.Value = true;
        _offered = (isOffered ? entry : null, graph);
    }

    internal bool CanFindExtensions => _editor?.GetService(typeof(IExtensionFinder)) is IExtensionFinder;

    // Looks on the store for what the library does not have.
    internal void FindExtensions()
        => (_editor?.GetService(typeof(IExtensionFinder)) as IExtensionFinder)?.Find(SearchText.Value?.Trim() ?? string.Empty);

    private static bool CanBeElement(LibraryEntryViewModel entry)
        => entry.Item.Data is SingleTypeLibraryItem { Format: KnownLibraryItemFormats.EngineObject }
            || (entry.Item.Data is MultipleTypeLibraryItem multiple && multiple.Types.ContainsKey(KnownLibraryItemFormats.EngineObject));

    private LibraryAddTarget FindEffectTarget(LibraryEntryViewModel entry, string missing)
    {
        IReadOnlyList<Element> selected = SelectedElements;
        if (selected.Count == 0)
            return new(false, Strings.Library_SelectElement);

        Element[] suitable = [.. selected.Where(element => ElementEffectEdits.FindTarget(element, entry.Format) != null)];
        if (suitable.Length == 0)
            return new(false, Format(missing, selected[0]));

        Element[] editable = [.. suitable.Where(element => ElementEditability.IsEditable(element))];
        if (editable.Length == 0)
            return new(false, Format(Strings.Library_Locked, suitable[0]));

        Element[] targets = [.. editable.Where(element => !ElementEffectEdits.IsComputed(element, entry.Format))];
        return targets switch
        {
            [] => new(false, MessageStrings.ExpressionIsSet),
            [Element only] => new(true, Format(Strings.Library_ApplyTo, only)),
            _ => new(true, string.Format(CultureInfo.CurrentCulture, Strings.Library_ApplyToSelection, targets.Length)),
        };
    }

    private LibraryAddTarget FindTransitionTarget()
    {
        IReadOnlyList<Element> selected = SelectedElements;
        if (selected is not [Element element])
            return new(false, selected.Count == 0 ? Strings.Library_SelectElement : Strings.Library_SelectOneElement);
        if (!ElementEditability.IsEditable(element))
            return new(false, Format(Strings.Library_Locked, element));

        ElementEdge edge = FindNearerEdge(element);
        if (ElementTransitionEdits.IsDecidedAcrossLock(element, edge))
            return new(false, Format(Strings.Library_Locked, ElementTransitionEdits.FindPartner(element, edge)!));

        return new(true, Format(edge == ElementEdge.Start ? Strings.Library_ApplyToStart : Strings.Library_ApplyToEnd, element));
    }

    private ElementEdge FindNearerEdge(Element element)
    {
        MediaTime time = (_editor?.GetService(typeof(IEditorClock)) as IEditorClock)?.CurrentTime.Value ?? MediaTime.Zero;
        return Math.Abs((time - element.Start.Value).Flicks) <= Math.Abs((element.Range.End - time).Flicks)
            ? ElementEdge.Start
            : ElementEdge.End;
    }

    private GraphEditorViewModel? FindGraph() => EditorContext?.FindToolTab<GraphEditorTabViewModel>()?.SelectedAnimation.Value;

    private GraphEditorViewModel? FindSelectedKeyFrames()
        => FindGraph() is { } graph && graph.CanSetEasingOfSelection() ? graph : null;

    private static string Format(string format, Element element)
        => string.Format(CultureInfo.CurrentCulture, format, ElementKind.GetLabel(element));
}
