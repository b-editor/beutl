using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Avalonia.Headless.NUnit;
using Beutl.Editor.Services;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.HeadlessUITests;

// Reloading an extension swaps its objects in the open scenes while the editor stays open: the selection follows the
// swap, and the undo history, whose operations hold the old objects, is cleared so the old build can go
// (b-editor/beutl#5384).
[TestFixture, NonParallelizable]
public sealed class ExtensionObjectSwapEditorTests
{
    private const string BuildName = "Beutl.HeadlessUITests.SwapProbe";
    private const string GestureBuildName = "Beutl.HeadlessUITests.GestureSwapProbe";

    [AvaloniaTest]
    public async Task An_open_editor_keeps_the_selection_and_lets_the_old_build_go()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("extension-object-swap");
        IEditorSelection selection = editor.GetRequiredService<IEditorSelection>();
        (WeakReference older, Guid id) = await AddAndTakeOutAnEffectAsync(editor);

        Assert.Multiple(() =>
        {
            Assert.That(selection.SelectedObject.Value, Is.TypeOf<FallbackFilterEffect>());
            Assert.That(selection.SelectedObject.Value!.Id.Value, Is.EqualTo(id));
            Assert.That(editor.HistoryManager.UndoCount, Is.Zero);
        });
        Assert.That(await IsCollectedAsync(older), Is.True, "The old build must go while the editor stays open.");

        Type newer = DefineEffectBuild(BuildName);
        LoadedSceneSwapResult putBack = await LoadedSceneObjectSwap.PutBackAsync(TestShell.Editor, type =>
            type.Assembly == newer.Assembly
        );
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(putBack.Objects.Swapped, Has.Count.EqualTo(1));
            Assert.That(selection.SelectedObject.Value, Is.TypeOf(newer));
            Assert.That(selection.SelectedObject.Value!.Id.Value, Is.EqualTo(id));
            Assert.That(Effects(scene).Single(), Is.SameAs(selection.SelectedObject.Value));
            Assert.That(editor.HistoryManager.UndoCount, Is.Zero);
        });
        TypeUnloadNotifier.NotifyUnloading([newer]);
    }

    // A history cannot be cleared during a gesture, so the swap waits for it to end.
    [AvaloniaTest]
    public async Task A_swap_waits_for_a_gesture_to_end()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("extension-object-swap-gesture");
        Type build = DefineEffectBuild(GestureBuildName);
        await TestShell.AddElementAsync(
            editor,
            () =>
            {
                var shape = new RectShape();
                ((FilterEffectGroup)shape.FilterEffect.Value!).Children.Add(
                    (FilterEffect)Activator.CreateInstance(build)!
                );
                return shape;
            },
            MediaTime.Zero,
            MediaTime.FromSeconds(2)
        );
        TypeUnloadNotifier.NotifyUnloading([build]);

        Task<LoadedSceneSwapResult> swap;
        using (editor.HistoryManager.BeginEdit())
        {
            swap = LoadedSceneObjectSwap.TakeOutAsync(TestShell.Editor, type => type.Assembly == build.Assembly);
            HeadlessTestHelpers.Settle();
            Assert.That(swap.IsCompleted, Is.False);
        }

        LoadedSceneSwapResult result = await swap.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Multiple(() =>
        {
            Assert.That(result.Objects.Swapped, Has.Count.EqualTo(1));
            Assert.That(result.HistoryCleared, Is.EqualTo(new[] { editor }));
        });
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<(WeakReference Build, Guid Id)> AddAndTakeOutAnEffectAsync(EditViewModel editor)
    {
        Type older = DefineEffectBuild(BuildName);
        var effect = (FilterEffect)Activator.CreateInstance(older)!;
        await TestShell.AddElementAsync(
            editor,
            () =>
            {
                var shape = new RectShape();
                ((FilterEffectGroup)shape.FilterEffect.Value!).Children.Add(effect);
                return shape;
            },
            MediaTime.Zero,
            MediaTime.FromSeconds(2)
        );
        editor.GetRequiredService<IEditorSelection>().Select(effect);
        HeadlessTestHelpers.Settle();
        Assert.That(
            editor.HistoryManager.UndoCount,
            Is.Positive,
            "The history must hold the effect, or the test proves less."
        );

        TypeUnloadNotifier.NotifyUnloading([older]);
        LoadedSceneSwapResult takenOut = await LoadedSceneObjectSwap.TakeOutAsync(TestShell.Editor, type =>
            type.Assembly == older.Assembly
        );
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(takenOut.Objects.Swapped.Single().Old, Is.SameAs(effect));
            Assert.That(takenOut.HistoryCleared, Is.EqualTo(new[] { editor }));
        });
        return (new WeakReference(older.Assembly), effect.Id.Value);
    }

    private static IEnumerable<FilterEffect> Effects(Scene scene) =>
        scene
            .Children.SelectMany(element => element.Objects)
            .OfType<RectShape>()
            .SelectMany(shape => ((FilterEffectGroup)shape.FilterEffect.Value!).Children);

    private static async Task<bool> IsCollectedAsync(WeakReference reference)
    {
        for (int i = 0; reference.IsAlive && i < 10; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            await Task.Delay(50);
            HeadlessTestHelpers.Settle();
        }

        return !reference.IsAlive;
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
        ConstructorInfo baseConstructor = typeof(ColorShift).GetConstructor(Type.EmptyTypes)!;
        ILGenerator il = type.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, Type.EmptyTypes)
            .GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, baseConstructor);
        il.Emit(OpCodes.Ret);
        return type.CreateType();
    }
}
