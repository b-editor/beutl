using System.Collections.Immutable;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.PropertyEditors;
using Beutl.Media;
using Beutl.PropertyAdapters;
using Reactive.Bindings;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// An editor among the fields of the element panel that has nothing to show at times.
internal interface IOptionalEditor
{
    IReadOnlyReactiveProperty<bool> HasContent { get; }
}

// The axes of a variable font but its weight, a number each. All that the font has are there, at the places it starts from; one
// that is not set yet joins the text's with the first edit, so that showing a text does not change it.
internal sealed class FontAxesEditorViewModel : PropertyEditorViewModel<ICoreList<FontVariation>>, INestedFieldsEditorViewModel, IOptionalEditor
{
    // The axes that fonts share. A font can have many more of its own.
    private static readonly string[] s_commonAxes = ["wdth", "slnt", "ital", "opsz"];

    private readonly SerialDisposable _font = new();
    private readonly Dictionary<string, Slot> _slots = [];
    private readonly ReactivePropertySlim<bool> _hasContent = new();
    private ImmutableArray<FontAxis> _axes = [];

    public FontAxesEditorViewModel(IPropertyAdapter<ICoreList<FontVariation>> property) : base(property)
    {
        List.Edited += OnEdited;
    }

    public CoreList<IPropertyEditorContext> Fields { get; } = [];

    // The axes that are the font's own, when there are others to show.
    public CoreList<IPropertyEditorContext> OtherFields { get; } = [];

    public ReactivePropertySlim<bool> ShowsOthers { get; } = new();

    public ReactivePropertySlim<bool> IsOthersExpanded { get; } = new();

    public IReadOnlyReactiveProperty<bool> HasContent => _hasContent;

    private IListProperty<FontVariation> List => (IListProperty<FontVariation>)PropertyAdapter.GetEngineProperty()!;

    public IPropertyEditorContext? Find(CoreObject target, string? propertyName)
    {
        Slot? slot = _slots.Values.FirstOrDefault(slot => ReferenceEquals(slot.Target, target));
        if (slot is not null && OtherFields.Contains(slot.Editor)) IsOthersExpanded.Value = true;
        return slot?.Editor;
    }

    public override void Accept(IPropertyEditorContextVisitor visitor)
    {
        base.Accept(visitor);
        if (IsDisposed || visitor is not IServiceProvider) return;

        // The fields take their services from here.
        foreach (Slot slot in _slots.Values)
            slot.TakeServices();
        _font.Disposable = TextFont.Observe(this).Subscribe(font =>
        {
            _axes = font?.Axes ?? [];
            Update();
        });
    }

    protected override void Dispose(bool disposing)
    {
        _font.Dispose();
        List.Edited -= OnEdited;
        Fields.Clear();
        OtherFields.Clear();
        foreach (Slot slot in _slots.Values)
            slot.Dispose();
        _slots.Clear();
        base.Dispose(disposing);
        _hasContent.Dispose();
        ShowsOthers.Dispose();
        IsOthersExpanded.Dispose();
    }

    // Also raised for an edit of one of the axes.
    private void OnEdited(object? sender, EventArgs e) => Update();

    private void Update()
    {
        // The last one for an axis counts, as in the text. A font hides the axes that people are not to set, unless one is set.
        FontAxis[] axes =
        [
            .. _axes.Where(axis => axis.Tag != OpenTypeTag.Weight && axis.Maximum > axis.Minimum
                                   && (!axis.IsHidden || FindHeld(List, axis.Tag) is not null)),
        ];
        var replaced = new List<Slot>();
        foreach ((string tag, Slot slot) in _slots.ToArray())
        {
            if (axes.Contains(slot.Axis) && ReferenceEquals(slot.Target, slot.HeldOrWaiting(List))) continue;

            replaced.Add(slot);
            _slots.Remove(tag);
        }

        foreach (FontAxis axis in axes)
        {
            if (!_slots.ContainsKey(axis.Tag)) _slots.Add(axis.Tag, new Slot(this, axis));
        }

        IPropertyEditorContext[] common = [.. s_commonAxes.Where(_slots.ContainsKey).Select(tag => _slots[tag].Editor)];
        IPropertyEditorContext[] others = [.. axes.Select(axis => _slots[axis.Tag].Editor).Except(common)];
        // A few of the font's own need no heading of their own.
        bool foldsOthers = common.Length > 0 && others.Length > 2;
        Fields.Update(foldsOthers ? common : [.. common, .. others]);
        OtherFields.Update(foldsOthers ? others : []);
        ShowsOthers.Value = foldsOthers;
        _hasContent.Value = axes.Length > 0;

        // Once no field shows them any more.
        foreach (Slot slot in replaced)
            slot.Dispose();
    }

    private static FontVariation? FindHeld(IEnumerable<FontVariation> list, string tag)
        => list.LastOrDefault(item => item.Axis.Value == tag);

    // The field of one axis.
    private sealed class Slot
    {
        private readonly FontAxesEditorViewModel _owner;
        // The settings that texts lack, by the property each joins with the first edit: this text's, and those of the other
        // elements that are edited with it.
        private readonly Dictionary<IProperty, FontVariation> _waiting = new(ReferenceEqualityComparer.Instance);

        public Slot(FontAxesEditorViewModel owner, FontAxis axis)
        {
            _owner = owner;
            Axis = axis;
            Target = HeldOrWaiting(owner.List);
            var adapter = new FontAxisAdapter(
                (IAnimatablePropertyAdapter<float>)PropertyAdapterFactory.CreateAdapter(Target.Value, Target), axis);
            Editor = PropertyEditorResolver.CreateContext(
                adapter, [PropertyEditorExtension.Instance], PropertiesEditorViewModel.SurfaceOf(owner))!;
            TakeServices();
        }

        public FontAxis Axis { get; }

        public FontVariation Target { get; }

        public IPropertyEditorContext Editor { get; }

        public void TakeServices()
        {
            if (_owner.Mirror is not { } mirror)
                Editor.Accept(new ChildVisitor(_owner));
            else if (mirror.WithCounterparts(Target, _owner.List,
                         property => property is IListProperty<FontVariation> list ? HeldOrWaiting(list) : null) is { } own)
                Editor.Accept(new MirroredEditorServices(_owner, own));
        }

        public FontVariation HeldOrWaiting(IListProperty<FontVariation> list)
        {
            if (FindHeld(list, Axis.Tag) is { } held)
            {
                _waiting.Remove(list);
                return held;
            }

            if (_waiting.TryGetValue(list, out FontVariation? waiting)) return waiting;

            var item = new FontVariation(Axis.Tag, Axis.Default);
            item.Edited += Join;
            _waiting.Add(list, item);
            return item;

            void Join(object? sender, EventArgs e)
            {
                item.Edited -= Join;
                if (!_waiting.TryGetValue(list, out FontVariation? expected) || !ReferenceEquals(expected, item)) return;

                list.Add(item);
                _waiting.Remove(list);
            }
        }

        public void Dispose()
        {
            _waiting.Clear();
            Editor.Dispose();
        }
    }
}
