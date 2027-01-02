using Beutl.Animation;
using Beutl.Audio;
using Beutl.Composition;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor.Services;

// A name with a job below it and a line beside them, from 2 s on, over a video.
[TestFixture]
public sealed class SceneCollectionServiceTests
{
    private readonly EditorConfig _configuration = new();
    private SceneHistoryHarness _harness = null!;
    private Project _project = null!;
    private ProjectScenes _scenes = null!;
    private SceneCollectionService _service = null!;
    private Element _video = null!;
    private Element _line = null!;
    private Element _name = null!;
    private Element _job = null!;

    private Scene Scene => _harness.Scene;

    [SetUp]
    public void SetUp()
    {
        _harness = new SceneHistoryHarness("scene-collection", MediaTime.Zero, Seconds(20));
        _project = new Project { Items = { Scene } };
        _ = new BeutlApplication { Projects = { _project } };
        _scenes = new ProjectScenes(_project, _harness.BasePath);
        _service = new SceneCollectionService(_harness.History, _configuration, TestMediaHelper.CreateRegistry(), _scenes);
        _video = Add("店内", new SourceVideo(), 0, 15, 0);
        _line = Add("線", new RectShape(), 2, 5, 1);
        _name = Add("名前", new TextBlock { Text = { Value = "<b>山田</b>\n花子" } }, 2, 5, 2);
        _job = Add("肩書き", new TextBlock { Text = { Value = "バリスタ" } }, 2.5, 4.5, 3);
        _harness.History.Commit("Setup");
    }

    [TearDown]
    public void TearDown() => _harness.Dispose();

    [Test]
    public void Elements_become_one_that_shows_a_scene_with_them()
    {
        ((TextBlock)_name.Objects[0]).Opacity.SetKeyFrameAnimation(new KeyFrameAnimation<float>
        {
            UseGlobalClock = { Value = true },
            KeyFrames = { new KeyFrame<float> { KeyTime = { Value = Seconds(3) }, Value = { Value = 50 } } },
        });
        Scene.Groups.Add([_name.Id.Value, _job.Id.Value]);
        _harness.History.Commit("Setup");
        int steps = _harness.History.UndoCount;

        SceneCollection collected = _service.Collect(Scene, [_line, _name, _job]);

        Scene made = collected.Scene;
        Element placed = collected.Placed.Single();
        Assert.Multiple(() =>
        {
            Assert.That(Scene.Children, Is.EquivalentTo(new[] { _video, placed }));
            Assert.That((placed.Range, placed.ZIndex.Value, placed.Name.Value), Is.EqualTo((new TimeRange(Seconds(2), Seconds(5)), 1, "山田 花子")));
            Assert.That(PlacedScene.Find(placed.Objects[0]), Is.SameAs(made));
            Assert.That(_project.Items, Is.EqualTo(new[] { Scene, made }));
            Assert.That((made.FrameSize.Value, made.Duration.Value), Is.EqualTo((Scene.FrameSize.Value, Seconds(5))));
            Assert.That(made.Children.Select(Describe), Is.EqualTo(new[] { ("線", 0.0, 5.0, 0), ("名前", 0.0, 5.0, 1), ("肩書き", 0.5, 4.5, 2) }));
            // What refers to them still finds them.
            Assert.That(made.Children.Select(element => element.Id.Value), Is.EqualTo(new[] { _line, _name, _job }.Select(element => element.Id.Value)));
            Assert.That(made.Groups.Single(), Is.EquivalentTo(new[] { _name.Id.Value, _job.Id.Value }));
            Assert.That(Scene.Groups, Is.Empty);
            Assert.That(((TextBlock)made.Children[1].Objects[0]).Opacity.GetKeyFrameAnimation()!.KeyFrames[0].KeyTime.Value, Is.EqualTo(Seconds(1)));
            Assert.That((collected.Crossed, collected.Locked, collected.LooksDifferent), Is.EqualTo(((Element?)null, 0, false)));
            Assert.That(_harness.History.UndoCount, Is.EqualTo(steps + 1));
        });

        _harness.History.Undo();
        Assert.That(Scene.Children, Is.EquivalentTo(new[] { _video, _line, _name, _job }));
        Assert.That(_project.Items, Is.EqualTo(new[] { Scene }));
        _harness.History.Redo();
        Assert.That(_project.Items, Is.EqualTo(new[] { Scene, made }));
        Assert.That(Scene.Children, Is.EquivalentTo(new[] { _video, placed }));
    }

