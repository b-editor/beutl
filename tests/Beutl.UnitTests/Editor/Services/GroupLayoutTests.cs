using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.ProjectSystem;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor.Services;

[TestFixture]
public class GroupLayoutTests
{
    // The boxes as "name: rows", with "empty" and "spare" where they are.
    private static string Boxes(GroupTestTimeline timeline, GroupDrag? drag = null) =>
        string.Join(
            " | ",
            GroupLayout
                .Create(timeline.Scene, drag)
                .Boxes.OrderBy(box => box.Key.ZIndex.Value)
                .ThenBy(box => box.Key.Start.Value)
                .Select(box =>
                    $"{box.Key.Name.Value}: {box.Value.Rows}"
                    + (box.Value.IsEmpty ? " empty" : "")
                    + (box.Value.HasSpareRows ? " spare" : "")
                )
        );

    private static string Outside(GroupTestTimeline timeline, GroupDrag? drag = null) =>
        string.Join(
            " | ",
            GroupLayout
                .Create(timeline.Scene, drag)
                .TimeOutside.OrderBy(item => item.Key.ZIndex.Value)
                .ThenBy(item => item.Key.Start.Value)
                .Select(item =>
                    $"{item.Key.Name.Value}: "
                    + string.Join(
                        ", ",
                        item.Value.Select(part => FormattableString.Invariant($"{part.Start:0.##}-{part.End:0.##}"))
                    )
                )
        );

    [TestCase("g@0+2 0-5, a@1 0-5, b@2 0-5", "g: 2")]
    [TestCase("g@0+5 0-5, a@1 0-5", "g: 5 spare")]
    [TestCase("outer@0+4 0-9, back@1 0-9, g@2+2 1-5, a@3 1-5, b@4 1-5", "outer: 4 | g: 2")]
    // An empty group has a row to drop on, unless something else is there.
    [TestCase("g@0+0 0-5", "g: 1 empty")]
    [TestCase("g@0+1 0-5", "g: 1 empty")]
    [TestCase("g@0+0 0-5, other@1 3-9", "g: 0 empty")]
    [TestCase("g@0+0 0-5, after@1 5-9", "g: 1 empty")]
    [TestCase("g@0+5 0-5, after@1 5-9", "g: 5 empty spare")]
    public void ABoxSaysWhatIsInIt(string elements, string boxes)
    {
        using var timeline = new GroupTestTimeline(elements);
        Assert.That(Boxes(timeline), Is.EqualTo(boxes));
    }

    [Test]
    public void AGroupWithContentOfItsOwnIsNotEmpty()
    {
        using var timeline = new GroupTestTimeline("ahead@0+0 0-5, nested@2+0 0-5");
        timeline["ahead"].Objects.Insert(0, new RectShape());
        ((DrawableGroup)timeline["nested"].Objects[1]).Children.Add(new RectShape());
        Assert.That(Boxes(timeline), Is.EqualTo("ahead: 0 | nested: 0"));

        // The portal throws away what is ahead of it.
        timeline["ahead"].Objects.OfType<PortalObject>().Single().Clear.Value = true;
        Assert.That(Boxes(timeline), Is.EqualTo("ahead: 1 empty | nested: 0"));
    }

    // A drag that is stopped by something leaves the elements where the pointer has them, and a group goes with its content.
    [Test]
    public void ADraggedGroupCoversItsContentWhereverThePointerHasThem()
    {
        using var timeline = new GroupTestTimeline("g@0+1 2-6, a@1 2-6, wall@0 6-10");
        var drag = new GroupDrag(timeline.Scene, timeline["g", "a"]);
        drag.MoveTo(MediaTime.Zero, 0, shownDelta: MediaTime.FromSeconds(3));
        Assert.That(Outside(timeline, drag), Is.Empty);

        // One that comes from before the group is all outside until the pointer has it there.
        using var arriving = new GroupTestTimeline("g@0+2 6-9, a@1 6-9, x@2 0-2");
        drag = new GroupDrag(arriving.Scene, [arriving["x"]]);
        drag.MoveTo(MediaTime.FromSeconds(6), 0, shownDelta: MediaTime.FromSeconds(1));
        Assert.That(Outside(arriving, drag), Is.EqualTo("x: 0-1"));
    }

    [TestCase("g@0+3 2-6, in@1 2-6, after@2 4-8, both@3 0-8", "after: 0.5-1 | both: 0-0.25, 0.75-1")]
    [TestCase("g@0+1 0-4, h@0+1 6-9, a@1 2-10", "a: 0.25-0.5, 0.88-1")]
    [TestCase("outer@0+2 0-4, g@1+1 2-8, a@2 4-10, out@3 0-9", "g: 0.33-1 | a: 0.67-1")]
    public void TheTimeThatAGroupLeavesOut(string elements, string outside)
    {
        using var timeline = new GroupTestTimeline(elements);
        Assert.That(Outside(timeline), Is.EqualTo(outside));
    }

    [Test]
    public void ADragShowsWhatItWouldLeave()
    {
        using var timeline = new GroupTestTimeline("g@0+1 0-4, a@1 0-4, x@3 0-4");
        var drag = new GroupDrag(timeline.Scene, [timeline["x"]]);
        Assert.That(Boxes(timeline, drag), Is.EqualTo("g: 1"));
        Assert.That(drag.GetChange(timeline["x"]), Is.Null);

        drag.MoveTo(MediaTime.FromSeconds(2), -1);
        Assert.That(Boxes(timeline, drag), Is.EqualTo("g: 2"));
        Assert.That(Outside(timeline, drag), Is.EqualTo("x: 0.5-1"));
        Assert.That(drag.GetChange(timeline["x"]), Is.EqualTo((timeline["g"], true)));

        drag.MoveTo(MediaTime.FromSeconds(2), 0);
        Assert.That(Boxes(timeline, drag), Is.EqualTo("g: 1"));
        Assert.That(timeline.ToString(), Is.EqualTo("g@0+1 0-4, a@1 0-4, x@3 0-4"), "a drag writes nothing");
    }

    [Test]
    public void ADragOutOfAGroupSaysSo()
    {
        using var timeline = new GroupTestTimeline("outer@0+3 0-9, g@1+2 0-4, a@2 0-4, x@3 0-4");
        var drag = new GroupDrag(timeline.Scene, [timeline["x"]]);
        drag.MoveTo(MediaTime.Zero, 1);
        Assert.That(Boxes(timeline, drag), Is.EqualTo("outer: 2 | g: 1"));
        Assert.That(drag.GetChange(timeline["x"]), Is.EqualTo((timeline["g"], false)));

        // Out of the inner group in time, it is still on a row of the outer one.
        drag = new GroupDrag(timeline.Scene, [timeline["a"]]);
        drag.MoveTo(MediaTime.FromSeconds(4), 0);
        Assert.That(drag.GetChange(timeline["a"]), Is.EqualTo((timeline["outer"], true)));
    }

    [Test]
    public void ADraggedGroupTakesItsBoxAlong()
    {
        using var timeline = new GroupTestTimeline("g@0+2 0-4, a@1 0-4, b@2 2-6, outer@5+0 0-9");
        var drag = new GroupDrag(timeline.Scene, timeline["g", "a", "b"]);
        drag.MoveTo(MediaTime.FromSeconds(1), 6);
        Assert.That(Boxes(timeline, drag), Is.EqualTo("g: 2 | outer: 3"));
        Assert.That(Outside(timeline, drag), Is.EqualTo("b: 0.5-1"));
        Assert.That(drag.GetChange(timeline["g"]), Is.EqualTo((timeline["outer"], true)));
    }
}
