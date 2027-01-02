using System.Reactive;
using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Api.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.SubjectFraming;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Graphics.Transformation;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.ElementPropertyTab.ViewModels;

// Where an object is: its transforms, in the order of its list, and how it is aligned. The first enabled transform of each kind
// has fields, as the handles on the preview take them, and every other one, such as a second movement or a group, has a row.
internal sealed class PlacementSectionViewModel : PropertySectionViewModel
{
    private readonly IProperty<Transform?> _property;
    private readonly ExtensionProvider _extensionProvider;
    private readonly Slot<TranslateTransform> _translate;
    private readonly Slot<ScaleTransform> _scale;
    private readonly Slot<RotationTransform> _rotation;
    private readonly Slot<SkewTransform> _skew;
    private readonly Slot<Rotation3DTransform> _rotation3D;
    private readonly Slot[] _slots;
    private readonly FrameFitEditorViewModel? _fit;
    private readonly IPropertyEditorContext[] _others;
    private readonly IDisposable _shownTransform;
    private readonly IDisposable _shownRows;
    // The transform that an expression, such as a link, gives the object in place of its own.
    private Transform? _followed;
    private bool _scalesSeparately;

    public PlacementSectionViewModel(string? title, TransformEditorViewModel transform, IEnumerable<IPropertyEditorContext> others)
        : base(title)
    {
        Transform = transform;
        _property = (IProperty<Transform?>)transform.PropertyAdapter.GetEngineProperty()!;
        _extensionProvider = transform.GetRequiredService<ExtensionProvider>();
        _translate = new(this);
        _scale = new(this);
        _rotation = new(this);
        _skew = new(this, isOptional: true);
        _rotation3D = new(this, isOptional: true);
        _slots = [_translate, _rotation, _scale, _skew, _rotation3D];
        CanEditFields = transform.HasExpression
            .CombineLatest(transform.CanEditProperty, (hasExpression, canEdit) => !hasExpression || canEdit)
            .ToReadOnlyReactivePropertySlim();

        List<IPropertyEditorContext> rest = [.. others];
        AlignmentX = Take<AlignmentXEditorViewModel>(rest);
        AlignmentY = Take<AlignmentYEditorViewModel>(rest);
        Origin = Take<RelativePointEditorViewModel>(rest);
        _fit = Take<FrameFitEditorViewModel>(rest);
        _others = [.. rest];
        // Whatever is sized by the frame can leave a part of itself outside.
        if (_fit is not null && _property.GetOwnerObject() is Drawable drawable) FitSubject = FitSubjectViewModel.Create(drawable, transform);

        transform.PlacementStateRead = () =>
        {
            foreach (Slot slot in _slots) slot.ReadState();
        };
        transform.PlacementStateWriting = () =>
        {
            foreach (Slot slot in _slots) slot.WriteState();
        };

        Update();
        _property.Edited += OnEdited;
        _shownTransform = transform.Value.CombineLatest(transform.HasExpression, (_, _) => 0).Skip(1).Subscribe(_ => Update());
        // The rows follow the list on their own, before or after the edit of it arrives here.
        _shownRows = transform.Group
            .Select(group => group?.Items.CollectionChangedAsObservable().Select(_ => Unit.Default).StartWith(Unit.Default) ?? Observable.Return(Unit.Default))
            .Switch()
            .Skip(1)
            .Subscribe(_ => UpdateItems());
    }

    public TransformEditorViewModel Transform { get; }

    // What the section shows, from top to bottom: fields, rows, and the section itself in the place of its icons.
    public CoreList<object> Items { get; } = [];

    // The fields among them.
    public IReadOnlyList<IPropertyEditorContext> Fields { get; private set; } = [];

    // The transforms in the order they are shown in, which is that of the list. Only a rotation and a scale that follow each other
    // change places in the row that they share: the usual order then has the scale on the left, and the other one the rotation,
    // so that the two can be told apart.
    public IReadOnlyList<PlacementUnit> Units { get; private set; } = [];