    [Test]
    public void The_sound_is_an_element_of_its_own_that_is_linked_with_the_picture()
    {
        Element bell = Add("ベル", new SourceSound(), 3, 1, 4);

        SceneCollection collected = _service.Collect(Scene, [_name, bell]);

        Assert.That(collected.Placed.Select(element => (element.Objects[0].GetType(), element.ZIndex.Value)),
            Is.EqualTo(new[] { (typeof(SceneDrawable), 2), (typeof(SceneSound), 4) }));
        Assert.That(Scene.Groups.Single(), Is.EquivalentTo(collected.Placed.Select(element => element.Id.Value)));
    }

    // The portal of the group brings the bell in, and shows nothing.
    [Test]
    public void A_group_of_sounds_makes_no_picture_and_comes_back_whole()
    {
        Element group = Add("グループ", new PortalObject { Count = { Value = 1 } }, 3, 2, 4);
        group.Objects.Add(new SoundGroup());
        Element bell = Add("ベル", new SourceSound(), 3, 1, 5);
        _harness.History.Commit("Setup");

        Element placed = _service.Collect(Scene, [group, bell]).Placed.Single();
        Assert.That(placed.Objects[0], Is.TypeOf<SceneSound>());

        Assert.That(_service.Expand(Scene, placed).Elements.Select(element => string.Join(",", element.Objects.Select(obj => obj.GetType().Name))),
            Is.EquivalentTo(new[] { "PortalObject,SoundGroup", "SourceSound" }));
    }

    // The one between them, one that is locked, and a mix with the picture below.
    [Test]
    public void What_the_scene_cannot_keep_is_told()
    {
        _name.ZIndex.Value = 5;
        _job.ZIndex.Value = 6;
        Element logo = Add("ロゴ", new RectShape(), 1, 6, 4);
        _job.IsLocked.Value = true;

        SceneCollection collected = _service.Collect(Scene, [_line, _name, _job]);
        Assert.Multiple(() =>
        {
            Assert.That(collected.Crossed, Is.SameAs(logo));
            Assert.That(collected.Placed.Single().ZIndex.Value, Is.EqualTo(5), "in front of it");
            Assert.That(collected.Locked, Is.EqualTo(1));
            Assert.That(Scene.Children, Does.Contain(_job));
        });

        _harness.History.Undo();
        ((Drawable)_line.Objects[0]).BlendMode.Value = BlendMode.Multiply;
        Assert.That(_service.Collect(Scene, [_line, _name]).LooksDifferent, Is.True);

        _harness.History.Undo();
        ((Drawable)_line.Objects[0]).BlendMode.Value = BlendMode.SrcOver;
        _name.MatteMode.Value = MatteMode.Alpha;
        Assert.That(_service.Collect(Scene, [_line, _name]).LooksDifferent, Is.True, "The logo above it is its matte.");
    }

    // Another title follows on the row of the line, so the scene has no room there.
    [Test]
    public void The_scene_stays_between_what_is_behind_and_in_front()
    {
        Element next = Add("次", new RectShape(), 6, 4, 2);
        _name.Length.Value = Seconds(3);
        _job.ZIndex.Value = 1;
        _line.ZIndex.Value = 3;
        Element front = Add("前", new RectShape(), 0, 15, 4);

        SceneCollection collected = _service.Collect(Scene, [_line, _name, _job]);

        Assert.That(collected.Crossed, Is.SameAs(next), "It was behind the line and in front of the job.");
        Assert.That(new[] { next, collected.Placed.Single(), front }.Select(element => element.ZIndex.Value), Is.Ordered);
    }

