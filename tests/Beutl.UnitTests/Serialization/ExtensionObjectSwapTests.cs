using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.IO;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.UnitTests.Serialization;

// Reloading an extension swaps its objects in the open scenes for fallbacks and back (b-editor/beutl#5384).
public class ExtensionObjectSwapTests
{
    // Each test has its own extension, as a build left loaded by one would take the type names of another.
    private const string SwappedName = "Beutl.UnitTests.SwapProbe";
    private const string CollectedName = "Beutl.UnitTests.CollectProbe";
    private const string FailingName = "Beutl.UnitTests.FailingProbe";

    [Test]
    public void An_extension_effect_becomes_a_fallback_and_comes_back_as_the_newer_build()
    {
        Type older = DefineEffectBuild(SwappedName);
        var grouped = (FilterEffect)Activator.CreateInstance(older)!;
        var held = (FilterEffect)Activator.CreateInstance(older)!;
        var blur = new Blur();
        var shape = new RectShape();
        var group = (FilterEffectGroup)shape.FilterEffect.Value!;
        group.Children.Add(blur);
        group.Children.Add(grouped);
        var other = new RectShape { FilterEffect = { Value = held } };
        var pointers = new EffectPointers { Targets = { new Reference<FilterEffect>(grouped) } };
        object[] roots = [shape, other, pointers];
        Guid groupedId = grouped.Id.Value;
        Guid heldId = held.Id.Value;
        TypeUnloadNotifier.NotifyUnloading([older]);

        ObjectSwapResult takenOut = ExtensionObjectSwap.TakeOut(roots, type => type.Assembly == older.Assembly);

        Assert.Multiple(() =>
        {
            Assert.That(takenOut.Swapped.Select(swap => swap.Old), Is.EquivalentTo(new[] { grouped, held }));
            Assert.That(takenOut.Left, Is.Empty);
            Assert.That(
                takenOut.ChangedRoots,
                Is.EqualTo(roots),
                "The pointers changed through their reference alone."
            );
            Assert.That(group.Children[0], Is.SameAs(blur), "Built-in objects stay as they are.");
            Assert.That(group.Children[1], Is.TypeOf<FallbackFilterEffect>());
            Assert.That(group.Children[1].Id.Value, Is.EqualTo(groupedId), "Agents refer to objects by Id.");
            Assert.That(other.FilterEffect.Value, Is.TypeOf<FallbackFilterEffect>());
            Assert.That(other.FilterEffect.Value!.Id.Value, Is.EqualTo(heldId));
            Assert.That(pointers.Targets[0].Value, Is.SameAs(group.Children[1]), "A reference follows the swap.");
        });

        Type newer = DefineEffectBuild(SwappedName);
        ObjectSwapResult putBack = ExtensionObjectSwap.PutBack(roots, type => type.Assembly == newer.Assembly);

        Assert.Multiple(() =>
        {
            Assert.That(putBack.Swapped, Has.Count.EqualTo(2));
            Assert.That(putBack.Left, Is.Empty);
            Assert.That(group.Children[0], Is.SameAs(blur));
            Assert.That(group.Children[1], Is.TypeOf(newer));
            Assert.That(group.Children[1].Id.Value, Is.EqualTo(groupedId));
            Assert.That(other.FilterEffect.Value, Is.TypeOf(newer));
            Assert.That(other.FilterEffect.Value!.Id.Value, Is.EqualTo(heldId));
            Assert.That(pointers.Targets[0].Value, Is.SameAs(group.Children[1]));
        });
    }

    // An object the extension fails to write stays where it is, and the rest of the swap goes on.
    [Test]
    public void An_object_that_fails_to_write_stays_and_the_others_swap()
    {
        Type build = DefineEffectBuild(FailingName);
        var failing = new FailingEffect();
        var swappable = (FilterEffect)Activator.CreateInstance(build)!;
        var shape = new RectShape();
        var group = (FilterEffectGroup)shape.FilterEffect.Value!;
        group.Children.Add(failing);
        group.Children.Add(swappable);
        TypeUnloadNotifier.NotifyUnloading([build]);

        ObjectSwapResult result = ExtensionObjectSwap.TakeOut([shape], type =>
            type == typeof(FailingEffect) || type.Assembly == build.Assembly
        );

        Assert.Multiple(() =>
        {
            Assert.That(result.Left, Is.EqualTo(new[] { failing }));
            Assert.That(result.Swapped.Single().Old, Is.SameAs(swappable));
            Assert.That(group.Children[0], Is.SameAs(failing));
            Assert.That(group.Children[1], Is.TypeOf<FallbackFilterEffect>());
        });
    }