    // The first fields of the transforms, which start a row.
    public ReactivePropertySlim<IReadOnlyCollection<object>> RowStarts { get; } = new([]);

    public AlignmentXEditorViewModel? AlignmentX { get; }

    public AlignmentYEditorViewModel? AlignmentY { get; }

    public RelativePointEditorViewModel? Origin { get; }

    // Null for what does not show people, or not as large as the frame has it.
    public FitSubjectViewModel? FitSubject { get; }

    // Whether this object leaves the fields to their own state: once it is locked, it does not place the one it follows either.
    public IReadOnlyReactiveProperty<bool> CanEditFields { get; }

    public ReactivePropertySlim<bool> IsFlippedHorizontally { get; } = new();

    public ReactivePropertySlim<bool> IsFlippedVertically { get; } = new();

    public bool CanEditTransforms => CanEditFields.Value && Transform.CanEditProperty.Value && !FollowsLocked;

    // Transforms that belong to another element are locked with that one, which their list does not know.
    private bool FollowsLocked => _followed is not null && !ElementEditability.IsEditable(_followed.FindHierarchicalParent<Element>());

    public bool CanReorder => CanEditTransforms && Units.Count(unit => unit.Transform is not null) > 1;

    public override IPropertyEditorContext? Find(CoreObject target, string? propertyName)
    {
        // The transform as a whole, as after an agent has replaced it. The fit before it is a property of its own.
        if (propertyName == _property.Name && ReferenceEquals(target, _property.GetOwnerObject()))
            return Fields.FirstOrDefault(field => !ReferenceEquals(field, _fit));

        // A side of the scale that is set apart, as by whoever asks for it, shows its field from now on.
        if (ReferenceEquals(target, _scale.Target) && propertyName is nameof(ScaleTransform.ScaleX) or nameof(ScaleTransform.ScaleY))
            ScaleSeparately();

        return EngineObjectPropertyViewModel.FindEditor([.. Fields, AlignmentX, AlignmentY, Origin], target, propertyName)
            ?? _slots.FirstOrDefault(slot => slot.HasFields && ReferenceEquals(slot.Transform, target))?.Editors[0]
            ?? (Units.Any(unit => !unit.HasFields) ? Transform.FindRow(target, propertyName) : null);
    }

    // Shows the fields of the width's and the height's own scale, which multiply the one they share.
    public void ScaleSeparately()
    {
        _scalesSeparately = true;
        UpdateItems();
    }

    // Lets the fields take their services again, once those of the transform's editor come from elsewhere.
    public void TakeServices()
    {
        foreach (Slot slot in _slots)
            slot.TakeServices();
    }

    // Puts a transform of the list before the unit that is at index now, or behind all of them.
    public void Move(Transform transform, int index)
    {
        PlacementUnit[] units = [.. Units];
        int from = Array.FindIndex(units, unit => ReferenceEquals(unit.Transform, transform));
        if (!CanReorder || from < 0 || index == from || index == from + 1) return;

        List<Transform> order = [.. Listed(Value)];
        int oldIndex = order.IndexOf(transform);
        PlacementUnit? above = units.ElementAtOrDefault(index - 1);
        PlacementUnit? below = units.ElementAtOrDefault(index);
        int neighbor = index > from ? from + 1 : from - 1;
        (int, int)[] moves;
        if (neighbor == (index > from ? index - 1 : index) && AreListedInOneRow(units[from], units[neighbor]))
        {
            // To the other side of the one in the same row.
            moves = [(oldIndex, order.IndexOf(units[neighbor].Transform!))];
        }
        else if (above is not null && below is not null && AreListedInOneRow(above, below))
        {
            // Between the two of a row, which then apply in the order in which they look to.
            order.Remove(transform);
            int first = Math.Min(order.IndexOf(above.Transform!), order.IndexOf(below.Transform!));
            moves = [(oldIndex, order.Count), (first, first + 1), (order.Count, first + 1)];
        }
        else
        {
            moves = [(oldIndex, units.Take(index).Count(unit => unit.Transform is { } other && !ReferenceEquals(other, transform)))];
        }

        // The list's editor moves them, and only a list that is open has one.
        Transform.MakeRows();
        Transform.Group.Value?.MoveItems(moves);

        bool AreListedInOneRow(PlacementUnit one, PlacementUnit other)
            => one.Transform is not null && other.Transform is not null && SharesRow(one, other);
    }