    [Test]
    public void Texts_become_inputs_and_a_scene_that_is_taken_apart_keeps_those_of_its_placement()
    {
        SceneCollection collected = _service.Collect(Scene, [_line, _name, _job]);
        Scene made = collected.Scene;

        Assert.That(_service.MakeTextsInputs(made), Is.EqualTo(2));
        Assert.That(made.Inputs.Select(input => input.Name.Value), Is.EqualTo(new[] { "名前", "肩書き" }));
        _harness.History.Undo();
        Assert.That(made.Inputs, Is.Empty);
        Assert.That(((TextBlock)made.Children[2].Objects[0]).Text.HasExpression, Is.False);
        _harness.History.Redo();

        Element placed = collected.Placed.Single();
        using (var job = new PlacedSceneInput((IScenePlacement)placed.Objects[0], made, made.Inputs[1], () => Seconds(3)))
            ((IProperty<string?>)job.Value.GetValueProperties()[0]).Value = "店長";
        // Its first second is cut off.
        placed.Start.Value = Seconds(8);
        placed.Length.Value = Seconds(3);
        ((SceneDrawable)placed.Objects[0]).OffsetPosition.Value = Seconds(1);
        _harness.History.Commit("Setup");

        SceneExpansion expanded = _service.Expand(Scene, placed);

        Assert.Multiple(() =>
        {
            Assert.That(expanded.HasLostSettings, Is.False);
            Assert.That(Scene.Children, Does.Not.Contain(placed));
            Assert.That(_project.Items, Does.Contain(made), "The scene stays.");
            Assert.That(expanded.Elements.Select(Describe), Is.EquivalentTo(new[] { ("線", 8.0, 3.0, 1), ("名前", 8.0, 3.0, 2), ("肩書き", 8.0, 3.0, 3) }));
            Assert.That(expanded.Elements.Select(element => element.Id.Value).Intersect(made.Children.Select(element => element.Id.Value)), Is.Empty);
            Assert.That(expanded.Elements.OrderBy(element => element.ZIndex.Value).Skip(1).Select(element => ((TextBlock)element.Objects[0]).Text)
                .Select(text => (text.Value, text.HasExpression)), Is.EqualTo(new[] { ("<b>山田</b>\n花子", false), ("店長", false) }));
        });

        _harness.History.Undo();
        Assert.That(Scene.Children, Is.EquivalentTo(new[] { _video, placed }));
        ((Drawable)placed.Objects[0]).Opacity.Value = 50;
        Assert.That(_service.Expand(Scene, placed).HasLostSettings, Is.True);
    }

    // This scene is a template itself, placed in another one with a name of its own.
    [Test]
    public void What_follows_an_input_still_shows_the_value_of_the_placement_outside()
    {
        IProperty<string?> name = ((TextBlock)_name.Objects[0]).Text;
        SceneInput input = SceneInputOperations.Create(Scene, [name], Seconds(2));
        SceneInputOperations.Link(input, [name]);
        var outer = new Scene(100, 100, "outer") { Uri = new Uri(Path.Combine(_harness.BasePath, "outer.scene")), Duration = { Value = Seconds(20) } };
        _project.Items.Add(outer);
        Element template = PlacedScene.CreatePicture(Scene, outer.FrameSize.Value, "", new TimeRange(Seconds(0), Seconds(20)), 0);
        outer.Children.Add(template);
        using (var other = new PlacedSceneInput((IScenePlacement)template.Objects[0], Scene, input, () => Seconds(3)))
            ((IProperty<string?>)other.Value.GetValueProperties()[0]).Value = "佐藤 健";
        _harness.History.Commit("Setup");

        Element placed = _service.Collect(Scene, [_line, _name]).Placed.Single();

        using SceneCompositor compositor = TrimTestMedia.CreateCompositor(outer);
        CompositionFrame inside = Inside(Inside(compositor.EvaluateGraphics(Seconds(3))));
        Assert.That(inside.Objects.OfType<TextBlock.Resource>().Single().Text, Is.EqualTo("佐藤 健"));

        // Back in this scene it follows the input again.
        IExpressionProperty again = _service.Expand(Scene, placed).Elements.SelectMany(element => element.Objects).OfType<TextBlock>().Single().Text;
        Assert.That(((IReferenceExpression)again.Expression!).ObjectId, Is.EqualTo(input.Holder.Value!.Id.Value));

        static CompositionFrame Inside(CompositionFrame frame) => frame.Objects.OfType<SceneDrawable.Resource>().Single().Frame!.Value;
    }

