using Beutl.Audio;
using Beutl.Configuration;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Primitives;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor.Services;

[TestFixture]
public class ElementGroupServiceTests
{
    private static ElementGroupService Service(GroupTestTimeline timeline) => new(timeline.History, new EditorConfig());

    // Groups the elements, names the group "new" and gives the timeline. An undo brings the old one back.
    private static string Group(GroupTestTimeline timeline, params string[] names)
    {
        string before = timeline.ToString();
        int undoCount = timeline.History.UndoCount;
        Element? group = Service(timeline).Group(timeline.Scene, timeline[names]);
        Assert.That(group, Is.Not.Null);
        Assert.That(timeline.Scene.Children, Does.Contain(group));
        string name = group!.Name.Value;
        group.Name.Value = "new";
        string after = timeline.ToString();
        group.Name.Value = name;
        timeline.History.Rollback();

        Assert.That(timeline.History.UndoCount, Is.EqualTo(undoCount + 1));
        timeline.History.Undo();
        Assert.That(timeline.ToString(), Is.EqualTo(before));
        timeline.History.Redo();
        return after;
    }

    // Nothing moves when the group finds room above its content.
    [TestCase("a@1 0-2, b@2 1-4", "new@0+2 0-4, a@1 0-2, b@2 1-4")]
    [TestCase("other@0 5-9, a@1 0-2, b@2 1-4", "new@0+2 0-4, other@0 5-9, a@1 0-2, b@2 1-4")]
    [TestCase("a@1 0-2, other@2 5-9, b@4 1-4", "new@0+4 0-4, a@1 0-2, other@2 5-9, b@4 1-4")]
    // Otherwise a row is put in above it, and the rest moves down as far as the next empty row.
    [TestCase("a@0 0-2, b@1 1-4", "new@0+2 0-4, a@1 0-2, b@2 1-4")]
    [TestCase("a@0 0-2, b@1 1-4, other@2 0-9, far@5 0-9", "new@0+2 0-4, a@1 0-2, b@2 1-4, other@3 0-9, far@5 0-9")]
    [TestCase("other@0 3-9, a@1 0-2, b@2 1-4", "other@0 3-9, new@1+2 0-4, a@2 0-2, b@3 1-4")]
    public void AGroupGoesAboveItsContent(string before, string after)
    {
        using var timeline = new GroupTestTimeline(before);
        Assert.That(Group(timeline, "a", "b"), Is.EqualTo(after));
    }

    // With others in between, the content gathers at its front-most element, which the last row shows in front.
    [TestCase("a@0 0-4, other@1 0-4, b@2 0-4", "other@1 0-4, new@2+2 0-4, a@3 0-4, b@4 0-4")]
    [TestCase("a@0 0-4, other@1 0-4, b@2 0-4, front@3 0-4", "other@1 0-4, new@2+2 0-4, a@3 0-4, b@4 0-4, front@5 0-4")]
    [TestCase("a@0 0-4, other@1 5-9, b@2 0-4", "new@0+3 0-4, a@1 0-4, other@2 5-9, b@3 0-4")]
    [TestCase("a@0 0-4, back@1 0-4, other@2 0-4, b@5 0-4", "back@1 0-4, other@2 0-4, new@3+2 0-4, a@4 0-4, b@5 0-4")]
    public void ContentWithOthersInBetweenGathersAtItsFrontMostElement(string before, string after)
    {
        using var timeline = new GroupTestTimeline(before);
        Assert.That(Group(timeline, "a", "b"), Is.EqualTo(after));
    }

    // Two elements of one row with another between them, which the group's time takes in: that one ends up in front.
    [TestCase("a@0 0-2, other@0 2-3, b@0 3-5", "new@0+1 0-5, a@1 0-2, b@1 3-5, other@2 2-3")]
    [TestCase("back@0 0-9, a@6 0-2, other@6 2-3, b@6 3-5", "back@0 0-9, new@4+1 0-5, a@5 0-2, b@5 3-5, other@6 2-3")]
    [TestCase("a@0 0-9, b@1 0-3, other@1 4-6", "new@0+2 0-9, a@1 0-9, b@2 0-3, other@3 4-6")]
    public void AnotherOnTheRowOfTheContentEndsUpInFront(string before, string after)
    {
        using var timeline = new GroupTestTimeline(before);
        Assert.That(Group(timeline, "a", "b"), Is.EqualTo(after));
    }

    [Test]
    public void OneElementMakesAGroupToo()
    {
        using var timeline = new GroupTestTimeline("a@0 1-3");
        Assert.That(Group(timeline, "a"), Is.EqualTo("new@0+1 1-3, a@1 1-3"));
    }