    // What the row of a transform has buttons for.
    public void TurnOff(Transform transform)
    {
        Transform.MakeRows();
        object? row = FindRow(transform);
        if ((row is ListItemEditorViewModel<Transform> item ? item.Context : row) is TransformEditorViewModel editor)
            editor.IsEnabled.Value = false;
    }

    public void Delete(Transform transform)
    {
        Transform.MakeRows();
        if (FindRow(transform) is ListItemEditorViewModel<Transform> row) Delete(row);
        else Transform.SetNull();
    }

    public void Delete(ListItemEditorViewModel<Transform> row)
    {
        if (!FollowsLocked) row.OnDeleteRequested();
    }

    public void FlipHorizontally() => Flip(_scale.Find(_scale.Target?.ScaleX), 0);

    public void FlipVertically() => Flip(_scale.Find(_scale.Target?.ScaleY), 1);

    public override void Dispose()
    {
        Transform.PlacementStateWriting?.Invoke();
        Transform.PlacementStateRead = Transform.PlacementStateWriting = null;
        _property.Edited -= OnEdited;
        _shownTransform.Dispose();
        _shownRows.Dispose();
        FitSubject?.Dispose();
        Follow(null);
        Items.Clear();
        foreach (Slot slot in _slots)
            slot.Dispose();
        CanEditFields.Dispose();
        IsFlippedHorizontally.Dispose();
        IsFlippedVertically.Dispose();
        RowStarts.Dispose();
    }

    private static T? Take<T>(List<IPropertyEditorContext> contexts)
        where T : class, IPropertyEditorContext
    {
        T? taken = contexts.OfType<T>().FirstOrDefault();
        if (taken is not null) contexts.Remove(taken);
        return taken;
    }

    // Raised for an edit anywhere in the transform, so also when one is added, moved, removed or turned off.
    private void OnEdited(object? sender, EventArgs e) => Update();

    // Its edits, as they do not go on to the property.
    private void Follow(Transform? transform)
    {
        if (ReferenceEquals(_followed, transform)) return;

        if (_followed is not null) _followed.Edited -= OnEdited;
        _followed = transform;
        if (transform is not null) transform.Edited += OnEdited;
    }

    // The object is placed by what an expression gives, so that is what the fields show and edit.
    private Transform? Value => Transform.HasExpression.Value ? Transform.Value.Value : _property.Value;

    private static IReadOnlyList<Transform> Listed(Transform? value) => value switch
    {
        TransformGroup group => group.Children,
        { } single => [single],
        null => [],
    };

    private static T? FindFirst<T>(Transform? value)
        where T : Transform
        => Listed(value).OfType<T>().FirstOrDefault(transform => transform.IsEnabled.Value);

    private void Update()
    {
        Transform? value = Value;
        Follow(Transform.HasExpression.Value ? value : null);
        _translate.Follow(FindFirst<TranslateTransform>(value));
        if (_scale.Follow(FindFirst<ScaleTransform>(value)))
        {
            _scalesSeparately = false;
            if (_scale.Find(_scale.Target?.Scale) is { } editor)
            {
                editor.HostCommand = new PropertyEditorHostCommand(
                    Strings.PropertyPanel_ScaleSeparately, ScaleSeparately, () => !_scalesSeparately);
            }
        }

        _rotation.Follow(FindFirst<RotationTransform>(value));
        _skew.Follow(FindFirst<SkewTransform>(value));
        _rotation3D.Follow(FindFirst<Rotation3DTransform>(value));

        // Once shown they stay, so that a field does not vanish while its value passes the default.
        _scalesSeparately |= _scale.Target is { } shown && (IsOwnScale(shown.ScaleX) || IsOwnScale(shown.ScaleY));
        if (Listed(value).Any(transform => FindSlot(transform) is null)) Transform.MakeRows();
        UpdateItems();

        IsFlippedHorizontally.Value = IsNegative(_scale.Target?.ScaleX);
        IsFlippedVertically.Value = IsNegative(_scale.Target?.ScaleY);
    }