    // The placement shows 1 s to 3 s of the scene, and the line is locked in it.
    [Test]
    public void A_locked_element_of_the_scene_is_cut_like_the_others_and_stays_locked()
    {
        SceneCollection collected = _service.Collect(Scene, [_line, _name]);
        collected.Scene.Children[0].IsLocked.Value = true;
        Element placed = collected.Placed.Single();
        placed.Length.Value = Seconds(2);
        ((SceneDrawable)placed.Objects[0]).OffsetPosition.Value = Seconds(1);
        _harness.History.Commit("Setup");

        IReadOnlyList<Element> expanded = _service.Expand(Scene, placed).Elements;

        Assert.That(expanded.Select(element => (Describe(element), element.IsLocked.Value)),
            Is.EquivalentTo(new[] { (("線", 2.0, 2.0, 1), true), (("名前", 2.0, 2.0, 2), false) }));
    }

    // #6757: the scene has 60 frames a second and this one 30. The placement shows it from its second frame on for 2 s, so it begins and ends
    // between two frames of this one.
    [Test]
    public void Less_than_a_frame_before_and_after_what_is_shown_is_cut_off()
    {
        SceneCollection collected = _service.Collect(Scene, [_line, _name, _job]);
        collected.Scene.FrameRate.Value = new Rational(60);
        MediaTime half = MediaTime.FromFrames(1, new Rational(60));
        Element[] inner = [.. collected.Scene.Children];
        inner[1].Length.Value = Seconds(2) + half + half;
        inner[2].Start.Value = Seconds(2);
        Element placed = collected.Placed.Single();
        placed.Length.Value = Seconds(2);
        ((SceneDrawable)placed.Objects[0]).OffsetPosition.Value = half;
        _harness.History.Commit("Setup");

        IReadOnlyList<Element> expanded = _service.Expand(Scene, placed).Elements;

        // The third begins half a frame before the end, where no frame of this scene shows it.
        Assert.That(expanded.Select(Describe), Is.EquivalentTo(new[] { ("線", 2.0, 2.0, 1), ("名前", 2.0, 2.0, 2) }));
        Assert.That(Scene.Children, Is.EquivalentTo(expanded.Append(_video)));
        _harness.History.Undo();
        Assert.That(Scene.Children, Is.EquivalentTo(new[] { _video, placed }));
    }

    // The group ends where the placement does, and what is in it goes on. Its lock does not keep that from being cut.
    [Test]
    public void What_is_in_a_locked_group_that_ends_with_the_placement_is_cut_there()
    {
        Element group = Add("グループ", new PortalObject { Count = { Value = 1 } }, 2, 3, 4);
        group.Objects.Add(new DrawableGroup());
        Element inside = Add("中", new RectShape(), 2, 5, 5);
        Element placed = _service.Collect(Scene, [group, inside]).Placed.Single();
        PlacedScene.Find(placed.Objects[0])!.Children.Single(element => element.Name.Value == "グループ").IsLocked.Value = true;
        placed.Length.Value = Seconds(3);
        _harness.History.Commit("Setup");

        Assert.That(_service.Expand(Scene, placed).Elements.Select(element => (Describe(element), Scene.IsElementLocked(element))),
            Is.EquivalentTo(new[] { (("グループ", 2.0, 3.0, 4), true), (("中", 2.0, 3.0, 5), true) }));
    }

