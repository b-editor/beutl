using Avalonia.Headless.NUnit;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Audio;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.SceneInputs.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.HeadlessUITests;

// The inputs of a scene in the panel of several selected placements of it.
[TestFixture]
[NonParallelizable]
public sealed class SeveralPlacementsInputTests
{
    [AvaloniaTest]
    public async Task An_edit_reaches_every_placement_in_one_undo_step()
    {
        using Host host = await Host.OpenAsync(3);
        host.AddInput("Width", host.Bar.Width);
        host.AddInput("Height", host.Bar.Height);
        // In another order than the scene has them, so their places do not tell what they are for.
        host.Give(1, "Height", bar => bar.Height.Value = 70);
        host.Give(1, "Width", bar => bar.Width.Value = 150);
        host.Select();
        Assert.Multiple(() =>
        {
            Assert.That(host.Names, Is.EqualTo(new[] { "Width", "Height" }));
            Assert.That(host.Field("Width").ValueDifference.Value, Does.Contain("150"));
            Assert.That(host.IsChanged("Width"), Is.True, "One of them differs from the scene.");
        });
        int steps = host.Editor.HistoryManager.UndoCount;

        NumberEditorViewModel<float> field = host.Field("Width");
        field.SetCurrentValueAndGetCoerced(200);
        Assert.That(host.Widths, Is.EqualTo(new[] { 200f, 200f, 200f }), "A drag shows on each.");
        field.SetValue(100, 250);
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(host.Widths, Is.EqualTo(new[] { 250f, 250f, 250f }));
            Assert.That(host.Placements.Select(placement => placement.InputValues.Count), Is.EqualTo(new[] { 1, 2, 1 }));
            Assert.That(host.ValueOf(1, "Height")!.Height.Value, Is.EqualTo(70));
            Assert.That(((RectShape)host.Scene.Inputs[0].Holder.Value!).Width.Value, Is.EqualTo(100), "The scene keeps its value.");
            Assert.That(host.Field("Width").ValueDifference.Value, Is.Null);
            Assert.That(host.Editor.HistoryManager.UndoCount, Is.EqualTo(steps + 1));
        });

        host.Editor.HistoryManager.Undo();
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(host.Widths, Is.EqualTo(new[] { 100f, 150f, 100f }));
            Assert.That(host.Placements.Select(placement => placement.InputValues.Count), Is.EqualTo(new[] { 0, 2, 0 }));
            Assert.That(host.Field("Width").Value.Value, Is.EqualTo(100));
        });
        host.Editor.HistoryManager.Redo();
        Assert.That(host.Widths, Is.EqualTo(new[] { 250f, 250f, 250f }));
    }

    [AvaloniaTest]
    public async Task Every_placement_goes_back_to_the_value_of_the_scene([Values] bool shownIsChanged)
    {
        using Host host = await Host.OpenAsync(2);
        host.AddInput("Width", host.Bar.Width);
        host.AddInput("Height", host.Bar.Height);
        host.Give(1, "Height", bar => bar.Height.Value = 70);
        host.Give(1, "Width", bar => bar.Width.Value = 150);
        if (shownIsChanged) host.Give(0, "Width", bar => bar.Width.Value = 90);
        host.Select();
        int steps = host.Editor.HistoryManager.UndoCount;

        host.Commands("Width").Revert();
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(host.Widths, Is.EqualTo(new[] { 100f, 100f }));
            Assert.That(host.ValueOf(1, "Height")!.Height.Value, Is.EqualTo(70), "Another input keeps its value.");
            Assert.That(host.IsChanged("Width"), Is.False);
            Assert.That(host.Editor.HistoryManager.UndoCount, Is.EqualTo(steps + 1));
        });

        host.Editor.HistoryManager.Undo();
        HeadlessTestHelpers.Settle();
        Assert.That(host.Widths, Is.EqualTo(new[] { shownIsChanged ? 90f : 100f, 150f }));
    }

    [AvaloniaTest]
    public async Task A_preview_that_ends_where_it_began_leaves_each_placement_as_it_was([Values(0, 1)] int changed, [Values(100f, 150f)] float value)
    {
        using Host host = await Host.OpenAsync(3);
        host.AddInput("Width", host.Bar.Width);
        host.Give(changed, "Width", bar => bar.Width.Value = value);
        host.Select();
        int steps = host.Editor.HistoryManager.UndoCount;
        float[] widths = host.Widths;
        float shown = widths[0];

        NumberEditorViewModel<float> field = host.Field("Width");
        field.SetCurrentValueAndGetCoerced(180);
        field.SetCurrentValueAndGetCoerced(190);
        field.SetValue(shown, shown);
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(host.Placements.Select(placement => placement.InputValues.Count), Is.EqualTo(new[] { 1 - changed, changed, 0 }));
            Assert.That(host.Widths, Is.EqualTo(widths));
            Assert.That(host.Editor.HistoryManager.UndoCount, Is.EqualTo(steps));
        });
    }

    [AvaloniaTest]
    public async Task Keyframes_stay_at_their_times_in_each_placement()
    {
        using Host host = await Host.OpenAsync(2);
        var movement = new KeyFrameAnimation<float>();
        foreach ((double time, float value) in new[] { (0d, 100f), (2d, 300f) })
            movement.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(time) }, Value = { Value = value }, Easing = { Value = new LinearEasing() } });
        host.Bar.Width.SetKeyFrameAnimation(movement);
        host.AddInput("Width", host.Bar.Width);
        host.Editor.GetRequiredService<IEditorClock>().Seek(MediaTime.FromSeconds(2));
        host.Select();

        host.Field("Width").SetValue(300, 500);
        HeadlessTestHelpers.Settle();

        Assert.That(host.Placements.Select((_, i) => host.ValueOf(i, "Width")!.Width.GetKeyFrameAnimation()!.KeyFrames
            .Select(key => (key.KeyTime.Value.ToSeconds(), ((KeyFrame<float>)key).Value.Value))), Is.All.EqualTo(new[] { (0d, 100f), (2d, 500f) }));
    }

    // The values lie in each list in the order in which they were given, and those of a color and of a size are held by
    // objects of other types.
    [AvaloniaTest]
    public async Task Every_input_has_its_field_wherever_each_placement_has_its_value([Values] bool otherHasOneToo)
    {
        using Host host = await Host.OpenAsync(2);
        host.AddInput("Width", host.Bar.Width);
        host.AddInput("Color", ((SolidColorBrush)host.Bar.Fill.Value!).Color);
        host.Give(1, "Width", bar => bar.Width.Value = 150);
        host.Elements[1].IsLocked.Value = !otherHasOneToo;
        host.Select();
        host.ColorField.SetValue(Colors.White, Colors.Red);
        host.Elements[1].IsLocked.Value = false;
        Assert.That(host.Placements.Select(placement => placement.InputValues.Count), Is.EqualTo(new[] { 1, otherHasOneToo ? 2 : 1 }));

        host.Open();
        Assert.That(host.Names, Is.EqualTo(new[] { "Width", "Color" }));
        host.ColorField.SetValue(Colors.Red, Colors.Blue);
        HeadlessTestHelpers.Settle();
        Assert.That(
            host.Placements.Select(placement => placement.InputValues.Select(value => value.Holder.Value).OfType<SolidColorBrush>().Single().Color.Value),
            Is.All.EqualTo(Colors.Blue));
    }

    [AvaloniaTest]
    public async Task A_keyframe_edited_outside_the_panel_is_that_of_the_same_input()
    {
        using Host host = await Host.OpenAsync(2);
        host.AddInput("Width", host.Bar.Width);
        host.AddInput("Height", host.Bar.Height);
        host.Give(0, "Width", bar => Animate(bar.Width));
        host.Give(1, "Height", bar => Animate(bar.Height));
        host.Give(1, "Width", bar => Animate(bar.Width));
        host.Select();

        // As the graph editor does with what the panel shows.
        FirstKey((IProperty<float>)host.Field("Width").EngineProperties.Single()).Value.Value = 40;
        host.Editor.HistoryManager.Commit("test edit");
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(host.Placements.Select((_, i) => FirstKey(host.ValueOf(i, "Width")!.Width).Value.Value), Is.All.EqualTo(40));
            Assert.That(FirstKey(host.ValueOf(1, "Height")!.Height).Value.Value, Is.EqualTo(100));
        });

        static void Animate(IProperty<float> property)
        {
            var animation = new KeyFrameAnimation<float>();
            animation.KeyFrames.Add(new KeyFrame<float> { Value = { Value = 100 }, Easing = { Value = new LinearEasing() } });
            property.SetKeyFrameAnimation(animation);
        }

        static KeyFrame<float> FirstKey(IProperty<float> property) => (KeyFrame<float>)property.GetKeyFrameAnimation()!.KeyFrames[0];
    }

    [AvaloniaTest]
    public async Task Only_placements_of_the_same_scene_have_inputs_in_common()
    {
        using Host host = await Host.OpenAsync(2);
        host.AddInput("Width", host.Bar.Width);
        var other = new Scene(640, 360, "Other") { Uri = new Uri(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.scene")) };
        host.Editor.Scene.FindHierarchicalParent<Project>()!.Items.Add(other);
        IExpressionProperty<Scene?> reference = host.Placements[1].ReferencedScene;
        reference.Expression = Expression.CreateReference<Scene?>(other.Id.Value);
        host.Editor.HistoryManager.Commit("test setup");
        host.Select();
        Assert.That(host.Names, Is.Empty);

        reference.Expression = Expression.CreateReference<Scene?>(host.Scene.Id.Value);
        host.Editor.HistoryManager.Commit("test setup");
        HeadlessTestHelpers.Settle();
        Assert.That(host.Names, Is.EqualTo(new[] { "Width" }));
    }

    [AvaloniaTest]
    public async Task A_locked_placement_keeps_its_value()
    {
        using Host host = await Host.OpenAsync(3);
        host.AddInput("Width", host.Bar.Width);
        host.Elements[0].IsLocked.Value = true;
        host.Select();

        host.Field("Width").SetValue(100, 250);
        HeadlessTestHelpers.Settle();
        Assert.That(host.Widths, Is.EqualTo(new[] { 100f, 250f, 250f }));
    }

    // The fields of these write to what they show, which the other placements take from there. None has a value of its own yet.
    [AvaloniaTest]
    public async Task A_list_and_a_file_of_a_library_reach_every_placement()
    {
        using Host host = await Host.OpenAsync(2);
        var pen = new Pen { DashArray = { Value = [2, 1] } };
        var lut = new LutEffect();
        host.Bar.Pen.Value = pen;
        host.Bar.FilterEffect.Value = lut;
        var plain = new Pen { DashArray = { Value = [] } };
        host.AddToScene(new RectShape { Pen = { Value = plain } });
        host.AddInput("Dashes", pen.DashArray);
        host.AddInput("LUT", lut.Source);
        host.AddInput("No dashes", plain.DashArray);
        host.Select();

        host.FieldOf<ListEditorViewModel<float>>("No dashes").Reset();
        HeadlessTestHelpers.Settle();
        Assert.That(host.Placements.Select(placement => placement.InputValues.Count), Is.All.Zero, "There was nothing to clear.");

        host.FieldOf<ListEditorViewModel<float>>("Dashes").AddItem(5);
        HeadlessTestHelpers.Settle();
        Assert.That(Dashes(), Is.All.EqualTo(new[] { 2f, 1f, 5f }));
        Assert.That(((Pen)host.Scene.Inputs[0].Holder.Value!).DashArray.Value, Is.EqualTo(new[] { 2f, 1f }), "The scene keeps its own list.");

        host.Editor.HistoryManager.Undo();
        host.Editor.HistoryManager.Redo();
        Assert.That(Dashes(), Is.All.EqualTo(new[] { 2f, 1f, 5f }));
        host.Editor.HistoryManager.Undo();
        HeadlessTestHelpers.Settle();
        Assert.That(host.Placements.Select(placement => placement.InputValues.Count), Is.All.Zero);

        ListEditorViewModel<float> list = host.FieldOf<ListEditorViewModel<float>>("Dashes");
        list.IsExpanded.Value = true;
        var first = (NumberEditorViewModel<float>)list.Items[0].Context!;
        int steps = host.Editor.HistoryManager.UndoCount;
        first.SetCurrentValueAndGetCoerced(7);
        Assert.That(Dashes(), Is.All.EqualTo(new[] { 7f, 1f }), "A drag shows on each.");
        first.SetCurrentValueAndGetCoerced(2);
        first.SetValue(2, 2);
        HeadlessTestHelpers.Settle();
        Assert.That(host.Placements.Select(placement => placement.InputValues.Count), Is.All.Zero, "It ended where it began.");
        Assert.That(host.Editor.HistoryManager.UndoCount, Is.EqualTo(steps));

        first.SetValue(2, 7);
        HeadlessTestHelpers.Settle();
        Assert.That(Dashes(), Is.All.EqualTo(new[] { 7f, 1f }));

        string path = Path.ChangeExtension(host.Scene.Uri!.LocalPath, ".cube");
        await File.WriteAllTextAsync(path, "LUT_1D_SIZE 2\n0 0 0\n1 1 1\n");
        var file = new CubeSource();
        file.ReadFrom(new Uri(path));
        host.FieldOf<CubeSourceEditorViewModel>("LUT").SetValueAndCommit(null, file);
        HeadlessTestHelpers.Settle();
        Assert.That(
            host.Placements.Select(placement => placement.InputValues.Select(value => value.Holder.Value).OfType<LutEffect>().Single().Source.Value?.Uri),
            Is.All.EqualTo(file.Uri));

        float[][] Dashes() => [.. host.Placements.Select(
            placement => placement.InputValues.Select(value => value.Holder.Value).OfType<Pen>().Single().DashArray.Value!.ToArray())];
    }

    [AvaloniaTest]
    public async Task Placed_sounds_are_edited_together_too()
    {
        using Host host = await Host.OpenAsync(2, () => new SceneSound());
        var sound = new SourceSound();
        host.AddToScene(sound);
        host.AddInput("Volume", sound.Gain);
        host.Select();

        host.Field("Volume").SetValue(100, 40);
        HeadlessTestHelpers.Settle();
        Assert.That(host.Placements.Select(placement => ((SourceSound)placement.InputValues.Single().Holder.Value!).Gain.Value), Is.All.EqualTo(40));
    }

    // The property tab with placements of one scene, each 3 s after the one before.
    private sealed class Host : IDisposable
    {
        private ElementPropertyTabViewModel? _tab;

        private Host(EditViewModel editor, Scene scene, RectShape bar, Element[] elements)
        {
            Editor = editor;
            Scene = scene;
            Bar = bar;
            Elements = elements;
            Placements = [.. elements.Select(element => (IScenePlacement)element.Objects.Single())];
        }

        public EditViewModel Editor { get; }

        // The scene that is placed.
        public Scene Scene { get; }

        public RectShape Bar { get; }

        public Element[] Elements { get; }

        public IScenePlacement[] Placements { get; }

        // As each placement shows them.
        public float[] Widths => [.. Placements.Select((_, i) => (ValueOf(i, "Width") ?? (RectShape)Scene.Inputs[0].Holder.Value!).Width.Value)];

        public string?[] Names => [.. Fields.Select(item => item.RowName)];

        private IEnumerable<PropertyEditorViewModel> Fields
            => _tab!.Items[0].Fields.Sections.OfType<PlacedSceneInputsSectionViewModel>().SelectMany(section => section.Fields).Cast<PropertyEditorViewModel>();

        public static async Task<Host> OpenAsync(int count, Func<EngineObject>? create = null)
        {
            await TestReset.ResetShellAsync();
            (Project project, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("outer", duration: MediaTime.FromSeconds(20));
            var bar = new RectShape();
            var scene = new Scene(640, 360, "Card")
            {
                Uri = new Uri(Path.Combine(Path.GetDirectoryName(project.Uri!.LocalPath)!, $"{Guid.NewGuid():N}.scene")),
                Duration = { Value = MediaTime.FromSeconds(3) },
            };
            project.Items.Add(scene);
            var elements = new Element[count];
            for (int i = 0; i < count; i++)
            {
                EngineObject content = create?.Invoke() ?? new SceneDrawable();
                ((IScenePlacement)content).ReferencedScene.Expression = Expression.CreateReference<Scene?>(scene.Id.Value);
                elements[i] = (await TestShell.AddElementAsync(editor, () => content, MediaTime.FromSeconds(3 * i), MediaTime.FromSeconds(3))).Elements.Single();
            }

            var host = new Host(editor, scene, bar, elements);
            host.AddToScene(bar);
            return host;
        }

        public void AddToScene(EngineObject content)
        {
            var element = new Element { Length = { Value = MediaTime.FromSeconds(3) }, ZIndex = { Value = Scene.Children.Count } };
            element.AddObject(content);
            Scene.Children.Add(element);
        }

        public void AddInput(string name, IProperty property)
        {
            SceneInput input = SceneInputOperations.Create(Scene, [property], MediaTime.Zero);
            input.Name.Value = name;
            SceneInputOperations.Link(input, [property]);
        }

        public void Give(int placement, string name, Action<RectShape> set)
        {
            SceneInput input = Scene.Inputs.Single(item => item.Name.Value == name);
            var value = new SceneInputValue { InputId = { Value = input.Id.Value } };
            value.PropertyNames.AddRange(input.PropertyNames);
            var holder = new RectShape();
            set(holder);
            value.Holder.Value = holder;
            Placements[placement].InputValues.Add(value);
        }

        // The value that the placement has of its own.
        public RectShape? ValueOf(int placement, string name)
        {
            SceneInput input = Scene.Inputs.Single(item => item.Name.Value == name);
            return (RectShape?)Placements[placement].InputValues.SingleOrDefault(value => value.InputId.Value == input.Id.Value)?.Holder.Value;
        }

        public void Select()
        {
            Editor.HistoryManager.Commit("test setup");
            var selection = Editor.GetRequiredService<IEditorSelection>();
            selection.Select(Elements[0]);
            foreach (Element element in Elements.Skip(1))
                selection.SelectedElements.Add(element);
            Open();
        }

        // Opens the panel, anew where it is open.
        public void Open()
        {
            _tab?.Dispose();
            _tab = new ElementPropertyTabViewModel(Editor);
            _tab.Element.Value = Elements[0];
            HeadlessTestHelpers.Settle();
            Assert.That(_tab.MultipleElements.Value?.Elements, Is.EqualTo(Elements));
        }

        // The panel makes its fields anew when what it shows changes, so this looks each time.
        public NumberEditorViewModel<float> Field(string name) => (NumberEditorViewModel<float>)Fields.Single(field => field.RowName == name);

        public T FieldOf<T>(string name) => (T)(object)Fields.Single(field => field.RowName == name);

        public ColorEditorViewModel ColorField => (ColorEditorViewModel)Fields.Single(item => item.RowName == "Color");

        public IPlacedSceneInputCommands Commands(string name) => Field(name).GetService<IPlacedSceneInputCommands>()!;

        public bool IsChanged(string name) => Commands(name).IsChanged.Value;

        public void Dispose() => _tab?.Dispose();
    }
}