    private void UpdateItems()
    {
        PlacementUnit[] units = [.. CreateUnits()];
        IEnumerable<IPropertyEditorContext> fit = _fit is null ? [] : [_fit];
        int fields = Array.FindLastIndex(units, unit => unit.HasFields) + 1;
        Units = units;
        object[] items =
        [
            // What the transforms start from.
            .. fit,
            .. units.Take(fields).SelectMany(unit => unit.Items),
            .. _others,
            this,
            .. units.Skip(fields).SelectMany(unit => unit.Items),
        ];
        Fields = [.. items.OfType<IPropertyEditorContext>().Where(item => !ReferenceEquals(item, Transform))];
        object[] starts =
        [
            .. units.Where((unit, i) => unit.HasFields && (i == 0 || !SharesRow(units[i - 1], unit))).Select(unit => unit.Items[0]),
            .. _others.Take(1),
        ];
        // An edit of a value, as in each step of a drag, changes nothing here, and a new collection lays the fields out again.
        if (!starts.SequenceEqual(RowStarts.Value)) RowStarts.Value = starts;
        Items.Update(items);

        foreach (Slot slot in _slots)
            slot.DisposeReplaced();
    }

    private IEnumerable<PlacementUnit> CreateUnits()
    {
        IReadOnlyList<Transform> listed = Listed(Value);
        // One that joins with the first edit is shown where it will then be.
        List<Transform> order = [.. listed];
        foreach (Slot slot in _slots)
        {
            if (slot is { HasFields: true, Transform: { } target } && !listed.Contains(target))
                order.Insert(CanonicalTransformLayout.GetInsertionIndex(order, target), target);
        }

        for (int i = 0; i < order.Count; i++)
        {
            if (i + 1 < order.Count && FindSlot(order[i]) is { } first && FindSlot(order[i + 1]) is { } second && SharesRow(first, second))
            {
                yield return Create(order[i + 1], second);
                yield return Create(order[i], first);
                i++;
            }
            else if (FindSlot(order[i]) is { } slot)
            {
                yield return Create(order[i], slot);
            }
            else if (FindRow(order[i]) is { } row)
            {
                yield return new PlacementUnit(order[i], [row], HasFields: false);
            }
        }

        PlacementUnit Create(Transform transform, Slot slot)
            => new(listed.Contains(transform) ? transform : null,
                [.. slot.Editors.Where(editor => slot != _scale || _scalesSeparately || ReferenceEquals(editor, _scale.Find(_scale.Target?.Scale)))],
                HasFields: true);
    }

    private Slot? FindSlot(Transform transform) => _slots.FirstOrDefault(slot => slot.HasFields && ReferenceEquals(slot.Transform, transform));

    // The row of a transform of the list, or the editor of the one that the object holds itself, as older projects have it. One
    // that takes the place of another keeps its row, which hears of it only after this.
    private object? FindRow(Transform transform)
    {
        if (Value is not TransformGroup group) return Transform;
        if (Transform.Group.Value?.Items is not { } rows) return null;

        return rows.FirstOrDefault(row => ReferenceEquals(row.ItemAccessor.GetValue(), transform))
            ?? (rows.Count == group.Children.Count ? rows[group.Children.IndexOf(transform)] : null);
    }

    private bool SharesRow(Slot first, Slot second) => (first == _rotation && second == _scale) || (first == _scale && second == _rotation);