    // The group begins where the placement does, and what is in it began before. Its lock does not keep that from being cut.
    [Test]
    public void What_is_in_a_locked_group_that_begins_with_the_placement_is_cut_there()
    {
        Element group = Add("グループ", new PortalObject { Count = { Value = 1 } }, 3, 4, 4);
        group.Objects.Add(new DrawableGroup());
        Element inside = Add("中", new RectShape(), 2, 5, 5);
        Element placed = _service.Collect(Scene, [group, inside]).Placed.Single();
        PlacedScene.Find(placed.Objects[0])!.Children.Single(element => element.Name.Value == "グループ").IsLocked.Value = true;
        placed.Length.Value = Seconds(4);
        ((SceneDrawable)placed.Objects[0]).OffsetPosition.Value = Seconds(1);
        _harness.History.Commit("Setup");

        IReadOnlyList<Element> expanded = _service.Expand(Scene, placed).Elements;

        Assert.That(expanded.Select(element => (Describe(element), Scene.IsElementLocked(element))),
            Is.EquivalentTo(new[] { (("グループ", 2.0, 4.0, 4), true), (("中", 2.0, 4.0, 5), true) }));
        Assert.That(Scene.Children, Is.EquivalentTo(expanded.Append(_video).Concat([_line, _name, _job])));
    }

    // What is in the locked group is locked itself.
    [Test]
    public void A_locked_element_in_a_locked_group_is_cut_and_stays_locked()
    {
        Element group = Add("グループ", new PortalObject { Count = { Value = 1 } }, 2, 3, 4);
        group.Objects.Add(new DrawableGroup());
        Element inside = Add("中", new RectShape(), 2, 5, 5);
        Element placed = _service.Collect(Scene, [_line, group, inside]).Placed.Single();
        foreach (Element child in PlacedScene.Find(placed.Objects[0])!.Children)
            child.IsLocked.Value = child.Name.Value is "グループ" or "中";
        placed.Length.Value = Seconds(3);
        _harness.History.Commit("Setup");

        Assert.That(_service.Expand(Scene, placed).Elements.Select(element => (Describe(element), element.IsLocked.Value)),
            Is.EquivalentTo(new[] { (("グループ", 2.0, 3.0, 7), true), (("中", 2.0, 3.0, 8), true), (("線", 2.0, 3.0, 4), false) }));
    }

    // #6758: as when it only serves as a matte. The sound is played on.
    [Test]
    public void What_a_placement_hides_in_the_output_stays_hidden()
    {
        Element bell = Add("ベル", new SourceSound(), 3, 1, 4);
        Element picture = _service.Collect(Scene, [_line, _name, bell]).Placed[0];
        picture.IsVisibleInOutput.Value = false;
        _harness.History.Commit("Setup");

        SceneExpansion expanded = _service.Expand(Scene, picture);

        Assert.That(expanded.Elements.Select(element => (element.Name.Value, element.IsVisibleInOutput.Value, element.IsEnabled.Value)),
            Is.EquivalentTo(new[] { ("線", false, true), ("名前", false, true), ("ベル", true, true) }));
        Assert.That(expanded.HasLostSettings, Is.False);
    }

    // They are linked, but the sound was moved within its placement.
    [Test]
    public void A_sound_that_plays_another_part_stays_placed()
    {
        Element bell = Add("ベル", new SourceSound(), 3, 3, 4);
        Element[] placed = [.. _service.Collect(Scene, [_name, bell]).Placed];
        ((SceneSound)placed[1].Objects[0]).OffsetPosition.Value = Seconds(1);
        _harness.History.Commit("Setup");

        Assert.That(_service.Expand(Scene, placed[0]).Elements.Select(element => element.Name.Value), Is.EqualTo(new[] { "名前" }));
        Assert.That(Scene.Children, Does.Contain(placed[1]));
    }

