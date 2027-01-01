using System.ComponentModel;
using Avalonia.Input;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics.Effects;
using Beutl.PropertyAdapters;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

public sealed class FilterEffectEditorViewModel : GroupableEditorViewModel<FilterEffect, FilterEffectGroup, FallbackFilterEffect>, IPresenterEditorViewModel
{
    private readonly ReactivePropertySlim<IEditorSelection?> _selection = new();
    private readonly ReactivePropertySlim<IEffectComparisonSelection?> _comparisonSelection = new();

    public FilterEffectEditorViewModel(IPropertyAdapter<FilterEffect?> property)
        : base(property)
    {
        _selection.DisposeWith(Disposables);
        _comparisonSelection.DisposeWith(Disposables);
        CanSelectEffect = Value.CombineLatest(_selection, (value, selection) => value is IEditingHandleProvider && selection != null)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);
        CanCompareEffect = _comparisonSelection
            .Select(selection => selection?.IsSelectingEffectForComparison ?? Observable.Return(false))
            .Switch()
            .CombineLatest(Value, (selecting, value) => selecting && value is not null
                && _comparisonSelection.Value?.CanCompareEffect(value) == true)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);

        FilterName = Value.Select(v =>
            {
                if (v != null)
                {
                    Type type = v.GetType();
                    return TypeDisplayHelpers.GetLocalizedName(type);
                }
                else
                {
                    return "Null";
                }
            })
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);

        (IsPresenter, CurrentTargetName) = PresenterEditorHelper.ObservePresenter<FilterEffect>(Value, Disposables);

        InactiveReason = Value.Select(ObserveInactiveReason)
            .Switch()
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);
    }

    protected override DataFormat<string>? PasteFormat => BeutlDataFormats.FilterEffect;

    public override string LibraryFormat => KnownLibraryItemFormats.FilterEffect;

    public override bool ShowsThumbnails => true;

    public override Func<IReadOnlyList<TargetObjectInfo>>? FindTargets => GetAvailableTargets;

    public ReadOnlyReactivePropertySlim<string?> FilterName { get; }

    public ReadOnlyReactivePropertySlim<bool> IsPresenter { get; }

    public ReadOnlyReactivePropertySlim<string?> CurrentTargetName { get; }

    // Whether the effect has editing handles, which the preview shows while it is selected, and can be selected here.
    public ReadOnlyReactivePropertySlim<bool> CanSelectEffect { get; }

    internal ReadOnlyReactivePropertySlim<bool> CanCompareEffect { get; }

    // Why the effect does nothing where it is placed, or null; the editor marks it with this.
    public ReadOnlyReactivePropertySlim<string?> InactiveReason { get; }

    void ITargetPickerViewModel.SetTarget(CoreObject? target) => SetTarget(target as FilterEffect);

    public override void Accept(IPropertyEditorContextVisitor visitor)
    {
        base.Accept(visitor);
        // The copy that stands for several elements is in no scene, so selecting its effect would select nothing shown.
        _selection.Value = EditsSeveralElements ? null : this.GetService<IEditorSelection>();
        _comparisonSelection.Value = EditsSeveralElements ? null : this.GetService<IEffectComparisonSelection>();
    }

    internal void ChooseComparisonEffect()
    {
        if (!IsDisposed && Value.Value is { } effect)
            _comparisonSelection.Value?.TryChooseComparisonEffect(effect);
    }

    public void SelectEffect()
    {
        if (!IsDisposed && CanSelectEffect.Value)
        {
            _selection.Value?.Select(Value.Value);
        }
    }

    public override void AddTarget(CoreObject target)
    {
        if (!IsElementEditable || target is not FilterEffect effect) return;
        var presenter = new FilterEffectPresenter();
        PresenterEditorHelper.AssignTarget(presenter, effect);
        AddItem(presenter);
    }

    protected override IListProperty<FilterEffect> ChildrenOf(FilterEffectGroup group) => group.Children;

    // Each selected element decides for itself: the shown one can be a shape where another is a text, and the setting can have
    // keyframes in one of them.
    protected override void OnItemAdded(FilterEffect item)
    {
        if (Mirror is not { } mirror)
        {
            TextSplitting.TurnOnFor(item);
            return;
        }

        mirror.RunAlone(() => TextSplitting.TurnOnFor(item));
        foreach (FilterEffect other in mirror.FindOthers(item).OfType<FilterEffect>())
            TextSplitting.TurnOnFor(other);
    }

    // Read again when the effect or one around it is reparented: a property notifies its value before reparenting it.
    private static IObservable<string?> ObserveInactiveReason(FilterEffect? effect)
    {
        if (effect is not { EvaluatesInput: true }) return Observable.Return<string?>(null);

        return Observable.Create<string?>(observer =>
        {
            var watched = new List<FilterEffect>();
            void Watch()
            {
                foreach (FilterEffect item in watched) item.PropertyChanged -= OnPropertyChanged;
                watched.Clear();
                for (IHierarchical? item = effect; item is FilterEffect current; item = current.HierarchicalParent)
                {
                    current.PropertyChanged += OnPropertyChanged;
                    watched.Add(current);
                }

                observer.OnNext(GetInactiveReason(effect));
            }

            void OnPropertyChanged(object? sender, PropertyChangedEventArgs e)
            {
                if (e.PropertyName == nameof(Hierarchical.HierarchicalParent)) Watch();
            }

            Watch();
            return Disposable.Create(() =>
            {
                foreach (FilterEffect item in watched) item.PropertyChanged -= OnPropertyChanged;
            });
        });
    }

    private static string? GetInactiveReason(FilterEffect effect)
    {
        for (IHierarchical? parent = effect.HierarchicalParent; parent is FilterEffect container; parent = container.HierarchicalParent)
        {
            if (!container.NestedEffectsCanEvaluateInput)
            {
                return string.Format(
                    MessageStrings.EffectDoesNothingInside, TypeDisplayHelpers.GetLocalizedName(container.GetType()));
            }
        }

        return null;
    }
}
