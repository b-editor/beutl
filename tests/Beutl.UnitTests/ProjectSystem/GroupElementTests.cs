using Beutl.Audio;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.ProjectSystem;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.ProjectSystem;

[TestFixture]
public class GroupElementTests
{
    private static string Names(IEnumerable<Element> elements) =>
        string.Join(
            " ",
            elements
                .OrderBy(element => element.ZIndex.Value)
                .ThenBy(element => element.Start.Value)
                .Select(element => element.Name.Value)
        );

    [Test]
    public void AGroupHoldsWhatOverlapsItOnTheRowsBelow()
    {
        using var timeline = new GroupTestTimeline(
            "above@0 0-5, g@1+2 2-6, first@2 0-3, second@3 5-9, before@2 0-2, after@3 6-9, below@4 2-6, beside@1 0-2"
        );
        // One that ends where the group starts, or starts where it ends, has no time in it.
        GroupElement group = timeline.Scene.GroupElements.Single();

        Assert.Multiple(() =>
        {
            Assert.That(group.Element, Is.SameAs(timeline["g"]));
            Assert.That(Names(group.GetMembers(timeline.Scene)), Is.EqualTo("first second"));
            Assert.That(timeline.Scene.Children.Where(group.Holds), Is.EquivalentTo(group.GetMembers(timeline.Scene)));
        });
    }

    [Test]
    public void WhatAGroupDoesNothingWithIsInItOnlyWithAllOfItsTime()
    {
        using var timeline = new GroupTestTimeline("titles@0+4 2-6, title@1 0-9");
        timeline.Add("music@2 0-9", new SourceSound());
        timeline.Add("effect@3 3-4", new SourceSound());
        timeline.Add("sounds@5+2 2-6", new SoundGroup());
        timeline.Add("voice@6 0-9", new SourceSound());
        timeline.Add("video@7 0-9", new RectShape());

        Assert.Multiple(() =>
        {
            Assert.That(Names(timeline.Scene.GroupElements[0].GetMembers(timeline.Scene)), Is.EqualTo("title effect"));
            Assert.That(Names(timeline.Scene.GroupElements[1].GetMembers(timeline.Scene)), Is.EqualTo("voice"));
        });
    }

    [Test]
    public void AnElementIsAGroupWithOnePortalAndAnObjectBehindIt()
    {
        var element = new Element();
        Assert.That(GroupElement.Of(element), Is.Null);

        element.Objects.Add(new PortalObject());
        element.Objects.Add(new RectShape());
        Assert.That(GroupElement.Of(element), Is.Null, "a portal alone shows other layers but makes nothing of them");

        element.Objects.Add(new DrawableGroup());
        Assert.That(GroupElement.Of(element), Is.Not.Null);

        PortalObject first = element.Objects.OfType<PortalObject>().Single();
        element.AddObject(new DrawableDecorator());
        Assert.That(GroupElement.Of(element)?.Portal, Is.SameAs(first), "what is added to a group works on the group");

        PortalObject second = element.Objects.OfType<PortalObject>().Last();
        second.Count.Value = 2;
        Assert.That(GroupElement.Of(element)?.Portal, Is.SameAs(second), "only this one brings something in");

        first.Count.Value = 1;
        Assert.That(GroupElement.Of(element), Is.Null, "each portal takes rows of its own");

        element.Objects.Clear();
        element.Objects.Add(new DrawableGroup());
        element.Objects.Add(new PortalObject());
        Assert.That(GroupElement.Of(element), Is.Null, "the object is there before the portal brings anything in");
    }

    [Test]
    public void AGroupSpeaksForThePortalsThatOnlyBringItsContentIn()
    {
        using var timeline = new GroupTestTimeline("g@0+1 0-5, a@1 0-5");
        Element element = timeline["g"];
        element.AddObject(new DrawableDecorator());
        PortalObject[] portals = [.. element.Objects.OfType<PortalObject>()];
        GroupElement group = GroupElement.Of(element)!.Value;
        Assert.That(portals.Select(group.Covers), Is.EqualTo(new[] { true, true }));

        portals[1].Clear.Value = true;
        Assert.That(group.Covers(portals[1]), Is.False, "it drops what the first one brought in");
        portals[0].IsEnabled.Value = false;
        Assert.That(group.Covers(portals[0]), Is.False, "it has to be turned on again somewhere");
    }