    [Test]
    public void AGroupInTheContentComesWithItsRows()
    {
        using var timeline = new GroupTestTimeline("x@0 0-4, other@1 0-4, g@2+2 0-4, a@3 0-2, b@4 2-6");
        Assert.That(
            Group(timeline, "x", "g"),
            Is.EqualTo("other@1 0-4, new@2+4 0-6, x@3 0-4, g@4+2 0-4, a@5 0-2, b@6 2-6")
        );
    }

    [Test]
    public void AGroupOfOneGroupsContentStaysInThatGroup()
    {
        using var timeline = new GroupTestTimeline("g@0+3 0-9, x@1 0-9, a@2 0-4, b@3 2-6, below@4 0-9");
        Assert.That(
            Group(timeline, "a", "b"),
            Is.EqualTo("g@0+4 0-9, x@1 0-9, new@2+2 0-6, a@3 0-4, b@4 2-6, below@5 0-9")
        );
    }

    [Test]
    public void ANewGroupDoesNotLandBetweenTheRowsOfAnother()
    {
        // The group reaches over the time of g, whose content must stay what it is.
        using var timeline = new GroupTestTimeline("g@0+3 0-4, x@1 0-4, y@3 0-4, a@2 6-9, b@5 2-4, z@4 2-4");
        Assert.That(
            Group(timeline, "a", "b"),
            Is.EqualTo("g@0+3 0-4, x@1 0-4, y@3 0-4, z@4 2-4, new@5+2 2-9, a@6 6-9, b@7 2-4")
        );
    }

    [Test]
    public void ContentTakenOutOfAGroupLetsItsBoxDrawBack()
    {
        using var timeline = new GroupTestTimeline("g@0+2 0-4, x@1 0-4, a@2 0-4, b@3 0-4");
        Assert.That(Group(timeline, "a", "b"), Is.EqualTo("g@0+1 0-4, x@1 0-4, new@2+2 0-4, a@3 0-4, b@4 0-4"));
    }

    [Test]
    public void SpareRowsOfOtherGroupsStay()
    {
        using var timeline = new GroupTestTimeline("a@0 0-4, b@1 0-4, g@2+5 0-9, x@3 0-9");
        Assert.That(Group(timeline, "a", "b"), Is.EqualTo("new@0+2 0-4, a@1 0-4, b@2 0-4, g@3+4 0-9, x@4 0-9"));
    }

    [Test]
    public void SpareRowsOfAGroupInTheContentEndWithIt()
    {
        using var timeline = new GroupTestTimeline("g@0+5 0-4, a@1 0-4, below@2 0-9");
        Assert.That(Group(timeline, "g"), Is.EqualTo("new@0+3 0-9, g@1+2 0-4, a@2 0-4, below@3 0-9"));
    }

    [Test]
    public void LockedElementsStayOut()
    {
        using var timeline = new GroupTestTimeline("a@1 0-4, b@2 0-4");
        timeline["b"].IsLocked.Value = true;
        timeline.History.Commit("Lock");
        Assert.That(Group(timeline, "a", "b"), Is.EqualTo("new@0+1 0-4, a@1 0-4, b@2 0-4"));

        timeline.Scene.Children.Single(element => element.ZIndex.Value == 0).IsLocked.Value = true;
        Assert.That(Service(timeline).CanGroup(timeline.Scene, timeline["a", "b"]), Is.False);
    }