    // For two that are shown one after the other.
    private bool SharesRow(PlacementUnit first, PlacementUnit second)
        => first.HasFields && second.HasFields && SlotOf(first) is { } one && SlotOf(second) is { } other && SharesRow(one, other);

    private Slot? SlotOf(PlacementUnit unit) => _slots.FirstOrDefault(slot => slot.HasFields && ReferenceEquals(slot.Editors[0], unit.Items[0]));

    private static bool IsOwnScale(IExpressionProperty<float> property)
        => property.HasExpression || property.GetPropertyAnimation() is not null || MathF.Abs(property.Value) != 100;

    private static bool IsNegative(IExpressionProperty<float>? property)
        => property?.GetPropertyAnimation() is KeyFrameAnimation<float> { KeyFrames: [KeyFrame<float> key, ..] }
            ? key.Value.Value < 0
            : property?.Value < 0;

    private static void Flip(PropertyEditorViewModel? editor, int componentIndex)
    {
        if (editor is not { IsDisposed: false }
            || editor.Mirrors((other, _) => Flip(other, componentIndex))
            || !editor.CanEdit.Value)
        {
            return;
        }

        PropertyEditorViewModel<float>? scale = editor switch
        {
            PropertyEditorViewModel<float> single => single,
            CombinedEditorViewModel<float, Graphics.Point, (float, float)> combined => combined.Components[componentIndex],
            _ => null,
        };
        // One axis of a pair can follow another property while the pair's own editor hides that.
        if (scale is null || !scale.CanEdit.Value) return;

        // A scale that moves is flipped all the way.
        if (scale.GetAnimation() is { KeyFrames.Count: > 0 } animation)
        {
            foreach (KeyFrame<float> key in animation.KeyFrames.OfType<KeyFrame<float>>())
                key.Value.Value = -key.Value.Value;
        }
        else
        {
            scale.PropertyAdapter.SetValue(-scale.PropertyAdapter.GetValue());
        }

        editor.Commit();
    }

    // One of the transforms the fields edit, and the editors of its properties.
    private abstract class Slot : IDisposable
    {
        public abstract Transform? Transform { get; }

        public IReadOnlyList<IPropertyEditorContext> Editors { get; protected set; } = [];

        // An optional one has none while the object has no such transform.
        public bool HasFields => Editors.Count > 0;

        public abstract void TakeServices();

        public abstract void ReadState();

        public abstract void WriteState();

        public abstract void DisposeReplaced();

        public abstract void Dispose();
    }

