using System.Reactive.Disposables;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Graphics;
using Beutl.Graphics.Effects;

namespace Beutl.Editor.Components.CurvesProperties.ViewModels;

public sealed class CurvesPropertiesViewModel(IReadOnlyList<IPropertyAdapter> props) : TabbedEffectPropertiesViewModel(props)
{
    private readonly CompositeDisposable _disposables = [];

    public override PropertyEditorExtension Extension => CurvesPropertiesExtension.Instance;

    // The curves that change the picture, of any of the elements that are edited together, in the order of Properties.
    public CoreList<IPropertyEditorContext> Adjusted { get; } = [];

    public Curves? TryGetCurves() => Effect as Curves;

    private protected override void OnEditorsCreated()
    {
        foreach (CurveMapEditorViewModel editor in Properties.OfType<CurveMapEditorViewModel>())
        {
            var adapter = (IPropertyAdapter<CurveMap>)editor.PropertyAdapter;
            object? straight = adapter.GetDefaultValue();
            IObservable<bool> hasExpression = (adapter as IExpressionPropertyAdapter)?.ObserveExpression.Select(expression => expression is not null)
                ?? Observable.Return(false);
            adapter.GetObservable()
                .CombineLatest(hasExpression, editor.ValueDifference, (curve, bound, difference) => bound || difference is not null || !Equals(curve, straight))
                .DistinctUntilChanged()
                .Subscribe(isAdjusted => Show(editor, isAdjusted))
                .DisposeWith(_disposables);
        }
    }

    private void Show(CurveMapEditorViewModel editor, bool isAdjusted)
    {
        if (!isAdjusted)
        {
            Adjusted.Remove(editor);
            return;
        }

        int order = Properties.IndexOf(editor);
        Adjusted.Insert(Adjusted.Count(shown => Properties.IndexOf(shown) < order), editor);
    }

    public override void Dispose()
    {
        _disposables.Dispose();
        base.Dispose();
    }
}
