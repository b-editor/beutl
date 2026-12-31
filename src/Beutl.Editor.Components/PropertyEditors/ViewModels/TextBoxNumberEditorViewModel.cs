using System.Numerics;
using Beutl.Composition;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.PropertyAdapters;
using Reactive.Bindings;
using TextBlock = Beutl.Graphics.Shapes.TextBlock;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// A number of the box of a text, which has a field only while the wrapping of the text uses it. Several texts that are wrapped in
// different ways have none.
internal sealed class TextBoxNumberEditorViewModel<T>(IPropertyAdapter<T> property) : NumberEditorViewModel<T>(property), IOptionalEditor
    where T : struct, INumber<T>
{
    private readonly SerialDisposable _use = new();
    private readonly SerialDisposable _wrapping = new();
    private readonly ReactivePropertySlim<bool> _hasContent = new();

    public IReadOnlyReactiveProperty<bool> HasContent => _hasContent;

    public override void Accept(IPropertyEditorContextVisitor visitor)
    {
        base.Accept(visitor);
        if (IsDisposed || visitor is not IServiceProvider) return;

        IProperty number = PropertyAdapter.GetEngineProperty()!;
        var text = (TextBlock)number.GetOwnerObject()!;
        _use.Disposable = AnimationOperations.ObserveShownChanges(text.Wrapping)
            .Merge(AnimationOperations.ObserveShownChanges(text.WritingMode))
            .CombineLatest(
                CurrentTime, ObserveIsShared(text, visitor),
                (_, time, shared) => shared && (IsWired(text) || TextBoxes.IsUsed(text, number, new CompositionContext(time))))
            .Subscribe(used => _hasContent.Value = used);
    }

    // What a wire brings is known once the graph has run, which raises nothing.
    private static bool IsWired(TextBlock text)
        => text.Wrapping.Expression is INodePortExpression || text.WritingMode.Expression is INodePortExpression;

    private IObservable<bool> ObserveIsShared(TextBlock text, IPropertyEditorContextVisitor visitor)
    {
        if (!EditsSeveralElements) return Observable.ReturnThenNever(true);

        // An editor compares its property with those of the other texts.
        var wrapping = new TextWrappingEditorViewModel((IPropertyAdapter<TextWrapping>)PropertyAdapterFactory.CreateAdapter(text.Wrapping, text));
        _wrapping.Disposable = wrapping;
        wrapping.Accept(visitor);
        return wrapping.ValueDifference.Select(difference => difference is null);
    }

    protected override void Dispose(bool disposing)
    {
        _use.Dispose();
        _wrapping.Dispose();
        base.Dispose(disposing);
        _hasContent.Dispose();
    }
}