    // An optional one is there only while the object has such a transform.
    private sealed class Slot<T>(PlacementSectionViewModel section, bool isOptional = false) : Slot
        where T : Transform, new()
    {
        private readonly List<IPropertyEditorContext> _replaced = [];
        // The transforms that objects lack, by the property each joins with the first edit: this object's, and those of the
        // objects of other elements that are edited with it.
        private readonly Dictionary<IProperty, T> _waiting = new(ReferenceEqualityComparer.Instance);

        public T? Target { get; private set; }

        public override Transform? Transform => Target;

        // Edits target from now on, and says whether that is another transform than before.
        public bool Follow(T? target)
        {
            // Of a transform that belongs elsewhere only what is there is shown.
            if (!section.Transform.HasExpression.Value && !isOptional) target = HeldOrWaiting(section._property, target);
            if (ReferenceEquals(Target, target)) return false;

            WriteState();
            _replaced.AddRange(Editors);
            Target = target;
            Editors = target is not null && ServicesFor(target) is { } services ? CreateEditors(target, services) : [];
            ReadState();
            return true;
        }

        public PropertyEditorViewModel? Find(IProperty? property)
            => property is null
                ? null
                : Editors.OfType<PropertyEditorViewModel>().FirstOrDefault(editor => editor.EngineProperties.Contains(property));

        // What the user chose for the pairs among the fields, by the name of the first property.
        public override void ReadState()
        {
            if (section.Transform.FindPlacementState(typeof(T).Name) is not { } state) return;

            foreach (PropertyEditorViewModel pair in Pairs())
            {
                if (state[pair.EngineProperties[0].Name] is JsonObject saved) pair.ReadFromJson(saved);
            }
        }

        public override void WriteState()
        {
            if (!HasFields) return;

            var state = new JsonObject();
            foreach (PropertyEditorViewModel pair in Pairs())
            {
                var saved = new JsonObject();
                pair.WriteToJson(saved);
                if (saved.Count > 0) state[pair.EngineProperties[0].Name] = saved;
            }

            section.Transform.KeepPlacementState(typeof(T).Name, state);
        }

        private IEnumerable<PropertyEditorViewModel> Pairs()
            => Editors.OfType<PropertyEditorViewModel>().Where(editor => editor is { IsDisposed: false, EditedProperties.Count: > 1 });

        public override void TakeServices()
        {
            if (Target is null || ServicesFor(Target) is not { } services) return;

            foreach (IPropertyEditorContext editor in Editors)
                editor.Accept(services);
        }

        // Once no field shows them any more.
        public override void DisposeReplaced()
        {
            foreach (IPropertyEditorContext editor in _replaced)
                editor.Dispose();
            _replaced.Clear();
        }

        public override void Dispose()
        {
            _replaced.AddRange(Editors);
            Editors = [];
            DisposeReplaced();
            Target = null;
            _waiting.Clear();
        }

        // What an edit of the fields changes in the like property of another element.
        private T? FindCounterpart(IProperty property)
        {
            if (property is not IProperty<Transform?> transform || property is IExpressionProperty { HasExpression: true }) return null;

            T? held = FindFirst<T>(transform.Value);
            return isOptional ? held : HeldOrWaiting(transform, held);
        }

        // Objects of older projects can lack one of the transforms, and brushes and effects have none at first. The fields
        // then edit one that joins the object's with the first edit, so that showing an object does not change it.
        private T HeldOrWaiting(IProperty<Transform?> property, T? held)
        {
            if (held is not null)
            {
                _waiting.Remove(property);
                return held;
            }

            if (_waiting.TryGetValue(property, out T? waiting)) return waiting;

            var item = new T();
            item.Edited += Join;
            _waiting.Add(property, item);
            return item;

            void Join(object? sender, EventArgs e)
            {
                item.Edited -= Join;
                if (!_waiting.TryGetValue(property, out T? expected) || !ReferenceEquals(expected, item)) return;

                CanonicalTransformLayout.Insert(property, item);
                _waiting.Remove(property);
            }
        }

        // Null when one of the elements that are edited together has nothing that the fields could edit there.
        private IPropertyEditorContextVisitor? ServicesFor(T target)
        {
            // A transform that belongs to another element is locked with that one.
            if (section._followed is not null) return new LinkedEditorServices(section.Transform, target);
            if (section.Transform.Mirror is not { } mirror) return new ChildVisitor(section.Transform);

            return mirror.WithCounterparts(target, section._property, FindCounterpart) is { } own
                ? new MirroredEditorServices(section.Transform, own)
                : null;
        }

        private List<IPropertyEditorContext> CreateEditors(T target, IPropertyEditorContextVisitor services)
        {
            var editors = new List<IPropertyEditorContext>();
            // CoreObjectPropertyEditorBuilder leaves out what the transform at the same place in another element lacks. The
            // fields edit the one that places that element, wherever it is.
            PropertyEditorResolver.CreateContexts(
                [.. target.GetDisplayProperties().Select(property => PropertyAdapterFactory.CreateAdapter(property, target))],
                section._extensionProvider.GetExtensions<PropertyEditorExtension>(),
                PropertyEditorSurface.Field,
                editor =>
                {
                    editors.Add(editor);
                    editor.Accept(services);
                },
                section._extensionProvider.Notifications);
            return editors;
        }
    }
}

// One transform in the section: the objects in Items that show it, which are its fields or its row. Transform is null for one
// that joins the others with the first edit.
internal sealed record PlacementUnit(Transform? Transform, IReadOnlyList<object> Items, bool HasFields);