    [Test]
    public void ALockedRowIsNotUsedButMovesDown()
    {
        using var timeline = new GroupTestTimeline("a@1 0-4, b@2 0-4, music@3 0-9");
        timeline.Scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 0 }, IsLocked = { Value = true } });
        var music = new TimelineLayer { ZIndex = { Value = 3 }, IsLocked = { Value = true } };
        timeline.Scene.Layers.Add(music);
        timeline.History.Commit("Lock");

        Assert.That(Group(timeline, "a", "b"), Is.EqualTo("new@1+2 0-4, a@2 0-4, b@3 0-4, music@4 0-9"));
        Assert.That(music.ZIndex.Value, Is.EqualTo(4));
    }

    [Test]
    public void TheNewElementIsLikeOneFromTheLibrary()
    {
        using var timeline = new GroupTestTimeline("a@1 0-4");
        Element group = Service(timeline).Group(timeline.Scene, [timeline["a"]])!;

        var drawable = (DrawableGroup)group.Objects[1];
        Assert.Multiple(() =>
        {
            Assert.That(group.Name.Value, Is.EqualTo(TypeDisplayHelpers.GetLocalizedName(typeof(DrawableGroup))));
            Assert.That(group.Objects[0], Is.InstanceOf<PortalObject>());
            Assert.That(
                group.AccentColor.Value,
                Is.EqualTo(ElementAccentColorGenerator.GenerateColor(typeof(DrawableGroup).FullName!))
            );
            Assert.That(drawable.Transform.Value, Is.Not.Null, "the panel shows its position and size at once");
            Assert.That(group.Uri, Is.Not.Null);
        });
    }

    [Test]
    public void TheKindOfGroupFollowsItsContent()
    {
        using var timeline = new GroupTestTimeline("shape@1 0-4");
        timeline.Add("sound@2 0-4", new SourceSound());
        timeline.Add("other@3 0-4", new SourceSound());
        timeline.Add("cube@5 6-9", new Cube3D());
        timeline.Add("light@6 6-9", new PointLight3D());
        timeline.History.Commit("Setup");

        EngineObject? Make(params string[] names)
        {
            Element? group = Service(timeline).Group(timeline.Scene, timeline[names]);
            if (group is null)
                return null;
            EngineObject made = group.Objects[^1];
            timeline.History.Undo();
            return made;
        }

        Assert.Multiple(() =>
        {
            Assert.That(Make("sound", "other"), Is.InstanceOf<SoundGroup>());
            Assert.That(Make("shape", "sound"), Is.InstanceOf<DrawableGroup>());
            Assert.That(Make("cube", "light"), Is.InstanceOf<Scene3D>());
            Assert.That(Make("cube", "shape"), Is.Null, "a 3D object shows nothing outside a 3D scene");
        });

        Element scene3D = Service(timeline).Group(timeline.Scene, timeline["cube", "light"])!;
        Assert.That(Make("cube"), Is.Null, "nor outside its own");
        scene3D.Name.Value = "3D";
        Assert.That(Make("3D", "shape"), Is.InstanceOf<DrawableGroup>());

        // The scene uses up a cube of its own element too.
        scene3D.InsertObject(0, new Cube3D());
        timeline.History.Commit("Cube");
        Assert.That(Make("3D", "shape"), Is.InstanceOf<DrawableGroup>());
    }

    [Test]
    public void AMatteKeepsItsSource()
    {
        using var timeline = new GroupTestTimeline("source@0 0-4, a@1 0-4, b@2 0-4");
        timeline["a"].MatteMode.Value = MatteMode.Alpha;
        timeline["a"].MatteSourceKind.Value = MatteSourceKind.Above;
        timeline["b"].MatteMode.Value = MatteMode.Alpha;
        timeline["b"].MatteSourceKind.Value = MatteSourceKind.Above;
        timeline.History.Commit("Mattes");

        Assert.That(Group(timeline, "a", "b"), Is.EqualTo("source@0 0-4, new@1+2 0-4, a@2 0-4, b@3 0-4"));
        Assert.Multiple(() =>
        {
            // The new group lies between a and its source, so a names the row now.
            Assert.That(timeline["a"].GetMatteSourceZIndex(timeline.Scene, MediaTime.Zero), Is.Zero);
            Assert.That(timeline["b"].GetMatteSourceZIndex(timeline.Scene, MediaTime.Zero), Is.EqualTo(2));
            Assert.That(timeline["b"].MatteSourceKind.Value, Is.EqualTo(MatteSourceKind.Above));
        });
    }

    [Test]
    public void NothingToGroup()
    {
        using var timeline = new GroupTestTimeline("a@0 0-4");
        ElementGroupService service = Service(timeline);
        int undoCount = timeline.History.UndoCount;
        Assert.That(service.CanGroup(timeline.Scene, []), Is.False);
        Assert.That(service.Group(timeline.Scene, []), Is.Null);
        timeline["a"].IsLocked.Value = true;
        timeline.History.Rollback();
        Assert.That(timeline.History.UndoCount, Is.EqualTo(undoCount));
    }

    // The new group needs a row between those of the outer one, which would push the last of them out.
    [Test]
    public void AGroupWhoseRowsAnExpressionCountsKeepsWhatIsInIt()
    {
        using var timeline = new GroupTestTimeline("g@0+2 0-9, a@1 0-5, b@2 0-5");
        ElementGroupService service = Service(timeline);
        Assert.That(service.CanGroup(timeline.Scene, [timeline["a"]]), Is.True);
        timeline["g"].Objects.OfType<PortalObject>().Single().Count.Expression = new StringExpression<int>("2");
        Assert.That(service.CanGroup(timeline.Scene, [timeline["a"]]), Is.False);
    }

    // Recovery keeps the file of the matte, so the new row of its source would not be saved.
    [Test]
    public void AProtectedElementKeepsTheRowOfItsMatte()
    {
        using var timeline = new GroupTestTimeline("a@0 0-4, b@1 0-4, matte@5 0-4");
        ElementGroupService service = Service(timeline);
        Element matte = timeline["matte"];
        matte.SuppressedStorageSource = new SuppressedStorageSource(
            [],
            new Uri("file:///matte.belm"),
            HasNonFallbackIncidents: true
        );
        Assert.That(service.CanGroup(timeline.Scene, timeline["a", "b"]), Is.True);
        matte.MatteSourceKind.Value = MatteSourceKind.Layer;
        matte.MatteSourceZIndex.Value = 0;
        Assert.That(service.CanGroup(timeline.Scene, timeline["a", "b"]), Is.False);
    }

    [Test]
    public void UngroupingLeavesTheContentWhereItIs()
    {
        using var timeline = new GroupTestTimeline("g@0+3 0-9, inner@1+1 0-5, a@2 0-5, b@3 2-12, out@4 0-9");
        timeline.Scene.Groups.Add([timeline["g"].Id.Value, timeline["out"].Id.Value]);
        timeline.History.Commit("Link");
        ElementGroupService service = Service(timeline);

        // Selected with everything in it, only the outer group is taken apart.
        IReadOnlyList<Element> released = service.Ungroup(timeline.Scene, timeline["g", "inner", "a"]);

        Assert.Multiple(() =>
        {
            Assert.That(timeline.ToString(), Is.EqualTo("inner@1+1 0-5, a@2 0-5, b@3 2-12, out@4 0-9"));
            Assert.That(released.Select(element => element.Name.Value), Is.EquivalentTo(new[] { "inner", "a", "b" }));
            Assert.That(timeline.Scene.Groups, Is.Empty, "nothing stays linked with an element that is gone");
        });

        timeline.History.Undo();
        Assert.That(timeline.ToString(), Is.EqualTo("g@0+3 0-9, inner@1+1 0-5, a@2 0-5, b@3 2-12, out@4 0-9"));
        Assert.That(timeline.Scene.Groups, Has.Count.EqualTo(1));
    }

    [Test]
    public void UngroupingAnInnerGroupKeepsItsContentInTheOuterOne()
    {
        using var timeline = new GroupTestTimeline("g@0+3 0-9, x@1 0-9, inner@2+1 0-5, a@3 0-5");
        Service(timeline).Ungroup(timeline.Scene, [timeline["inner"]]);
        Assert.That(timeline.ToString(), Is.EqualTo("g@0+3 0-9, x@1 0-9, a@3 0-5"));

        using var empty = new GroupTestTimeline("g@0+2 0-9, x@1 0-9, inner@2+0 0-5");
        Service(empty).Ungroup(empty.Scene, [empty["inner"]]);
        Assert.That(
            empty.ToString(),
            Is.EqualTo("g@0+1 0-9, x@1 0-9"),
            "the box draws back from an empty group that is gone"
        );
    }

    [Test]
    public void UngroupingKeepsWhatTheElementShowsItself()
    {
        using var timeline = new GroupTestTimeline("g@0+1 0-9, a@1 0-5");
        var shape = new RectShape();
        timeline["g"].Objects.Insert(0, shape);
        timeline.History.Commit("Shape");

        IReadOnlyList<Element> released = Service(timeline).Ungroup(timeline.Scene, [timeline["g"]]);

        Assert.That(timeline["g"].Objects, Is.EqualTo(new EngineObject[] { shape }));
        Assert.That(released.Select(element => element.Name.Value), Is.EquivalentTo(new[] { "g", "a" }));
    }

    [Test]
    public void UngroupingTakesTheEffectsOfTheGroupAway()
    {
        using var timeline = new GroupTestTimeline("g@0+1 0-5, a@1 0-5");
        timeline["g"].AddObject(new DrawableDecorator());
        timeline.History.Commit("Effect");
        Assert.That(timeline["g"].Objects.OfType<PortalObject>().Count(), Is.EqualTo(2));

        Assert.That(Service(timeline).Ungroup(timeline.Scene, [timeline["g"]]), Is.EqualTo(new[] { timeline["a"] }));
        Assert.That(timeline.ToString(), Is.EqualTo("a@1 0-5"));
    }

    [Test]
    public void AGroupWithContentInsideItsObjectOrALockCannotBeTakenApart()
    {
        using var timeline = new GroupTestTimeline("g@0+1 0-9, a@1 0-5");
        ElementGroupService service = Service(timeline);
        Assert.That(service.CanUngroup(timeline.Scene, timeline["g", "a"]), Is.True);
        Assert.That(service.CanUngroup(timeline.Scene, [timeline["a"]]), Is.False, "the group is not selected");

        timeline["g"].IsLocked.Value = true;
        Assert.That(service.CanUngroup(timeline.Scene, timeline["g", "a"]), Is.False);
        timeline["g"].IsLocked.Value = false;

        ((DrawableGroup)timeline["g"].Objects[1]).Children.Add(new RectShape());
        Assert.That(service.CanUngroup(timeline.Scene, timeline["g", "a"]), Is.False);

        var scene3D = new Scene3D();
        timeline.Add("3D@5+1 0-9", scene3D);
        Assert.That(service.CanUngroup(timeline.Scene, [timeline["3D"]]), Is.True);
        scene3D.Lights.Add(new PointLight3D());
        Assert.That(service.CanUngroup(timeline.Scene, [timeline["3D"]]), Is.False, "the light would be lost");
    }

    // What is dropped on the bar of a folded group goes below its content, without empty rows between.
    [TestCase("g@0+1 0-4, a@1 0-4, x@3 5-7", "x", -3, "g@0+2 0-4, a@1 0-4, x@2 2-4")]
    [TestCase(
        "g@0+1 0-4, a@1 0-4, other@2 0-9, x@4 1-3, y@6 2-4",
        "x y",
        0,
        "g@0+3 0-4, a@1 0-4, x@2 1-3, y@3 2-4, other@4 0-9"
    )]
    [TestCase(
        "g@0+1 0-4, a@1 0-4, h@3+2 0-4, b@4 0-4, x@5 0-4",
        "x",
        0,
        "g@0+2 0-4, a@1 0-4, x@2 0-4, h@3+1 0-4, b@4 0-4"
    )]
    [TestCase("g@0+1 0-4, a@1 0-4, x@3 1-3", "a x", 0, "g@0+2 0-4, a@1 0-4, x@2 1-3")]
    [TestCase(
        "g@0+1 0-4, a@1 0-4, h@3+3 0-4, b@4 0-4, c@6 0-4, x@8 5-9",
        "h b c",
        0,
        "g@0+5 0-4, a@1 0-4, h@2+3 0-4, b@3 0-4, c@5 0-4, x@8 5-9"
    )]
    [TestCase(
        "g@0+1 0-4, a@1 0-4, other@2 0-9, h@3+9 0-4, b@4 0-4",
        "h b",
        0,
        "g@0+3 0-4, a@1 0-4, h@2+1 0-4, b@3 0-4, other@4 0-9"
    )]
    [TestCase("g@0+1 0-4, a@1 0-4, x@3 1-3", "x", -5, "g@0+2 0-4, a@1 0-4, x@2 0-2")]
    // One that lasts longer than the group needs the row for all of its time.
    [TestCase("g@0+1 0-4, a@1 0-4, other@2 5-9, x@4 1-8", "x", 0, "g@0+2 0-4, a@1 0-4, x@2 1-8, other@3 5-9")]
    [TestCase("g@0+1 0-4, a@1 0-4, other@2 5-9, x@4 1-8", "x", -3, "g@0+2 0-4, a@1 0-4, x@2 0-7, other@3 5-9")]
    [TestCase("g@0+1 0-4, a@1 0-4, other@2 8-9, x@4 1-8", "x", 0, "g@0+2 0-4, a@1 0-4, x@2 1-8, other@2 8-9")]
    public void ElementsGoIntoAGroupBelowItsContent(string before, string names, double seconds, string after)
    {
        using var timeline = new GroupTestTimeline(before);
        int undoCount = timeline.History.UndoCount;
        Assert.That(
            Service(timeline)
                .PutInto(timeline.Scene, timeline["g"], timeline[names.Split(' ')], MediaTime.FromSeconds(seconds)),
            Is.True
        );
        Assert.That(timeline.ToString(), Is.EqualTo(after));
        Assert.That(timeline.History.UndoCount, Is.EqualTo(undoCount + 1));

        timeline.History.Undo();
        Assert.That(timeline.ToString(), Is.EqualTo(before));
    }

    // Dropped on a row of a group that is taken at that time, the elements get the row, and what is there moves down.
    [TestCase("g@0+2 0-4, a@1 0-4, b@2 1-3, x@4 5-7", "x", -3, -2, "g@0+3 0-4, a@1 0-4, x@2 2-4, b@3 1-3")]
    [TestCase("g@0+3 0-4, a@1 0-4, b@2 0-4, c@3 0-4", "c", 0, -2, "g@0+3 0-4, c@1 0-4, a@2 0-4, b@3 0-4")]
    // Right below the content, where something outside the group is.
    [TestCase("g@0+1 0-4, a@1 0-4, other@2 0-9, x@4 1-3", "x", 0, -2, "g@0+2 0-4, a@1 0-4, x@2 1-3, other@3 0-9")]
    // Into the innermost group, or on the bar of that one into the group around it.
    [TestCase(
        "o@0+3 0-9, g@1+2 0-9, a@2 0-9, b@3 0-9, x@5 0-4",
        "x",
        0,
        -2,
        "o@0+4 0-9, g@1+3 0-9, a@2 0-9, x@3 0-4, b@4 0-9"
    )]
    [TestCase(
        "o@0+3 0-9, g@1+2 0-9, a@2 0-9, b@3 0-9, x@5 0-4",
        "x",
        0,
        -4,
        "o@0+4 0-9, x@1 0-4, g@2+2 0-9, a@3 0-9, b@4 0-9"
    )]
    [TestCase(
        "g@0+2 0-4, a@1 0-4, b@2 0-4, x@4 0-2, y@6 0-2",
        "x y",
        0,
        -2,
        "g@0+4 0-4, a@1 0-4, x@2 0-2, y@3 0-2, b@4 0-4"
    )]
    public void ElementsDroppedOnOthersInAGroupGetRowsOfTheirOwn(
        string before,
        string names,
        double seconds,
        int rows,
        string after
    )
    {
        using var timeline = new GroupTestTimeline(before);
        ElementGroupService service = Service(timeline);
        Element[] elements = timeline[names.Split(' ')];
        (Element Group, int Row)? place = service.FindTakenRows(
            timeline.Scene,
            elements,
            elements[0],
            MediaTime.FromSeconds(seconds),
            rows
        );
        Assert.That(place, Is.Not.Null);
        Assert.That(
            service.PutInto(
                timeline.Scene,
                place!.Value.Group,
                elements,
                MediaTime.FromSeconds(seconds),
                place.Value.Row
            ),
            Is.True
        );
        Assert.That(timeline.ToString(), Is.EqualTo(after));

        timeline.History.Undo();
        Assert.That(timeline.ToString(), Is.EqualTo(before));
    }

    [TestCase("g@0+2 0-4, a@1 0-4, b@2 3-4, x@4 5-7", -5, -2, "there is room")]
    [TestCase("g@0+2 0-4, a@1 0-4, b@2 0-2, x@2 5-7", -4, 0, "along its own row")]
    [TestCase("g@0+2 0-4, a@1 0-4, b@2 0-4, other@2 5-9, x@4 5-7", 0, -2, "beside the time of the group")]
    [TestCase("g@0+2 0-4, a@1 0-4, b@2 0-4, x@4 0-4", 0, -4, "on the bar of the group")]
    [TestCase("g@0+2 0-4, a@1 0-4, b@2 0-4, other@4 0-4, x@6 0-4", 0, -2, "below the group")]
    public void ElsewhereADropNeedsNoRowOfItsOwn(string elements, double seconds, int rows, string where)
    {
        using var timeline = new GroupTestTimeline(elements);
        Element x = timeline["x"];
        Assert.That(
            Service(timeline).FindTakenRows(timeline.Scene, [x], x, MediaTime.FromSeconds(seconds), rows),
            Is.Null,
            where
        );
    }

    [Test]
    public void ALockedGroupOrRowMakesNoRoom()
    {
        using var timeline = new GroupTestTimeline("g@0+2 0-4, a@1 0-4, b@2 0-4, x@4 0-4");
        Element x = timeline["x"];
        timeline["g"].IsLocked.Value = true;
        Assert.That(Service(timeline).FindTakenRows(timeline.Scene, [x], x, MediaTime.Zero, -2), Is.Null);

        timeline["g"].IsLocked.Value = false;
        timeline.Scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 2 }, IsLocked = { Value = true } });
        Assert.That(Service(timeline).FindTakenRows(timeline.Scene, [x], x, MediaTime.Zero, -2), Is.Null);
        Assert.That(Service(timeline).FindTakenRows(timeline.Scene, [x], x, MediaTime.Zero, -3), Is.Not.Null);
    }

    // The row right below the content of a locked group is not one of its rows, so nothing else says no.
    [Test]
    public void BelowTheContentOfALockedGroupTheGroupAroundItMakesRoom()
    {
        using var timeline = new GroupTestTimeline("o@0+3 0-9, g@1+1 0-9, a@2 0-9, b@3 0-9, x@5 0-4");
        Element x = timeline["x"];
        timeline["g"].IsLocked.Value = true;
        ElementGroupService service = Service(timeline);
        Assert.That(service.FindTakenRows(timeline.Scene, [x], x, MediaTime.Zero, -2), Is.EqualTo((timeline["o"], 3)));
        Assert.That(service.PutInto(timeline.Scene, timeline["g"], [x], MediaTime.Zero, 3), Is.False);

        using var alone = new GroupTestTimeline("g@0+1 0-4, a@1 0-4, other@2 0-9, x@4 1-3");
        alone["g"].IsLocked.Value = true;
        Assert.That(Service(alone).FindTakenRows(alone.Scene, [alone["x"]], alone["x"], MediaTime.Zero, -2), Is.Null);
    }

    [Test]
    public void TheElementUnderThePointerGoesOnTheRowThereWhenTheRowsCloseUp()
    {
        using var timeline = new GroupTestTimeline("g@0+3 0-4, a@1 0-4, b@2 0-4, c@3 0-4, x@5 0-4, y@8 0-4");
        ElementGroupService service = Service(timeline);
        Element[] elements = timeline["x", "y"];
        (Element Group, int Row)? place = service.FindTakenRows(
            timeline.Scene,
            elements,
            timeline["y"],
            MediaTime.Zero,
            -5
        );
        Assert.That(place, Is.EqualTo((timeline["g"], 2)));
        Assert.That(service.PutInto(timeline.Scene, timeline["g"], elements, MediaTime.Zero, 2), Is.True);
        Assert.That(timeline.ToString(), Is.EqualTo("g@0+5 0-4, a@1 0-4, x@2 0-4, y@3 0-4, b@4 0-4, c@5 0-4"));
    }

    // Another row in the group, or one that it grows by, would leave its last one out.
    [TestCase("g@0+2 0-4, a@1 0-4, b@2 0-4, x@4 0-4", "g", -2)]
    [TestCase("o@0+3 0-9, g@1+2 0-9, a@2 0-9, b@3 0-9, x@5 0-4", "o", -2)]
    [TestCase("o@0+2 0-9, g@1+1 0-9, a@2 0-9, other@3 0-20, x@5 0-4", "o", -2)]
    public void AGroupWhoseRowsAnExpressionCountsMakesNoRoom(string elements, string counted, int rows)
    {
        using var timeline = new GroupTestTimeline(elements);
        Element x = timeline["x"];
        ElementGroupService service = Service(timeline);
        Assert.That(service.FindTakenRows(timeline.Scene, [x], x, MediaTime.Zero, rows), Is.Not.Null);

        var count = (IExpressionProperty<int>)timeline[counted].Objects.OfType<PortalObject>().Single().Count;
        count.Expression = Expression.Create<int>("2");
        Assert.That(service.FindTakenRows(timeline.Scene, [x], x, MediaTime.Zero, rows), Is.Null);
        Assert.That(
            service.PutInto(timeline.Scene, timeline["g"], [x], MediaTime.Zero, x.ZIndex.Value + rows),
            Is.False
        );
        Assert.That(timeline.ToString(), Is.EqualTo(elements));
    }

    [Test]
    public void TheSceneReachesToTheEndOfWhatGoesIntoAGroup()
    {
        using var timeline = new GroupTestTimeline("g@0+1 50-58, a@1 50-58, x@4 0-9");
        Assert.That(
            Service(timeline).PutInto(timeline.Scene, timeline["g"], [timeline["x"]], MediaTime.FromSeconds(55)),
            Is.True
        );
        Assert.That(timeline.ToString(), Is.EqualTo("g@0+2 50-58, a@1 50-58, x@2 55-64"));
        Assert.That(timeline.Scene.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(64)));

        timeline.History.Undo();
        Assert.That(timeline.Scene.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(60)));
    }

    [Test]
    public void AMatteThatGoesIntoAGroupWithItsSourceKeepsIt()
    {
        using var timeline = new GroupTestTimeline("g@0+1 0-4, a@1 0-4, other@2 0-9, source@4 0-4, matte@6 0-4");
        timeline["matte"].MatteMode.Value = MatteMode.Alpha;
        timeline["matte"].MatteSourceKind.Value = MatteSourceKind.Layer;
        timeline["matte"].MatteSourceZIndex.Value = 4;

        Assert.That(
            Service(timeline).PutInto(timeline.Scene, timeline["g"], timeline["source", "matte"], MediaTime.Zero),
            Is.True
        );
        Assert.That(timeline.ToString(), Is.EqualTo("g@0+3 0-4, a@1 0-4, source@2 0-4, matte@3 0-4, other@4 0-9"));
        Assert.That(timeline["matte"].MatteSourceZIndex.Value, Is.EqualTo(2));
    }

    [Test]
    public void AGroupWithoutRoomForAllOfThemTakesNone()
    {
        const string Elements = "g@0+1 0-4, a@1 0-4, kept@3 0-4, x@5 0-4, y@6 0-4";
        using var timeline = new GroupTestTimeline(Elements);
        // Recovery keeps its file, so it cannot make room.
        timeline["kept"].SuppressedStorageSource = new SuppressedStorageSource(
            [],
            new Uri("file:///kept.belm"),
            HasNonFallbackIncidents: true
        );

        Assert.That(
            Service(timeline).PutInto(timeline.Scene, timeline["g"], timeline["x", "y"], MediaTime.Zero),
            Is.False
        );
        Assert.That(timeline.ToString(), Is.EqualTo(Elements));
        Assert.That(
            Service(timeline).PutInto(timeline.Scene, timeline["g"], [timeline["x"]], MediaTime.Zero),
            Is.True,
            "there is one free row"
        );
    }

    [Test]
    public void NothingLockedGoesIntoAGroupAndNothingIntoALockedOne()
    {
        using var timeline = new GroupTestTimeline("g@0+1 0-4, a@1 0-4, x@3 0-4");
        timeline["x"].IsLocked.Value = true;
        Assert.That(
            Service(timeline).PutInto(timeline.Scene, timeline["g"], [timeline["x"]], MediaTime.Zero),
            Is.False
        );

        timeline["x"].IsLocked.Value = false;
        timeline["g"].IsLocked.Value = true;
        Assert.That(
            Service(timeline).PutInto(timeline.Scene, timeline["g"], [timeline["x"]], MediaTime.Zero),
            Is.False
        );
        Assert.That(timeline["x"].ZIndex.Value, Is.EqualTo(3));
    }

    [Test]
    public void NothingGoesIntoAGroupFromWhichItReachesIntoALockedOne()
    {
        const string Elements = "g@0+1 0-4, next@0+4 5-9, a@1 0-4, b@1 5-9, x@6 0-8";
        using var timeline = new GroupTestTimeline(Elements);
        timeline["next"].IsLocked.Value = true;
        Assert.That(
            Service(timeline).PutInto(timeline.Scene, timeline["g"], [timeline["x"]], MediaTime.Zero),
            Is.False
        );
        Assert.That(timeline.ToString(), Is.EqualTo(Elements));

        timeline["next"].IsLocked.Value = false;
        Assert.That(Service(timeline).PutInto(timeline.Scene, timeline["g"], [timeline["x"]], MediaTime.Zero), Is.True);
        Assert.That(timeline.ToString(), Is.EqualTo("g@0+2 0-4, next@0+4 5-9, a@1 0-4, b@1 5-9, x@2 0-8"));
    }

    [TestCase("g@0+5 0-9, a@1 0-5, b@3 0-5", "g@0+3 0-9, a@1 0-5, b@3 0-5")]
    [TestCase("g@0+5 0-9, late@1 10-12", "g@0+0 0-9, late@1 10-12")]
    [TestCase("outer@0+6 0-9, g@1+5 0-9, a@2 0-5", "outer@0+2 0-9, g@1+1 0-9, a@2 0-5")]
    [TestCase("outer@0+9 0-9, g@1+5 0-9, a@2 0-5", "outer@0+9 0-9, g@1+1 0-9, a@2 0-5")]
    public void ABoxFitsItsContentWhenAsked(string before, string after)
    {
        using var timeline = new GroupTestTimeline(before);
        ElementGroupService service = Service(timeline);

        Assert.That(service.FitToContent(timeline.Scene, timeline["g"]), Is.True);
        Assert.That(timeline.ToString(), Is.EqualTo(after));
        Assert.That(service.FitToContent(timeline.Scene, timeline["g"]), Is.False, "it fits already");

        timeline.History.Undo();
        Assert.That(timeline.ToString(), Is.EqualTo(before));
    }
}
