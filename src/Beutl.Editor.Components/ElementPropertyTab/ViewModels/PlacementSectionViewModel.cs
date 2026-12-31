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
using Beutl.PropertyAdapters;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.Editor.Components.ElementPropertyTab.ViewModels;

// Where an object is: its position, scale and rotation, how it is aligned, and the transforms stacked on these. The first
// three are the first enabled transform of each kind in the object's transform, as the handles on the preview take them.
internal sealed class PlacementSectionViewModel : PropertySectionViewModel
{
    private readonly IProperty<Transform?> _property;
    private readonly ExtensionProvider _extensionProvider;
    private readonly Slot<TranslateTransform> _translate;
    private readonly Slot<ScaleTransform> _scale;
    private readonly Slot<RotationTransform> _rotation;
    private readonly FrameFitEditorViewModel? _fit;
    private readonly IPropertyEditorContext[] _others;
    private readonly IDisposable _shownTransform;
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

        Update();
        _property.Edited += OnEdited;
        _shownTransform = transform.Value.CombineLatest(transform.HasExpression, (_, _) => 0).Skip(1).Subscribe(_ => Update());
    }

    public TransformEditorViewModel Transform { get; }

    public CoreList<IPropertyEditorContext> Fields { get; } = [];

    public AlignmentXEditorViewModel? AlignmentX { get; }

    public AlignmentYEditorViewModel? AlignmentY { get; }

    public RelativePointEditorViewModel? Origin { get; }

    // Null for what does not show people, or not as large as the frame has it.
    public FitSubjectViewModel? FitSubject { get; }

    // Whether this object leaves the fields to their own state: once it is locked, it does not place the one it follows either.
    public IReadOnlyReactiveProperty<bool> CanEditFields { get; }

    public ReactivePropertySlim<bool> IsFlippedHorizontally { get; } = new();

    public ReactivePropertySlim<bool> IsFlippedVertically { get; } = new();

    // Whether the transforms are more than the fields show: others are stacked on them, or they apply in another order.
    public ReactivePropertySlim<bool> ShowsStack { get; } = new();

    public override IPropertyEditorContext? Find(CoreObject target, string? propertyName)
    {
        // The transform as a whole, as after an agent has replaced it. The fit before it is a property of its own.
        if (propertyName == _property.Name && ReferenceEquals(target, _property.GetOwnerObject()))
            return Fields.FirstOrDefault(field => !ReferenceEquals(field, _fit));

        // A side of the scale that is set apart, as by whoever asks for it, shows its field from now on.
        if (ReferenceEquals(target, _scale.Target) && propertyName is nameof(ScaleTransform.ScaleX) or nameof(ScaleTransform.ScaleY))
            ScaleSeparately();

        return EngineObjectPropertyViewModel.FindEditor([.. Fields, AlignmentX, AlignmentY, Origin], target, propertyName)
            ?? (ShowsStack.Value ? Transform.FindRow(target, propertyName) : null);
    }

    // Shows the fields of the width's and the height's own scale, which multiply the one they share.
    public void ScaleSeparately()
    {
        _scalesSeparately = true;
        UpdateFields();
    }

    // Lets the fields take their services again, once those of the transform's editor come from elsewhere.
    public void TakeServices()
    {
        _translate.TakeServices();
        _scale.TakeServices();
        _rotation.TakeServices();
    }

    public void FlipHorizontally() => Flip(_scale.Find(_scale.Target?.ScaleX));

    public void FlipVertically() => Flip(_scale.Find(_scale.Target?.ScaleY));

    public override void Dispose()
    {
        _property.Edited -= OnEdited;
        _shownTransform.Dispose();
        FitSubject?.Dispose();
        Follow(null);
        Fields.Clear();
        _translate.Dispose();
        _scale.Dispose();
        _rotation.Dispose();
        CanEditFields.Dispose();
        IsFlippedHorizontally.Dispose();
        IsFlippedVertically.Dispose();
        ShowsStack.Dispose();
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

    private void Update()
    {
        // The object is placed by what an expression gives, so that is what the fields show and edit.
        bool hasExpression = Transform.HasExpression.Value;
        Transform? value = hasExpression ? Transform.Value.Value : _property.Value;
        Follow(hasExpression ? value : null);
        (RotationTransform? rotation, ScaleTransform? scale, TranslateTransform? translate)
            = CanonicalTransformLayout.FindCanonicalTransforms(value);
        _translate.Follow(translate);
        if (_scale.Follow(scale))
        {
            _scalesSeparately = false;
            if (_scale.Find(_scale.Target?.Scale) is { } editor)
            {
                editor.HostCommand = new PropertyEditorHostCommand(
                    Strings.PropertyPanel_ScaleSeparately, ScaleSeparately, () => !_scalesSeparately);
            }
        }

        _rotation.Follow(rotation);

        // Once shown they stay, so that a field does not vanish while its value passes the default.
        _scalesSeparately |= _scale.Target is { } shown && (IsOwnScale(shown.ScaleX) || IsOwnScale(shown.ScaleY));
        UpdateFields();

        IsFlippedHorizontally.Value = IsNegative(_scale.Target?.ScaleX);
        IsFlippedVertically.Value = IsNegative(_scale.Target?.ScaleY);

        Transform[] placed = [.. new Transform?[] { translate, rotation, scale }.OfType<Transform>()];
        bool isStacked = value is TransformGroup group ? !group.Children.SequenceEqual(placed) : value is not null && placed.Length == 0;
        if (isStacked) Transform.MakeRows();
        ShowsStack.Value = isStacked;
    }

    private void UpdateFields()
    {
        Fields.Update(
        [
            // What the transforms start from.
            .. _fit is null ? Array.Empty<IPropertyEditorContext>() : [_fit],
            .. _translate.Editors,
            .. _scale.Editors.Where(editor => _scalesSeparately || ReferenceEquals(editor, _scale.Find(_scale.Target?.Scale))),
            .. _rotation.Editors,
            .. _others,
        ]);

        _translate.DisposeReplaced();
        _scale.DisposeReplaced();
        _rotation.DisposeReplaced();
    }

    private static bool IsOwnScale(IExpressionProperty<float> property)
        => property.HasExpression || property.GetPropertyAnimation() is not null || MathF.Abs(property.Value) != 100;

    private static bool IsNegative(IExpressionProperty<float>? property)
        => property?.GetPropertyAnimation() is KeyFrameAnimation<float> { KeyFrames: [KeyFrame<float> key, ..] }
            ? key.Value.Value < 0
            : property?.Value < 0;

    private static void Flip(PropertyEditorViewModel? editor)
    {
        if (editor is not PropertyEditorViewModel<float> { IsDisposed: false } scale
            || scale.Mirrors((other, _) => Flip(other))
            || !scale.CanEdit.Value)
        {
            return;
        }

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

        scale.Commit();
    }

    // One of the transforms the fields edit, and the editors of its properties.
    private sealed class Slot<T>(PlacementSectionViewModel section) : IDisposable
        where T : Transform, new()
    {
        private readonly List<IPropertyEditorContext> _replaced = [];
        // The transforms that objects lack, by the property each joins with the first edit: this object's, and those of the
        // objects of other elements that are edited with it.
        private readonly Dictionary<IProperty, T> _waiting = new(ReferenceEqualityComparer.Instance);

        public T? Target { get; private set; }

        public IReadOnlyList<IPropertyEditorContext> Editors { get; private set; } = [];

        // Edits target from now on, and says whether that is another transform than before.
        public bool Follow(T? target)
        {
            // Of a transform that belongs elsewhere only what is there is shown.
            if (!section.Transform.HasExpression.Value) target = HeldOrWaiting(section._property, target);
            if (ReferenceEquals(Target, target)) return false;

            _replaced.AddRange(Editors);
            Target = target;
            Editors = target is not null && ServicesFor(target) is { } services ? CreateEditors(target, services) : [];
            return true;
        }

        public PropertyEditorViewModel? Find(IProperty? property)
            => property is null
                ? null
                : Editors.OfType<PropertyEditorViewModel>().FirstOrDefault(editor => editor.EngineProperties.Contains(property));

        public void TakeServices()
        {
            if (Target is null || ServicesFor(Target) is not { } services) return;

            foreach (IPropertyEditorContext editor in Editors)
                editor.Accept(services);
        }

        // Once no field shows them any more.
        public void DisposeReplaced()
        {
            foreach (IPropertyEditorContext editor in _replaced)
                editor.Dispose();
            _replaced.Clear();
        }

        public void Dispose()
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

            (RotationTransform? rotation, ScaleTransform? scale, TranslateTransform? translate)
                = CanonicalTransformLayout.FindCanonicalTransforms(transform.Value);
            return HeldOrWaiting(transform, new Transform?[] { rotation, scale, translate }.OfType<T>().FirstOrDefault());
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