    // A fallback read from an element file keeps its paths relative to that file, and comes back with them.
    [Test]
    public void A_fallback_with_a_path_relative_to_its_file_comes_back()
    {
        string folder = Path.Combine(Path.GetTempPath(), $"beutl-swap-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(folder, "media"));
        string file = Path.Combine(folder, "media", "data.bin");
        File.WriteAllBytes(file, [1, 2, 3]);
        try
        {
            JsonObject json = CoreSerializer.SerializeToJsonObject(new FileEffect());
            json[nameof(FileEffect.Data)] = "media/data.bin";
            var fallback = new FallbackFilterEffect { Json = json };
            var shape = new RectShape();
            ((FilterEffectGroup)shape.FilterEffect.Value!).Children.Add(fallback);
            var element = new Element { Uri = UriHelper.CreateFromPath(Path.Combine(folder, "element.belm")) };
            element.Objects.Add(shape);

            ObjectSwapResult putBack = ExtensionObjectSwap.PutBack([element], type => type == typeof(FileEffect));

            Assert.That(putBack.Left, Is.Empty);
            var restored = (FileEffect)((FilterEffectGroup)shape.FilterEffect.Value!).Children.Single();
            Assert.That(restored.Data.Value!.Uri.LocalPath, Is.EqualTo(file));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // Nothing in the graph holds an object of the old build once it is taken out, so its assembly can be collected. A
    // reference expression that resolved one forgets it, even under a node port, as a scene that is not rendered would
    // not evaluate it again to find that the object left (b-editor/beutl#5404).
    [Test]
    public void Taking_an_extension_out_lets_its_build_be_collected()
    {
        var shape = new RectShape();
        var pointers = new EffectPointers();
        object[] roots = [shape, pointers];
        WeakReference build = TakeOutAnEffectOfANewBuild(roots);

        for (int i = 0; build.IsAlive && i < 10; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        var lookup = new ExpressionContext(MediaTime.Zero, pointers.Linked, new PropertyLookup(shape));
        Assert.Multiple(() =>
        {
            Assert.That(build.IsAlive, Is.False);
            Assert.That(
                ((FilterEffectGroup)shape.FilterEffect.Value!).Children.Single(),
                Is.TypeOf<FallbackFilterEffect>()
            );
            Assert.That(
                pointers.Linked.Expression!.Evaluate(lookup),
                Is.TypeOf<FallbackFilterEffect>(),
                "The reference resolves the replacement by its Id."
            );
        });
        GC.KeepAlive(roots);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference TakeOutAnEffectOfANewBuild(object[] roots)
    {
        Type build = DefineEffectBuild(CollectedName);
        var effect = (FilterEffect)Activator.CreateInstance(build)!;
        var shape = (RectShape)roots[0];
        var pointers = (EffectPointers)roots[1];
        ((FilterEffectGroup)shape.FilterEffect.Value!).Children.Add(effect);
        pointers.Targets.Add(new Reference<FilterEffect>(effect));
        var lookup = new ExpressionContext(MediaTime.Zero, pointers.Linked, new PropertyLookup(shape));
        var linked = new ReferenceExpression<FilterEffect?>(effect.Id.Value);
        var covered = new ReferenceExpression<FilterEffect?>(effect.Id.Value);
        Assert.That(linked.Evaluate(lookup), Is.SameAs(effect));
        Assert.That(covered.Evaluate(lookup), Is.SameAs(effect));
        pointers.Linked.Expression = linked;
        // A connected port covers the expression it replaced, which is no longer evaluated.
        pointers.Covered.Expression = (
            (IReplacingExpression<FilterEffect?>)new NodePortExpression<FilterEffect?>()
        ).WithReplaced(covered);
        TypeUnloadNotifier.NotifyUnloading([build]);
        ExtensionObjectSwap.TakeOut(roots, type => type.Assembly == build.Assembly);
        return new WeakReference(build.Assembly);
    }

    // One build of an extension: a collectible assembly with an effect, which each call defines anew under the same
    // name. It derives from a built-in effect, which leaves nothing abstract to emit.
    private static Type DefineEffectBuild(string name)
    {
        AssemblyBuilder assembly = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName(name),
            AssemblyBuilderAccess.RunAndCollect
        );
        ModuleBuilder module = assembly.DefineDynamicModule(name);
        TypeBuilder type = module.DefineType(
            "Probe.Effect",
            TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.Sealed,
            typeof(ColorShift)
        );
        ConstructorInfo baseConstructor = typeof(ColorShift).GetConstructor(
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            Type.EmptyTypes
        )!;
        ILGenerator il = type.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, Type.EmptyTypes)
            .GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, baseConstructor);
        il.Emit(OpCodes.Ret);
        return type.CreateType();
    }

    [SuppressResourceClassGeneration]
    private sealed class EffectPointers : EngineObject
    {
        public EffectPointers() => ScanProperties<EffectPointers>();

        public IListProperty<Reference<FilterEffect>> Targets { get; } = Property.CreateList<Reference<FilterEffect>>();

        public IExpressionProperty<FilterEffect?> Linked { get; } = Property.CreateExpression<FilterEffect?>();

        public IExpressionProperty<FilterEffect?> Covered { get; } = Property.CreateExpression<FilterEffect?>();
    }

    // Throws when written to JSON, though a serialization visitor can still walk it.
    [SuppressResourceClassGeneration]
    private sealed class FailingEffect : ColorShift
    {
        public override void Serialize(ICoreSerializationContext context)
        {
            if (context is not CoreSerializer.VisitorContext)
                throw new InvalidOperationException("The extension failed.");
            base.Serialize(context);
        }
    }

    [SuppressResourceClassGeneration]
    private sealed class FileEffect : ColorShift
    {
        public FileEffect() => ScanProperties<FileEffect>();

        public IProperty<IFileSource?> Data { get; } = Property.CreateValue<IFileSource?>(null);
    }
}