    // A name on the left and one on the right.
    [Test]
    public void Another_picture_of_the_scene_that_is_linked_stays_placed()
    {
        SceneCollection collected = _service.Collect(Scene, [_line, _name]);
        Element left = collected.Placed.Single();
        Element right = PlacedScene.CreatePicture(collected.Scene, Scene.FrameSize.Value, "右", left.Range, 6);
        Scene.Children.Add(right);
        Scene.Groups.Add([left.Id.Value, right.Id.Value]);
        _harness.History.Commit("Setup");

        _service.Expand(Scene, left);

        Assert.That((Scene.Children.Contains(left), Scene.Children.Contains(right)), Is.EqualTo((false, true)));
    }

    // An element of older projects has its picture and its sound together.
    [Test]
    public void The_picture_and_the_sound_of_a_placed_scene_each_come_back_as_they_were()
    {
        var bell = new SourceSound();
        _name.Objects.Add(bell);
        SceneCollection collected = _service.Collect(Scene, [_line, _name]);
        Element picture = collected.Placed[0], sound = collected.Placed[1];
        SceneInput volume = SceneInputOperations.Create(collected.Scene, [Bell(collected.Scene.Children[1]).Gain], Seconds(0));
        SceneInputOperations.Link(volume, [Bell(collected.Scene.Children[1]).Gain]);
        SetVolume(picture, 10);
        SetVolume(sound, 20);
        picture.IsEnabled.Value = false;
        _harness.History.Commit("Setup");

        Element[] both = [.. _service.Expand(Scene, picture).Elements.OrderBy(element => element.ZIndex.Value)];
        Assert.Multiple(() =>
        {
            Assert.That(both.Select(element => element.IsEnabled.Value), Is.EqualTo(new[] { false, true }));
            Assert.That(both[1].Objects.Select(obj => obj.IsEnabled.Value), Is.EqualTo(new[] { false, true }));
            Assert.That(Bell(both[1]).Gain.Value, Is.EqualTo(20));
        });

        // The picture alone, once they are not linked any more.
        _harness.History.Undo();
        Scene.Groups.Clear();
        Assert.That(_service.Expand(Scene, picture).Elements.SelectMany(element => element.Objects), Has.None.InstanceOf<Sound>());

        static SourceSound Bell(Element element) => element.Objects.OfType<SourceSound>().Single();

        void SetVolume(Element placed, float percent)
        {
            using var value = new PlacedSceneInput((IScenePlacement)placed.Objects[0], collected.Scene, volume, () => Seconds(3));
            ((IProperty<float>)value.Value.GetValueProperties()[0]).Value = percent;
        }
    }

    private static MediaTime Seconds(double value) => MediaTime.FromSeconds(value);

    private static (string? Name, double Start, double Length, int Layer) Describe(Element element)
        => (element.Name.Value, element.Start.Value.ToSeconds(), element.Length.Value.ToSeconds(), element.ZIndex.Value);

    private Element Add(string name, EngineObject content, double start, double length, int layer)
    {
        Element element = _harness.AddElement(Seconds(start), Seconds(length), layer);
        element.Name.Value = name;
        element.Objects.Add(content);
        return element;
    }

    private sealed class ProjectScenes(Project project, string folder) : IProjectScenes
    {
        public (string Name, Uri Uri) Reserve(string name) => (name, new Uri(Path.Combine(folder, name, name + ".scene")));

        public void Add(Scene scene) => project.Items.Add(scene);

        public void Remove(Scene scene) => project.Items.Remove(scene);

        public HistoryManager? FindHistory(Scene scene) => null;

        public void Save(Scene scene)
        {
        }
    }
}