    [Test]
    public void TheSceneKeepsItsGroupsAsElementsAndTheirObjectsComeAndGo()
    {
        using var timeline = new GroupTestTimeline("g@0+1 0-5, a@1 0-5");
        Scene scene = timeline.Scene;
        int changes = 0;
        scene.GroupElementsChanged += (_, _) => changes++;

        timeline["a"].AddObject(new DrawableGroup());
        Assert.That(scene.GroupElements.Select(group => group.Element.Name.Value), Is.EqualTo(new[] { "g", "a" }));
        timeline["a"].Objects.OfType<PortalObject>().Single().Count.Value = 3;
        Assert.That(scene.GroupElements[1].LastLayer, Is.EqualTo(4));

        timeline["a"].AddObject(new DrawableDecorator());
        PortalObject second = timeline["a"].Objects.OfType<PortalObject>().Last();
        second.Count.Value = 2;
        Assert.That(
            scene.GroupElements.Select(group => group.Element.Name.Value),
            Is.EqualTo(new[] { "g" }),
            "two portals take rows"
        );
        second.Count.Value = 0;
        Assert.That(scene.GroupElements.Select(group => group.Element.Name.Value), Is.EqualTo(new[] { "g", "a" }));
        second.Count.Expression = new StringExpression<int>("2");
        Assert.That(
            scene.GroupElements.Select(group => group.Element.Name.Value),
            Is.EqualTo(new[] { "g" }),
            "an expression can take rows"
        );
        second.Count.Expression = null;
        Assert.That(scene.GroupElements.Select(group => group.Element.Name.Value), Is.EqualTo(new[] { "g", "a" }));

        Element removed = timeline["g"];
        scene.Children.Remove(removed);
        Assert.That(scene.GroupElements.Select(group => group.Element.Name.Value), Is.EqualTo(new[] { "a" }));

        timeline["a"].Objects.Clear();
        Assert.That(scene.GroupElements, Is.Empty);

        scene.Children.Add(removed);
        Assert.That(scene.GroupElements.Single().Element, Is.SameAs(removed));
        Assert.That(changes, Is.GreaterThanOrEqualTo(5));
    }

    [TestCase("move")]
    [TestCase("row")]
    [TestCase("rows")]
    [TestCase("lock")]
    public void AChangeOfAGroupIsReported(string change)
    {
        using var timeline = new GroupTestTimeline("g@0+1 0-5, a@1 0-5");
        int changes = 0;
        timeline.Scene.GroupElementsChanged += (_, _) => changes++;

        timeline["a"].Start.Value = MediaTime.FromSeconds(1);
        timeline["a"].IsLocked.Value = true;
        Assert.That(changes, Is.Zero, "an element that is no group changed");

        Element group = timeline["g"];
        switch (change)
        {
            case "move":
                group.Start.Value = MediaTime.FromSeconds(1);
                break;
            case "row":
                group.ZIndex.Value = 3;
                break;
            case "rows":
                group.Objects.OfType<PortalObject>().Single().Count.Value = 2;
                break;
            case "lock":
                group.IsLocked.Value = true;
                break;
        }

        Assert.That(changes, Is.EqualTo(1));
    }

    [Test]
    public void ALockedGroupLocksEverythingInItAndNothingElse()
    {
        using var timeline = new GroupTestTimeline(
            "outer@0+3 0-10, inner@1+1 0-5, deep@2 0-5, a@3 0-5, late@3 12-15, out@4 0-5"
        );
        Scene scene = timeline.Scene;
        string Locked() => Names(scene.Children.Where(scene.IsElementLocked));

        timeline["inner"].IsLocked.Value = true;
        Assert.That(Locked(), Is.EqualTo("inner deep"));

        timeline["inner"].IsLocked.Value = false;
        timeline["outer"].IsLocked.Value = true;
        Assert.That(Locked(), Is.EqualTo("outer inner deep a"));
        Assert.Multiple(() =>
        {
            Element element = timeline["out"];
            Assert.That(
                scene.IsPlaceLocked(element, 3, new(MediaTime.FromSeconds(6), MediaTime.FromSeconds(1))),
                Is.True,
                "in the group"
            );
            Assert.That(
                scene.IsPlaceLocked(element, 3, new(MediaTime.FromSeconds(10), MediaTime.FromSeconds(1))),
                Is.False,
                "after it"
            );
            Assert.That(
                scene.IsPlaceLocked(element, 4, new(MediaTime.FromSeconds(6), MediaTime.FromSeconds(1))),
                Is.False,
                "below it"
            );
        });
    }

    [Test]
    public void ALockedRowDoesNotLockWhatItsGroupsHold()
    {
        using var timeline = new GroupTestTimeline("g@0+1 0-10, a@1 0-5");
        timeline.Scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 0 }, IsLocked = { Value = true } });

        Assert.Multiple(() =>
        {
            Assert.That(timeline.Scene.IsElementLocked(timeline["g"]), Is.True);
            Assert.That(timeline.Scene.IsElementLocked(timeline["a"]), Is.False);
        });
    }

    [Test]
    public void TheContentsReachThroughTheGroupsInAGroup()
    {
        using var timeline = new GroupTestTimeline("outer@0+2 0-5, inner@1+1 3-9, a@2 0-2, late@2 7-9, out@3 0-9");
        Scene scene = timeline.Scene;

        // The late one is past the end of the outer group, but in the inner one.
        Assert.That(Names(scene.IncludeGroupContents([timeline["outer"]])), Is.EqualTo("outer inner a late"));
        Assert.That(Names(scene.IncludeGroupContents([timeline["a"], timeline["out"]])), Is.EqualTo("a out"));
    }
}
