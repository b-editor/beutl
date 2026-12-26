using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Api.Services;
using Beutl.Collections;
using Beutl.Editor;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics3D.Textures;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Beutl.Serialization;
using Beutl.Testing.Headless;
using static Beutl.HeadlessUITests.PropertyEditorTestHost;
using static Beutl.Testing.Headless.JsonTestHelpers;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class FallbackEditorPersistenceTests
{
    [SuppressResourceClassGeneration]
    public sealed class EditorValueHolder : EngineObject
    {
        public EditorValueHolder()
        {
            ScanProperties<EditorValueHolder>();
        }

        public IExpressionProperty<EngineObject> CoreValue { get; } = Property.CreateAnimatable<EngineObject>();

        public IExpressionProperty<Geometry?> GeometryValue { get; } = Property.CreateAnimatable<Geometry?>();

        public IExpressionProperty<Brush?> BrushValue { get; } = Property.CreateAnimatable<Brush?>();

        public IExpressionProperty<Pen?> PenValue { get; } = Property.CreateExpression<Pen?>();

        public IExpressionProperty<TextureSource?> TextureValue { get; } = Property.CreateExpression<TextureSource?>();
    }

    [SuppressResourceClassGeneration]
    public sealed class NullableRecoveryHolder : EngineObject
    {
        public NullableRecoveryHolder() => ScanProperties<NullableRecoveryHolder>();

        public IExpressionProperty<DisplacementMapTransform?> Transform { get; } =
            Property.CreateExpression<DisplacementMapTransform?>();

        public IExpressionProperty<float> Amount { get; } = Property.CreateExpression<float>();

        public override void Deserialize(ICoreSerializationContext context)
        {
            Id.Value = context.GetValue<Guid>(nameof(Id));
            Transform.Value = context.GetValue<EngineObject>(nameof(Transform)) as DisplacementMapTransform;
        }
    }

    // Like NullableRecoveryHolder, with an animatable Transform so a single property can hold both a dropped value and an animation.
    [SuppressResourceClassGeneration]
    public sealed class AnimatableRecoveryHolder : EngineObject
    {
        public AnimatableRecoveryHolder() => ScanProperties<AnimatableRecoveryHolder>();

        public IExpressionProperty<DisplacementMapTransform?> Transform { get; } =
            Property.CreateAnimatable<DisplacementMapTransform?>();

        public override void Deserialize(ICoreSerializationContext context)
        {
            Id.Value = context.GetValue<Guid>(nameof(Id));
            Transform.Value = context.GetValue<EngineObject>(nameof(Transform)) as DisplacementMapTransform;
            if (
                context.GetValue<Dictionary<string, IPropertyAnimation>>("Animations") is { } animations
                && animations.TryGetValue(nameof(Transform), out IPropertyAnimation? animation)
            )
            {
                Transform.SetPropertyAnimation(animation);
            }
        }
    }

    // Like NullableRecoveryHolder, but it does not read its Id, so recovery cannot tell which object held the transform.
    [SuppressResourceClassGeneration]
    public sealed class IdlessRecoveryHolder : EngineObject
    {
        public IdlessRecoveryHolder() => ScanProperties<IdlessRecoveryHolder>();

        public IExpressionProperty<DisplacementMapTransform?> Transform { get; } =
            Property.CreateExpression<DisplacementMapTransform?>();

        public override void Deserialize(ICoreSerializationContext context)
        {
            Transform.Value = context.GetValue<EngineObject>(nameof(Transform)) as DisplacementMapTransform;
        }
    }

    // Drops its own transform and holds an IdlessRecoveryHolder that drops one too, so one record names Transform and
    // another covers this whole object.
    [SuppressResourceClassGeneration]
    public sealed class NestingRecoveryHolder : EngineObject
    {
        public NestingRecoveryHolder() => ScanProperties<NestingRecoveryHolder>();

        public IExpressionProperty<DisplacementMapTransform?> Transform { get; } =
            Property.CreateExpression<DisplacementMapTransform?>();

        public IExpressionProperty<IdlessRecoveryHolder?> Child { get; } =
            Property.CreateExpression<IdlessRecoveryHolder?>();

        public override void Deserialize(ICoreSerializationContext context)
        {
            Id.Value = context.GetValue<Guid>(nameof(Id));
            Transform.Value = context.GetValue<EngineObject>(nameof(Transform)) as DisplacementMapTransform;
            Child.Value = context.GetValue<IdlessRecoveryHolder>(nameof(Child));
        }
    }

    // A brush whose type is missing does not protect its element: pasting over it is an ordinary edit, and
    // undoing it brings the fallback back, which saves the JSON it was read from.
    [AvaloniaTest]
    public async Task BrushTryPasteJson_OverAFallback_IsSavedAndUndoWritesTheFallbackBack()
    {
        await TestReset.ResetShellAsync();

        string root = CreateRoot();
        try
        {
            Recovered recovered = StoreCorruptAndRestore(
                root,
                new RectShape { Fill = { Value = new SolidColorBrush(Colors.Red) } },
                json =>
                    json[nameof(Element.Objects)]!.AsArray()[0]![nameof(Shape.Fill)]!.AsObject()["$type"] =
                        "[Beutl.Engine]Beutl.Media:DoesNotExist"
            );
            Element recoveredElement = recovered.Element;
            var recoveredShape = (RectShape)recoveredElement.Objects.Single();
            Assert.That(recoveredShape.Fill.Value, Is.InstanceOf<IFallback>());
            Assert.That(recoveredElement.SuppressedStorageSource, Is.Null);

            using var history = new HistoryScope(recoveredElement);
            var adapter = new SimplePropertyAdapter<Brush?>(
                (SimpleProperty<Brush?>)recoveredShape.Fill,
                recoveredShape
            );
            using var viewModel = new BrushEditorViewModel(adapter);
            viewModel.Accept(Services(recoveredElement, history.History));

            bool pasted = viewModel.TryPasteJson(
                CoreSerializer.SerializeToJsonString(new SolidColorBrush(Colors.Blue))
            );

            Assert.That(pasted, Is.True);
            AssertRepairThenUndoRestoresBytes(recovered, history.History, () =>
                Assert.That(recoveredShape.Fill.Value, Is.InstanceOf<IFallback>())
            );
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }

    [AvaloniaTest]
    public async Task PenWholeValueReplacements_OverAFallbackBrush_AreSavedAndUndoWritesTheFallbackBack()
    {
        await TestReset.ResetShellAsync();

        string root = CreateRoot();
        try
        {
            var holder = new EditorValueHolder();
            var pen = new Pen();
            pen.Brush.Value = new SolidColorBrush(Colors.Red);
            holder.PenValue.Value = pen;
            Recovered recovered = StoreCorruptAndRestore(root, holder, json =>
                FindObject(json, obj => obj.ContainsKey(nameof(Pen.Brush)))![nameof(Pen.Brush)]!.AsObject()["$type"] =
                    "[Beutl.Engine]Beutl.Media:MissingBrush"
            );
            Element recoveredElement = recovered.Element;
            var recoveredHolder = (EditorValueHolder)recoveredElement.Objects.Single();
            var recoveredPen = recoveredHolder.PenValue.Value!;
            Assert.That(recoveredPen.Brush.Value, Is.InstanceOf<FallbackBrush>());
            Assert.That(recoveredElement.SuppressedStorageSource, Is.Null);
            using var history = new HistoryScope(recoveredElement);
            var adapter = new SimplePropertyAdapter<Pen?>(
                (SimpleProperty<Pen?>)recoveredHolder.PenValue,
                recoveredHolder
            );
            using var viewModel = new PenEditorViewModel(adapter);
            viewModel.Accept(Services(recoveredElement, history.History));

            var directPen = new Pen();
            directPen.Brush.Value = new SolidColorBrush(Colors.Blue);
            viewModel.SetValue(recoveredPen, directPen);
            AssertFallbackBrushRestored();

            bool applied = viewModel.ApplyTemplate(ObjectTemplateItem.CreateFromInstance(new Pen(), "Template"));
            Assert.That(applied, Is.True);
            AssertFallbackBrushRestored();

            bool pasted = viewModel.TryPasteJson(CoreSerializer.SerializeToJsonString(new Pen()));
            Assert.That(pasted, Is.True);
            AssertFallbackBrushRestored();

            void AssertFallbackBrushRestored() =>
                AssertRepairThenUndoRestoresBytes(recovered, history.History, () =>
                    Assert.That(recoveredHolder.PenValue.Value!.Brush.Value, Is.InstanceOf<FallbackBrush>())
                );
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [AvaloniaTest]
    public async Task EasingRepair_ResumesPersistenceAndWritesRepairedSidecar()
    {
        await TestReset.ResetShellAsync();

        string root = CreateRoot();
        try
        {
            Recovered recovered = StoreCorruptAndRestore(root, CreateAnimatedShape(), CorruptTheEasing);
            Element recoveredElement = recovered.Element;
            var shape = (RectShape)recoveredElement.Objects.Single();
            var animation = (KeyFrameAnimation<float>)shape.Width.GetKeyFrameAnimation()!;
            var keyFrame = (KeyFrame<float>)animation.KeyFrames.Single();
            using var history = new HistoryScope(recoveredElement);
            var adapter = new EnginePropertyAdapter<Easing>(keyFrame.Easing, keyFrame);
            using var viewModel = new ValueEditorViewModel<Easing>(adapter);
            viewModel.Accept(Services(recoveredElement, history.History));

            viewModel.SetValue(keyFrame.Easing.Value, new SplineEasing());
            CoreSerializer.StoreToUri(recoveredElement, recoveredElement.Uri!);

            Assert.Multiple(() =>
            {
                Assert.That(keyFrame.Easing.Value, Is.InstanceOf<SplineEasing>());
                Assert.That(history.History.CanUndo, Is.True);
                Assert.That(File.ReadAllBytes(recovered.ElementPath), Is.Not.EqualTo(recovered.OriginalBytes));
            });
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // Removing a healthy keyframe leaves the lossy one, so the element stays protected and that removal
    // would be lost on save. Only removing the keyframe that holds the lossy easing repairs it.
    [AvaloniaTest]
    public async Task RemoveKeyFrame_RefusesAHealthyKeyFrameWhileAnotherHoldsTheLossyEasing()
    {
        await TestReset.ResetShellAsync();

        string root = CreateRoot();
        try
        {
            var shape = new RectShape();
            var animation = new KeyFrameAnimation<float>();
            animation.KeyFrames.Add(
                new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 32 } }
            );
            animation.KeyFrames.Add(
                new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(0.5) }, Value = { Value = 48 } }
            );
            shape.Width.SetKeyFrameAnimation(animation);
            Recovered recovered = StoreCorruptAndRestore(root, shape, json =>
                FindObject(json, obj => obj["KeyFrames"] is JsonArray { Count: > 0 })!["KeyFrames"]![1]![
                    nameof(KeyFrame.Easing)
                ] = MissingEasingType
            );

            Element recoveredElement = recovered.Element;
            var recoveredShape = (RectShape)recoveredElement.Objects.Single();
            var recoveredAnimation = (KeyFrameAnimation<float>)recoveredShape.Width.GetKeyFrameAnimation()!;
            using var history = new HistoryScope(recoveredElement);
            using var viewModel = new ValueEditorViewModel<float>(
                new AnimatablePropertyAdapter<float>((AnimatableProperty<float>)recoveredShape.Width, recoveredShape)
            );
            viewModel.Accept(Services(recoveredElement, history.History));

            viewModel.RemoveKeyFrame(MediaTime.Zero);
            int countAfterHealthyRemoval = recoveredAnimation.KeyFrames.Count;
            viewModel.RemoveKeyFrame(MediaTime.FromSeconds(0.5));
            CoreSerializer.StoreToUri(recoveredElement, recoveredElement.Uri!);

            Assert.Multiple(() =>
            {
                Assert.That(countAfterHealthyRemoval, Is.EqualTo(2));
                Assert.That(recoveredAnimation.KeyFrames.Single().KeyTime.Value, Is.EqualTo(MediaTime.Zero));
                Assert.That(recoveredElement.SuppressedStorageSource, Is.Null);
                Assert.That(File.ReadAllBytes(recovered.ElementPath), Is.Not.EqualTo(recovered.OriginalBytes));
            });
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // Loading dropped the unreadable transform. An expression on another property does not replace it, so the edit is
    // refused and saving keeps the file as it was read (#2974).
    [AvaloniaTest]
    public async Task SetExpression_OnAnotherProperty_IsRefusedWhileADroppedValueIsUnrepaired()
    {
        await TestReset.ResetShellAsync();

        string root = CreateRoot();
        try
        {
            Recovered stored = StoreCorruptAndRestore(root, CreateTransformHolder(), CorruptTheTransform);
            Element recovered = stored.Element;
            var recoveredHolder = (NullableRecoveryHolder)recovered.Objects.Single();
            Assert.That(recovered.SuppressedStorageSource, Is.Not.Null);
            using var history = new HistoryScope(recovered);
            using var viewModel = new ValueEditorViewModel<float>(
                new SimplePropertyAdapter<float>((SimpleProperty<float>)recoveredHolder.Amount, recoveredHolder)
            );
            viewModel.Accept(Services(recovered, history.History));

            bool set = viewModel.SetExpression("1 + 2", out _);
            CoreSerializer.StoreToUri(recovered, recovered.Uri!);

            Assert.Multiple(() =>
            {
                Assert.That(set, Is.False);
                Assert.That(recoveredHolder.Amount.HasExpression, Is.False);
                Assert.That(recovered.SuppressedStorageSource, Is.Not.Null);
                Assert.That(File.ReadAllBytes(stored.ElementPath), Is.EqualTo(stored.OriginalBytes));
            });
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // Removing the object that held the dropped transform repairs the element, and undoing it protects the element
    // again (#2974).
    [AvaloniaTest]
    public async Task RemovingTheObjectThatHeldADroppedValue_RepairsAndUndoRestoresBytes()
    {
        await TestReset.ResetShellAsync();

        string root = CreateRoot();
        try
        {
            Recovered stored = StoreCorruptAndRestore(root, CreateTransformHolder(), CorruptTheTransform);
            Element recovered = stored.Element;
            EngineObject holder = recovered.Objects.Single();
            using var history = new HistoryScope(recovered);

            Assert.That(new ElementObjectService(history.History).Remove(recovered, holder), Is.True);
            Assert.That(recovered.SuppressedStorageSource, Is.Null);
            AssertRepairThenUndoRestoresBytes(stored, history.History, () =>
            {
                Assert.That(recovered.Objects.Single(), Is.SameAs(holder));
                Assert.That(recovered.SuppressedStorageSource, Is.Not.Null);
            });
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // Each dropped value needs its own repair: the element stays protected until both transforms are replaced (#2974).
    [AvaloniaTest]
    public async Task TwoDroppedValues_KeepTheElementProtectedUntilBothAreReplaced()
    {
        await TestReset.ResetShellAsync();

        string root = CreateRoot();
        try
        {
            Element recovered = StoreCorruptAndRestore(root, CreateTransformHolder(), CorruptTwoTransforms).Element;
            NullableRecoveryHolder[] holders = recovered.Objects.Cast<NullableRecoveryHolder>().ToArray();
            using var history = new HistoryScope(recovered);

            ReplaceTransform(holders[1]);
            bool protectedAfterOne = recovered.SuppressedStorageSource is not null;
            ReplaceTransform(holders[0]);

            Assert.Multiple(() =>
            {
                Assert.That(holders, Has.Length.EqualTo(2));
                Assert.That(protectedAfterOne, Is.True);
                Assert.That(recovered.SuppressedStorageSource, Is.Null);
            });

            void ReplaceTransform(NullableRecoveryHolder holder)
            {
                using var editor = new CoreObjectEditorViewModel<DisplacementMapTransform>(
                    new SimplePropertyAdapter<DisplacementMapTransform>(
                        (SimpleProperty<DisplacementMapTransform>)holder.Transform,
                        holder
                    )
                );
                editor.Accept(Services(recovered, history.History));
                editor.SetValue(new DisplacementMapTranslateTransform());
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // A record that covers the whole holder is never resolved by an edit of its Transform, so that edit is refused rather
    // than left unsaved.
    [AvaloniaTest]
    public async Task ARecordThatCoversTheWholeObject_RefusesAnEditOfItsDroppedMember()
    {
        await TestReset.ResetShellAsync();

        string root = CreateRoot();
        try
        {
            var original = new NestingRecoveryHolder();
            original.Transform.Value = new DisplacementMapTranslateTransform();
            original.Child.Value = new IdlessRecoveryHolder();
            original.Child.Value.Transform.Value = new DisplacementMapTranslateTransform();
            Recovered stored = StoreCorruptAndRestore(root, original, json =>
            {
                CorruptTheTransform(json);
                json["Objects"]![0]!["Child"]!["Transform"]!["$type"] =
                    "[Missing.Plugin]Missing.Namespace:MissingTransform";
            });
            Element recovered = stored.Element;
            var holder = (NestingRecoveryHolder)recovered.Objects.Single();
            using var history = new HistoryScope(recovered);
            using var editor = new CoreObjectEditorViewModel<DisplacementMapTransform>(
                new SimplePropertyAdapter<DisplacementMapTransform>(
                    (SimpleProperty<DisplacementMapTransform>)holder.Transform,
                    holder
                )
            );
            editor.Accept(Services(recovered, history.History));

            editor.SetValue(new DisplacementMapTranslateTransform());

            Assert.Multiple(() =>
            {
                Assert.That(holder.Child.Value, Is.Not.Null);
                Assert.That(holder.Transform.Value, Is.Null);
                Assert.That(recovered.SuppressedStorageSource, Is.Not.Null);
            });
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // When no object that saving writes is found above a dropped value, the record covers the whole element: neither
    // replacing the transform nor removing the object repairs it, and only deleting the element ends the protection.
    [AvaloniaTest]
    public async Task ADroppedValueWithoutAKnownOwner_KeepsTheWholeElementProtected()
    {
        await TestReset.ResetShellAsync();

        string root = CreateRoot();
        try
        {
            var original = new IdlessRecoveryHolder();
            original.Transform.Value = new DisplacementMapTranslateTransform();
            Recovered stored = StoreCorruptAndRestore(root, original, CorruptTheTransform);
            Element recovered = stored.Element;
            var holder = (IdlessRecoveryHolder)recovered.Objects.Single();
            using var history = new HistoryScope(recovered);
            using var editor = new CoreObjectEditorViewModel<DisplacementMapTransform>(
                new SimplePropertyAdapter<DisplacementMapTransform>(
                    (SimpleProperty<DisplacementMapTransform>)holder.Transform,
                    holder
                )
            );
            editor.Accept(Services(recovered, history.History));

            editor.SetValue(new DisplacementMapTranslateTransform());
            bool removed = new ElementObjectService(history.History).Remove(recovered, holder);
            CoreSerializer.StoreToUri(recovered, recovered.Uri!);

            Assert.Multiple(() =>
            {
                Assert.That(holder.Transform.Value, Is.Null);
                Assert.That(removed, Is.False);
                Assert.That(recovered.SuppressedStorageSource, Is.Not.Null);
                Assert.That(File.ReadAllBytes(stored.ElementPath), Is.EqualTo(stored.OriginalBytes));
            });
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [AvaloniaTest]
    public async Task CoreObjectApplyTemplate_UpdatesEditingKeyFrameOnly()
    {
        await AssertApplyTemplateUpdatesOnlyTheEditingKeyFrame<EngineObject>(
            holder => holder.CoreValue,
            new RectShape(),
            new RectShape(),
            adapter => new CoreObjectEditorViewModel<EngineObject>(adapter),
            new EllipseShape(),
            "Ellipse"
        );
    }

    [AvaloniaTest]
    public async Task GeometryApplyTemplate_UpdatesEditingKeyFrameOnly()
    {
        await AssertApplyTemplateUpdatesOnlyTheEditingKeyFrame<Geometry?>(
            holder => holder.GeometryValue,
            new RectGeometry(),
            new RectGeometry(),
            adapter => new GeometryEditorViewModel(adapter),
            new EllipseGeometry(),
            "Ellipse"
        );
    }

    [AvaloniaTest]
    public async Task BrushApplyTemplate_UpdatesEditingKeyFrameOnly()
    {
        KeyFrame<Brush?> keyFrame = await AssertApplyTemplateUpdatesOnlyTheEditingKeyFrame<Brush?>(
            holder => holder.BrushValue,
            new SolidColorBrush(Colors.Red),
            new SolidColorBrush(Colors.Blue),
            adapter => new BrushEditorViewModel(adapter),
            new SolidColorBrush(Colors.Green),
            "Green"
        );

        Assert.That(((SolidColorBrush)keyFrame.Value.Value!).Color.Value, Is.EqualTo(Colors.Green));
    }

    // A generic presenter editor that keeps the presenter replaces only its target. While the presenter's
    // own transform holds an easing that could not be read, pointing it at another target would not complete
    // the repair.
    [AvaloniaTest]
    public async Task PresenterTargetEdit_ChecksTheTargetItReplaces()
    {
        await TestReset.ResetShellAsync();
        string root = CreateRoot();
        try
        {
            var holder = new EditorValueHolder();
            var texture = new DrawableTextureSource();
            texture.Drawable.Value = new DrawablePresenter { Transform = { Value = new TranslateTransform() } };
            holder.TextureValue.Value = texture;
            Element recovered = StoreCorruptAndRestore(root, holder, json =>
                AddUnreadableEasing<TranslateTransform>(
                    DrawableJson(json)[nameof(Drawable.Transform)]!.AsObject(),
                    nameof(TranslateTransform.X)
                )
            ).Element;
            var recoveredHolder = (EditorValueHolder)recovered.Objects.Single();
            var recoveredTexture = (DrawableTextureSource)recoveredHolder.TextureValue.Value!;
            var presenter = (DrawablePresenter)recoveredTexture.Drawable.Value!;
            Assert.That(recovered.SuppressedStorageSource, Is.Not.Null);
            using var history = new HistoryScope(recovered);
            using var editor = new CoreObjectEditorViewModel<Drawable>(
                new SimplePropertyAdapter<Drawable>(
                    (SimpleProperty<Drawable>)recoveredTexture.Drawable,
                    recoveredTexture
                )
            );
            editor.Accept(Services(recovered, history.History));

            editor.SetTarget(new EllipseShape());

            Assert.Multiple(() =>
            {
                Assert.That(recoveredTexture.Drawable.Value, Is.SameAs(presenter));
                Assert.That(presenter.Target.Expression, Is.Null);
                Assert.That(recovered.SuppressedStorageSource, Is.Not.Null);
                Assert.That(history.History.CanUndo, Is.False);
            });
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [AvaloniaTest]
    public async Task TextureSourceReplacement_OverAFallbackDrawable_IsSavedAndUndoWritesTheFallbackBack()
    {
        await TestReset.ResetShellAsync();

        string root = CreateRoot();
        try
        {
            var holder = new EditorValueHolder();
            var texture = new DrawableTextureSource();
            texture.Drawable.Value = new RectShape();
            holder.TextureValue.Value = texture;
            Recovered recovered = StoreCorruptAndRestore(root, holder, json =>
                DrawableJson(json)["$type"] = "[Beutl.Engine]Beutl.Graphics:MissingDrawable"
            );
            Element recoveredElement = recovered.Element;
            var recoveredHolder = (EditorValueHolder)recoveredElement.Objects.Single();
            var recoveredTexture = (DrawableTextureSource)recoveredHolder.TextureValue.Value!;
            Assert.That(recoveredTexture.Drawable.Value, Is.InstanceOf<FallbackDrawable>());
            Assert.That(recoveredElement.SuppressedStorageSource, Is.Null);
            using var history = new HistoryScope(recoveredElement);
            var adapter = new SimplePropertyAdapter<TextureSource?>(
                (SimpleProperty<TextureSource?>)recoveredHolder.TextureValue,
                recoveredHolder
            );
            using var viewModel = new TextureSourceEditorViewModel(adapter);
            viewModel.Accept(Services(recoveredElement, history.History));

            viewModel.ChangeToImageTextureSource();
            AssertRepairThenUndoRestoresBytes(recovered, history.History, () =>
            {
                Assert.That(recoveredHolder.TextureValue.Value, Is.SameAs(recoveredTexture));
                Assert.That(recoveredTexture.Drawable.Value, Is.InstanceOf<FallbackDrawable>());
            });
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // Removing the list's only item, or initializing the list, replaces the fallback in it.
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task ListClear_OfAFallback_IsSavedAndUndoWritesTheFallbackBack(bool initialize)
    {
        await TestReset.ResetShellAsync();

        string root = CreateRoot();
        try
        {
            var group = new FilterEffectGroup();
            group.Children.Add(new Blur());
            Recovered recovered = StoreCorruptAndRestore(
                root,
                new RectShape { FilterEffect = { Value = group } },
                json =>
                    FindObject(json, obj => obj[nameof(FilterEffectGroup.Children)] is JsonArray { Count: > 0 })![
                        nameof(FilterEffectGroup.Children)
                    ]!.AsArray()[0]!.AsObject()["$type"] = "[Beutl.Engine]Beutl.Graphics.Effects:MissingFilterEffect"
            );
            Element recoveredElement = recovered.Element;
            var recoveredShape = (RectShape)recoveredElement.Objects.Single();
            var recoveredGroup = (FilterEffectGroup)recoveredShape.FilterEffect.Value!;
            Assert.That(recoveredGroup.Children.Single(), Is.InstanceOf<FallbackFilterEffect>());
            Assert.That(recoveredElement.SuppressedStorageSource, Is.Null);
            using var history = new HistoryScope(recoveredElement);
            var adapter = new EnginePropertyAdapter<ICoreList<FilterEffect>>(recoveredGroup.Children, recoveredGroup);
            using var viewModel = new ListEditorViewModel<FilterEffect>(adapter);
            viewModel.Accept(Services(recoveredElement, history.History));

            if (initialize)
                viewModel.Initialize();
            else
                viewModel.RemoveItem(0);

            AssertRepairThenUndoRestoresBytes(recovered, history.History, () =>
                Assert.That(recoveredGroup.Children.Single(), Is.InstanceOf<FallbackFilterEffect>())
            );
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // File-backed editors replace a value through the single-argument SetValue, for example a media
    // source that loading dropped. That replacement repairs the element as well.
    [AvaloniaTest]
    public async Task NullRecoveredTransform_SetValueResumesPersistence()
    {
        await TestReset.ResetShellAsync();
        string root = CreateRoot();
        try
        {
            Element recovered = StoreCorruptAndRestore(root, CreateTransformHolder(), CorruptTheTransform).Element;
            var recoveredHolder = (NullableRecoveryHolder)recovered.Objects.Single();
            Assert.That(recovered.SuppressedStorageSource, Is.Not.Null);
            using var history = new HistoryScope(recovered);
            using var editor = new CoreObjectEditorViewModel<DisplacementMapTransform>(
                new SimplePropertyAdapter<DisplacementMapTransform>(
                    (SimpleProperty<DisplacementMapTransform>)recoveredHolder.Transform,
                    recoveredHolder
                )
            );
            editor.Accept(Services(recovered, history.History));

            editor.SetValue(new DisplacementMapTranslateTransform());
            CoreSerializer.StoreToUri(recovered, recovered.Uri!);

            Assert.Multiple(() =>
            {
                Assert.That(recovered.SuppressedStorageSource, Is.Null);
                Assert.That(
                    ((NullableRecoveryHolder)CoreSerializer.RestoreFromUri<Element>(recovered.Uri!).Objects.Single())
                        .Transform
                        .Value,
                    Is.InstanceOf<DisplacementMapTranslateTransform>()
                );
            });
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // Changing a drawable brush's drawable replaces only the drawable, so it repairs the element only when
    // the drawable holds what could not be loaded (here an easing). When the brush's transform holds it, the
    // change is refused instead of being lost on save.
    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task DrawableBrushEdits_CheckThePartTheyReplace(bool drawableIsUnreadable)
    {
        await TestReset.ResetShellAsync();
        string root = CreateRoot();
        try
        {
            var shape = new RectShape();
            shape.Fill.Value = new DrawableBrush
            {
                Drawable = { Value = new EllipseShape() },
                Transform = { Value = new TranslateTransform() },
            };
            Element recovered = StoreCorruptAndRestore(root, shape, json =>
            {
                JsonObject brushJson = json["Objects"]![0]![nameof(RectShape.Fill)]!.AsObject();
                if (drawableIsUnreadable)
                {
                    AddUnreadableEasing<EllipseShape>(
                        brushJson[nameof(DrawableBrush.Drawable)]!.AsObject(),
                        nameof(EllipseShape.Width)
                    );
                }
                else
                {
                    AddUnreadableEasing<TranslateTransform>(
                        brushJson[nameof(Brush.Transform)]!.AsObject(),
                        nameof(TranslateTransform.X)
                    );
                }
            }).Element;

            var recoveredShape = (RectShape)recovered.Objects.Single();
            var brush = (DrawableBrush)recoveredShape.Fill.Value!;
            Drawable? drawableBefore = brush.Drawable.Value;
            Assert.That(recovered.SuppressedStorageSource, Is.Not.Null);
            using var history = new HistoryScope(recovered);
            using var editor = new BrushEditorViewModel(
                new SimplePropertyAdapter<Brush?>((SimpleProperty<Brush?>)recoveredShape.Fill, recoveredShape)
            );
            editor.Accept(Services(recovered, history.History));

            if (!drawableIsUnreadable)
            {
                editor.SetDrawableTarget(null);
                Assert.That(
                    brush.Drawable.Value,
                    Is.SameAs(drawableBefore),
                    "Pointing the kept brush at a target replaces only its drawable."
                );
            }

            editor.ChangeDrawableType(typeof(RectShape));

            Assert.Multiple(() =>
            {
                if (drawableIsUnreadable)
                {
                    Assert.That(brush.Drawable.Value, Is.InstanceOf<RectShape>());
                    Assert.That(recovered.SuppressedStorageSource, Is.Null);
                }
                else
                {
                    Assert.That(brush.Drawable.Value, Is.SameAs(drawableBefore));
                    Assert.That(recovered.SuppressedStorageSource, Is.Not.Null);
                    Assert.That(history.History.CanUndo, Is.False);
                }
            });
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // A replacement that itself holds what could not be loaded (a transform group with a child whose
    // keyframe easing could not be read) never completes the repair, so it is refused instead of being lost
    // on save.
    [AvaloniaTest]
    public async Task SetValue_RefusesAReplacementThatHoldsWhatCouldNotBeLoaded()
    {
        await TestReset.ResetShellAsync();
        string root = CreateRoot();
        try
        {
            var shape = new RectShape();
            shape.Transform.Value = new TranslateTransform();
            Element recovered = StoreCorruptAndRestore(root, shape, json =>
                AddUnreadableEasing<TranslateTransform>(
                    json["Objects"]![0]![nameof(RectShape.Transform)]!.AsObject(),
                    nameof(TranslateTransform.X)
                )
            ).Element;
            var recoveredShape = (RectShape)recovered.Objects.Single();
            Transform? unavailable = recoveredShape.Transform.Value;
            Assert.That(recovered.SuppressedStorageSource, Is.Not.Null);
            using var history = new HistoryScope(recovered);
            using var editor = new CoreObjectEditorViewModel<Transform>(
                new SimplePropertyAdapter<Transform>(
                    (SimpleProperty<Transform>)recoveredShape.Transform,
                    recoveredShape
                )
            );
            editor.Accept(Services(recovered, history.History));
            var replacement = new TransformGroup();
            replacement.Children.Add(CreateWithUnreadableEasing<TranslateTransform>(nameof(TranslateTransform.X)));

            editor.SetValue(unavailable, replacement);
            editor.SetValue(replacement);

            Assert.Multiple(() =>
            {
                Assert.That(recoveredShape.Transform.Value, Is.SameAs(unavailable));
                Assert.That(recovered.SuppressedStorageSource, Is.Not.Null);
                Assert.That(history.History.CanUndo, Is.False);
            });
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // Pasting a brush over the one that holds an easing that could not be read goes through the same replacement
    // check: a pasted drawable brush whose transform holds one too would leave the element protected and be lost.
    [AvaloniaTest]
    public async Task BrushTryPasteJson_RefusesABrushThatCannotBeLoadedEither()
    {
        await TestReset.ResetShellAsync();
        string root = CreateRoot();
        try
        {
            Element recovered = StoreCorruptAndRestore(
                root,
                new RectShape { Fill = { Value = new SolidColorBrush(Colors.Red) } },
                json =>
                    AddUnreadableEasing<SolidColorBrush>(
                        json[nameof(Element.Objects)]![0]![nameof(Shape.Fill)]!.AsObject(),
                        nameof(Brush.Opacity)
                    )
            ).Element;
            var recoveredShape = (RectShape)recovered.Objects.Single();
            Brush? unavailable = recoveredShape.Fill.Value;
            Assert.That(recovered.SuppressedStorageSource, Is.Not.Null);
            using var history = new HistoryScope(recovered);
            using var viewModel = new BrushEditorViewModel(
                new SimplePropertyAdapter<Brush?>((SimpleProperty<Brush?>)recoveredShape.Fill, recoveredShape)
            );
            viewModel.Accept(Services(recovered, history.History));
            JsonObject pastedJson = CoreSerializer.SerializeToJsonObject(
                new DrawableBrush
                {
                    Drawable = { Value = new EllipseShape() },
                    Transform = { Value = new TranslateTransform() },
                }
            );
            AddUnreadableEasing<TranslateTransform>(
                pastedJson[nameof(Brush.Transform)]!.AsObject(),
                nameof(TranslateTransform.X)
            );

            viewModel.TryPasteJson(pastedJson.ToJsonString());

            Assert.Multiple(() =>
            {
                Assert.That(recoveredShape.Fill.Value, Is.SameAs(unavailable));
                Assert.That(recovered.SuppressedStorageSource, Is.Not.Null);
                Assert.That(history.History.CanUndo, Is.False);
            });
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [AvaloniaTest]
    public async Task NullRecoveredTransform_ChangeTypeResumesPersistenceAndUndoRestoresBytes()
    {
        await TestReset.ResetShellAsync();
        string root = CreateRoot();
        try
        {
            Recovered stored = StoreCorruptAndRestore(root, CreateTransformHolder(), CorruptTheTransform);
            Element recovered = stored.Element;
            var recoveredEffect = (NullableRecoveryHolder)recovered.Objects.Single();
            Assert.That(recoveredEffect.Transform.Value, Is.Null);
            CoreSerializer.StoreToUri(recovered, recovered.Uri!);
            Assert.That(File.ReadAllBytes(stored.ElementPath), Is.EqualTo(stored.OriginalBytes));
            using var history = new HistoryScope(recovered);
            using var editor = new CoreObjectEditorViewModel<DisplacementMapTransform>(
                new SimplePropertyAdapter<DisplacementMapTransform>(
                    (SimpleProperty<DisplacementMapTransform>)recoveredEffect.Transform,
                    recoveredEffect
                )
            );
            editor.Accept(Services(recovered, history.History));

            editor.SetNewInstance(typeof(DisplacementMapTranslateTransform));
            CoreSerializer.StoreToUri(recovered, recovered.Uri!);
            Assert.That(
                ((NullableRecoveryHolder)CoreSerializer.RestoreFromUri<Element>(recovered.Uri!).Objects.Single())
                    .Transform
                    .Value,
                Is.InstanceOf<DisplacementMapTranslateTransform>()
            );
            Assert.That(history.History.Undo(), Is.True);
            CoreSerializer.StoreToUri(recovered, recovered.Uri!);
            Assert.That(File.ReadAllBytes(stored.ElementPath), Is.EqualTo(stored.OriginalBytes));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static KeyFrameAnimation<T> CreateAnimation<T>(KeyFrame<T> keyFrame)
    {
        var animation = new KeyFrameAnimation<T>();
        animation.KeyFrames.Add(keyFrame);
        return animation;
    }

    [AvaloniaTest]
    [TestCase(PresenterKind.Brush, false)]
    [TestCase(PresenterKind.Transform, false)]
    [TestCase(PresenterKind.FilterEffect, false)]
    [TestCase(PresenterKind.Transform, true)]
    public async Task PresenterClearTarget_OverAFallback_IsSavedAndUndoWritesTheFallbackBack(
        PresenterKind kind,
        bool genericEditor
    )
    {
        await TestReset.ResetShellAsync();

        string root = CreateRoot();
        try
        {
            var shape = new RectShape();
            SetPresenter(shape, kind);
            Recovered recovered = StoreCorruptAndRestore(root, shape, json =>
                FindObject(json, obj => obj.ContainsKey(nameof(BrushPresenter.Target)))![
                    nameof(BrushPresenter.Target)
                ]!.AsObject()["$type"] = kind switch
                {
                    PresenterKind.Brush => "[Beutl.Engine]Beutl.Media:MissingBrush",
                    PresenterKind.Transform => "[Beutl.Engine]Beutl.Graphics.Transformation:MissingTransform",
                    PresenterKind.FilterEffect => "[Beutl.Engine]Beutl.Graphics.Effects:MissingFilterEffect",
                    _ => throw new ArgumentOutOfRangeException(nameof(kind)),
                }
            );
            Element recoveredElement = recovered.Element;
            var recoveredShape = (RectShape)recoveredElement.Objects.Single();
            Assert.That(GetPresenterTarget(recoveredShape, kind), Is.InstanceOf<IFallback>());
            Assert.That(recoveredElement.SuppressedStorageSource, Is.Null);
            using var history = new HistoryScope(recoveredElement);
            using PropertyEditorViewModel viewModel = genericEditor
                ? new CoreObjectEditorViewModel<Transform>(
                    new SimplePropertyAdapter<Transform>(
                        (SimpleProperty<Transform>)recoveredShape.Transform,
                        recoveredShape
                    )
                )
                : CreatePresenterEditor(recoveredShape, kind);
            viewModel.Accept(Services(recoveredElement, history.History));

            if (genericEditor)
                ((ICoreObjectEditorViewModel)viewModel).SetTarget(null);
            else
                ClearPresenterTarget(viewModel, kind);

            AssertRepairThenUndoRestoresBytes(recovered, history.History, () =>
                Assert.That(GetPresenterTarget(recoveredShape, kind), Is.InstanceOf<IFallback>())
            );
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [AvaloniaTest]
    [TestCase(AnimationDiscardKind.RemoveKeyFrame)]
    [TestCase(AnimationDiscardKind.RemoveAnimation)]
    public async Task LastLossyEasingDiscard_ResumesPersistenceInReplacementTransaction(AnimationDiscardKind kind)
    {
        await TestReset.ResetShellAsync();

        string root = CreateRoot();
        try
        {
            Recovered recovered = StoreCorruptAndRestore(root, CreateAnimatedShape(), CorruptTheEasing);
            Element recoveredElement = recovered.Element;
            var shape = (RectShape)recoveredElement.Objects.Single();
            var animation = (KeyFrameAnimation<float>)shape.Width.GetKeyFrameAnimation()!;
            Assert.That(animation.KeyFrames, Has.Count.EqualTo(1));
            using var history = new HistoryScope(recoveredElement);
            var adapter = new AnimatablePropertyAdapter<float>((AnimatableProperty<float>)shape.Width, shape);
            using var viewModel = new ValueEditorViewModel<float>(adapter);
            viewModel.Accept(Services(recoveredElement, history.History));

            switch (kind)
            {
                case AnimationDiscardKind.RemoveKeyFrame:
                    viewModel.RemoveKeyFrame(MediaTime.Zero);
                    break;
                case AnimationDiscardKind.RemoveAnimation:
                    viewModel.RemoveAnimation();
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(kind));
            }

            CoreSerializer.StoreToUri(recoveredElement, recoveredElement.Uri!);
            byte[] repairedBytes = File.ReadAllBytes(recovered.ElementPath);
            bool undone = history.History.Undo();
            CoreSerializer.StoreToUri(recoveredElement, recoveredElement.Uri!);
            var restoredAnimation = (KeyFrameAnimation<float>)shape.Width.GetKeyFrameAnimation()!;

            Assert.Multiple(() =>
            {
                Assert.That(repairedBytes, Is.Not.EqualTo(recovered.OriginalBytes));
                Assert.That(undone, Is.True);
                Assert.That(restoredAnimation.KeyFrames, Has.Count.EqualTo(1));
                Assert.That(File.ReadAllBytes(recovered.ElementPath), Is.EqualTo(recovered.OriginalBytes));
            });
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // Setting an expression keeps the animation, so it does not discard a lossy easing and is refused.
    [AvaloniaTest]
    public async Task SetExpression_IsRefusedWhileAnAnimationHoldsALossyEasing()
    {
        await TestReset.ResetShellAsync();

        string root = CreateRoot();
        try
        {
            Recovered recovered = StoreCorruptAndRestore(root, CreateAnimatedShape(), CorruptTheEasing);
            Element recoveredElement = recovered.Element;
            var shape = (RectShape)recoveredElement.Objects.Single();
            var animation = (KeyFrameAnimation<float>)shape.Width.GetKeyFrameAnimation()!;
            using var history = new HistoryScope(recoveredElement);
            using var viewModel = new ValueEditorViewModel<float>(
                new AnimatablePropertyAdapter<float>((AnimatableProperty<float>)shape.Width, shape)
            );
            viewModel.Accept(Services(recoveredElement, history.History));

            bool set = viewModel.SetExpression("1 + 2", out _);
            CoreSerializer.StoreToUri(recoveredElement, recoveredElement.Uri!);

            Assert.Multiple(() =>
            {
                Assert.That(set, Is.False);
                Assert.That(shape.Width.HasExpression, Is.False);
                Assert.That(shape.Width.GetKeyFrameAnimation(), Is.SameAs(animation));
                Assert.That(recoveredElement.SuppressedStorageSource, Is.Not.Null);
                Assert.That(File.ReadAllBytes(recovered.ElementPath), Is.EqualTo(recovered.OriginalBytes));
            });
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // Even when loading dropped the property's value, setting an expression must still be refused if the retained
    // animation holds a lossy easing, because keeping that animation would leave the element protected and unsaved.
    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task SetExpression_OnPropertyWithDroppedValueAndAnimation_RespectsRetainedAnimationBlocker(
        bool lossyEasing
    )
    {
        await TestReset.ResetShellAsync();

        string root = CreateRoot();
        try
        {
            var holder = new AnimatableRecoveryHolder();
            holder.Transform.Value = new DisplacementMapTranslateTransform();
            var keyFrame = new KeyFrame<DisplacementMapTransform?>
            {
                KeyTime = { Value = MediaTime.Zero },
                Value = { Value = new DisplacementMapTranslateTransform() },
            };
            holder.Transform.SetKeyFrameAnimation(CreateAnimation(keyFrame));

            Recovered recovered = StoreCorruptAndRestore(root, holder, json =>
            {
                CorruptTheTransform(json);
                if (lossyEasing)
                    CorruptTheEasing(json);
            });
            Element recoveredElement = recovered.Element;
            var recoveredHolder = (AnimatableRecoveryHolder)recoveredElement.Objects.Single();
            IKeyFrameAnimation? animation = recoveredHolder.Transform.GetKeyFrameAnimation();
            Assert.That(recoveredHolder.Transform.Value, Is.Null);
            Assert.That(animation, Is.Not.Null);
            Assert.That(recoveredElement.SuppressedStorageSource, Is.Not.Null);
            using var history = new HistoryScope(recoveredElement);
            using var viewModel = new ValueEditorViewModel<DisplacementMapTransform?>(
                new AnimatablePropertyAdapter<DisplacementMapTransform?>(
                    (AnimatableProperty<DisplacementMapTransform?>)recoveredHolder.Transform,
                    recoveredHolder
                )
            );
            viewModel.Accept(Services(recoveredElement, history.History));

            bool set = viewModel.SetExpression("null", out _);
            CoreSerializer.StoreToUri(recoveredElement, recoveredElement.Uri!);

            Assert.Multiple(() =>
            {
                Assert.That(set, Is.EqualTo(!lossyEasing));
                Assert.That(recoveredHolder.Transform.HasExpression, Is.EqualTo(!lossyEasing));
                Assert.That(recoveredHolder.Transform.GetKeyFrameAnimation(), Is.SameAs(animation));
                Assert.That(recoveredElement.SuppressedStorageSource, lossyEasing ? Is.Not.Null : Is.Null);
                Assert.That(
                    File.ReadAllBytes(recovered.ElementPath),
                    lossyEasing ? Is.EqualTo(recovered.OriginalBytes) : Is.Not.EqualTo(recovered.OriginalBytes)
                );
            });
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void SetPresenter(RectShape shape, PresenterKind kind)
    {
        switch (kind)
        {
            case PresenterKind.Brush:
                shape.Fill.Value = new BrushPresenter { Target = { Value = new SolidColorBrush(Colors.Red) } };
                break;
            case PresenterKind.Transform:
                shape.Transform.Value = new TransformPresenter { Target = { Value = new TranslateTransform() } };
                break;
            case PresenterKind.FilterEffect:
                shape.FilterEffect.Value = new FilterEffectPresenter { Target = { Value = new Blur() } };
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }

    private static PropertyEditorViewModel CreatePresenterEditor(RectShape shape, PresenterKind kind)
    {
        return kind switch
        {
            PresenterKind.Brush => new BrushEditorViewModel(
                new SimplePropertyAdapter<Brush?>((SimpleProperty<Brush?>)shape.Fill, shape)
            ),
            PresenterKind.Transform => new TransformEditorViewModel(
                new SimplePropertyAdapter<Transform?>((SimpleProperty<Transform?>)shape.Transform, shape)
            ),
            PresenterKind.FilterEffect => new FilterEffectEditorViewModel(
                new SimplePropertyAdapter<FilterEffect?>((SimpleProperty<FilterEffect?>)shape.FilterEffect, shape)
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
    }

    private static object? GetPresenterTarget(RectShape shape, PresenterKind kind)
    {
        return kind switch
        {
            PresenterKind.Brush => ((BrushPresenter)shape.Fill.Value!).Target.Value,
            PresenterKind.Transform => ((TransformPresenter)shape.Transform.Value!).Target.Value,
            PresenterKind.FilterEffect => ((FilterEffectPresenter)shape.FilterEffect.Value!).Target.Value,
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
    }

    private static void ClearPresenterTarget(PropertyEditorViewModel viewModel, PresenterKind kind)
    {
        switch (kind)
        {
            case PresenterKind.Brush:
                ((BrushEditorViewModel)viewModel).SetTarget(null);
                break;
            case PresenterKind.Transform:
                ((TransformEditorViewModel)viewModel).SetTarget(null);
                break;
            case PresenterKind.FilterEffect:
                ((FilterEffectEditorViewModel)viewModel).SetTarget(null);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }

    // Applies the template while the keyframe is being edited, and checks that only the keyframe's value changes.
    private static async Task<KeyFrame<T>> AssertApplyTemplateUpdatesOnlyTheEditingKeyFrame<T>(
        Func<EditorValueHolder, IProperty<T>> select,
        T currentValue,
        T keyFrameValue,
        Func<AnimatablePropertyAdapter<T>, PropertyEditorViewModel> createEditor,
        ICoreSerializable template,
        string templateName
    )
        where T : class?
    {
        await TestReset.ResetShellAsync();

        var holder = new EditorValueHolder();
        var property = (AnimatableProperty<T>)select(holder);
        property.Value = currentValue;
        var keyFrame = new KeyFrame<T> { Value = { Value = keyFrameValue } };
        property.SetKeyFrameAnimation(CreateAnimation(keyFrame));
        var element = new Element { Uri = new Uri("file:///editor-test.belm") };
        element.AddObject(holder);
        using var history = new HistoryScope(element);
        using PropertyEditorViewModel viewModel = createEditor(new AnimatablePropertyAdapter<T>(property, holder));
        viewModel.Accept(Services(element, history.History));
        viewModel.EditingKeyFrame.Value = keyFrame;

        bool applied = ((IObjectEditorCommands)viewModel).ApplyTemplate(
            ObjectTemplateItem.CreateFromInstance(template, templateName)
        );

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(property.Value, Is.SameAs(currentValue));
            Assert.That(keyFrame.Value.Value, Is.InstanceOf(template.GetType()));
        });
        return keyFrame;
    }

    // Saves the repaired element, then undoes the repair and saves again. The repair must change the file, and the
    // undo must bring back what could not be loaded (assertRestored checks it) and the file as it was read.
    private static void AssertRepairThenUndoRestoresBytes(
        Recovered recovered,
        HistoryManager history,
        Action assertRestored
    )
    {
        Element element = recovered.Element;
        CoreSerializer.StoreToUri(element, element.Uri!);
        byte[] repairedBytes = File.ReadAllBytes(recovered.ElementPath);
        bool undone = history.Undo();
        CoreSerializer.StoreToUri(element, element.Uri!);

        Assert.Multiple(() =>
        {
            Assert.That(repairedBytes, Is.Not.EqualTo(recovered.OriginalBytes));
            Assert.That(undone, Is.True);
            assertRestored();
            Assert.That(HoldsWhatWasRead(recovered.ElementPath, recovered.OriginalJson), Is.True);
        });
    }

    private static string CreateRoot()
    {
        string root = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"fallback-editor-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }

    // The element read back from a saved scene, with its file's path, JSON and bytes from before it was read.
    private sealed record Recovered(Element Element, string ElementPath, string OriginalJson, byte[] OriginalBytes);

    // Saves a scene whose one element holds obj, lets corrupt edit the element file and reads the scene back.
    private static Recovered StoreCorruptAndRestore(string root, EngineObject obj, Action<JsonObject> corrupt)
    {
        var sceneUri = new Uri(Path.Combine(root, "scene.scene"));
        string elementPath = Path.Combine(root, "element.belm");
        var element = new Element { Length = { Value = MediaTime.FromSeconds(1) }, Uri = new Uri(elementPath) };
        element.AddObject(obj);
        var scene = new Scene(64, 64, "Scene") { Uri = sceneUri };
        scene.Children.Add(element);
        CoreSerializer.StoreToUri(scene, sceneUri);

        JsonObject elementJson = JsonNode.Parse(File.ReadAllText(elementPath))!.AsObject();
        corrupt(elementJson);
        string originalJson = elementJson.ToJsonString();
        File.WriteAllText(elementPath, originalJson);
        byte[] originalBytes = File.ReadAllBytes(elementPath);
        return new Recovered(
            CoreSerializer.RestoreFromUri<Scene>(sceneUri).Children.Single(),
            elementPath,
            originalJson,
            originalBytes
        );
    }

    private static ServiceVisitor Services(Element element, HistoryManager history) =>
        new(
            (typeof(Element), element),
            (typeof(HistoryManager), history),
            (typeof(ExtensionProvider), TestShell.Extensions),
            (typeof(Beutl.Services.LibraryService), TestShell.Library),
            (typeof(Beutl.Editor.Services.ObjectTemplateService), TestShell.Templates)
        );

    private static RectShape CreateAnimatedShape()
    {
        var shape = new RectShape();
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 32 } });
        shape.Width.SetKeyFrameAnimation(animation);
        return shape;
    }

    private static NullableRecoveryHolder CreateTransformHolder()
    {
        var holder = new NullableRecoveryHolder();
        holder.Transform.Value = new DisplacementMapTranslateTransform();
        return holder;
    }

    private static void CorruptTheEasing(JsonObject json) =>
        FindObject(json, obj => obj.ContainsKey(nameof(KeyFrame.Easing)))![nameof(KeyFrame.Easing)] = MissingEasingType;

    private static void CorruptTheTransform(JsonObject json) =>
        json["Objects"]![0]!["Transform"]!["$type"] = "[Missing.Plugin]Missing.Namespace:MissingTransform";

    // Adds a copy of the first holder, with Ids of its own, and makes both transforms unreadable.
    private static void CorruptTwoTransforms(JsonObject json)
    {
        JsonArray objects = json["Objects"]!.AsArray();
        JsonObject second = objects[0]!.DeepClone().AsObject();
        second[nameof(CoreObject.Id)] = Guid.NewGuid().ToString();
        second["Transform"]![nameof(CoreObject.Id)] = Guid.NewGuid().ToString();
        objects.Add(second);
        foreach (JsonNode? holder in objects)
        {
            holder!["Transform"]!["$type"] = "[Missing.Plugin]Missing.Namespace:MissingTransform";
        }
    }

    private static JsonObject DrawableJson(JsonObject json) =>
        FindObject(json, obj => obj.ContainsKey(nameof(DrawableTextureSource.Drawable)))![
            nameof(DrawableTextureSource.Drawable)
        ]!.AsObject();

    private const string MissingEasingType = "[Missing.Assembly]Missing.Namespace:MissingEasing";

    // Gives the object that objectJson describes an animation of its float property propertyName whose keyframe
    // easing type is missing. Recovery keeps the file of an element that holds one, so the tests of repairs use it
    // now that an object whose type is missing no longer protects its element.
    private static void AddUnreadableEasing<T>(JsonObject objectJson, string propertyName)
        where T : EngineObject, new()
    {
        var obj = new T();
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 1 } });
        obj.Properties.Single(property => property.Name == propertyName).SetKeyFrameAnimation(animation);
        JsonObject animationJson = CoreSerializer.SerializeToJsonObject(obj)["Animations"]![propertyName]!
            .DeepClone()
            .AsObject();
        animationJson[nameof(IKeyFrameAnimation.KeyFrames)]![0]![nameof(KeyFrame.Easing)] = MissingEasingType;
        objectJson["Animations"]![propertyName] = animationJson;
    }

    // A new T whose float property propertyName has a keyframe whose easing could not be read.
    private static T CreateWithUnreadableEasing<T>(string propertyName)
        where T : EngineObject, new()
    {
        JsonObject json = CoreSerializer.SerializeToJsonObject(new T());
        AddUnreadableEasing<T>(json, propertyName);
        return (T)CoreSerializer.DeserializeFromJsonObject(json, typeof(T));
    }

    // Whether the element file holds what it held when it was read: a fallback saves the JSON it was read from,
    // and everything else is saved as it was loaded.
    private static bool HoldsWhatWasRead(string elementPath, string originalJson)
    {
        return JsonNode.DeepEquals(JsonNode.Parse(File.ReadAllText(elementPath)), JsonNode.Parse(originalJson));
    }

    public enum PresenterKind
    {
        Brush,
        Transform,
        FilterEffect,
    }

    public enum AnimationDiscardKind
    {
        RemoveKeyFrame,
        RemoveAnimation,
    }
}
