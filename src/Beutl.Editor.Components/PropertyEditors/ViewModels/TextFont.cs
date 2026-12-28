using System.Reactive;
using Beutl.Composition;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings.Extensions;
using TextBlock = Beutl.Graphics.Shapes.TextBlock;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// What the font of a text has to choose from, for the editors of the text's other settings.
internal static class TextFont
{
    // Emits now and whenever another font is chosen, or the fonts change. Null for a value that is not a text's own, such as one
    // of the scene that texts of any font can follow.
    public static IObservable<FontCapabilities?> Observe(PropertyEditorViewModel editor)
    {
        // The value of a keyframe belongs to the text as well.
        CoreObject? owner = editor.PropertyAdapter.GetEngineProperty()?.GetOwnerObject();
        if ((owner as IHierarchical)?.FindHierarchicalParent<TextBlock>(includeSelf: true) is not { } text
            || text.FindHierarchicalParent<SceneInput>() is not null
            || editor.GetService<FontManager>() is not { } fonts)
        {
            return Observable.ReturnThenNever<FontCapabilities?>(null);
        }

        return ObserveChanges(text.FontFamily)
            .Merge(ObserveChanges(text.FontStyle))
            .Merge(ObserveChanges(text.FontWeight))
            .Merge(ObserveFonts(fonts))
            .CombineLatest(editor.CurrentTime, (_, time) => fonts.GetCapabilities(Resolve(text, fonts, time)))
            .DistinctUntilChanged();
    }

    // A linked property raises nothing when the one it follows is edited.
    private static IObservable<Unit> ObserveChanges(IProperty property)
        => PropertyLinks.ObserveEdited(property)
            .Select(edited => AnimationOperations.ObserveChanges(edited ?? property))
            .Switch();

    private static Typeface Resolve(TextBlock text, FontManager fonts, MediaTime time)
    {
        var context = new EvaluationContext(time);
        return new Typeface(
            text.FontFamily.Evaluate(context) ?? fonts.DefaultTypeface.FontFamily,
            text.FontStyle.Evaluate(context),
            text.FontWeight.Evaluate(context));
    }

    // The files are watched on another thread.
    private static IObservable<Unit> ObserveFonts(FontManager fonts)
        => Observable.FromEventPattern(h => fonts.Changed += h, h => fonts.Changed -= h)
            .ObserveOnUIDispatcher()
            .Select(_ => Unit.Default);
}
