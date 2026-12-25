using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.ProjectSystem;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor.Services;

[TestFixture]
public class GroupContentsTests
{
    private static GroupContents Read(GroupTestTimeline timeline, string group)
        => GroupContents.Read(timeline.Scene, GroupElement.Of(timeline[group])!.Value);

    private static string Write(GroupContents contents) => string.Join(" ", contents.Items.Select(item =>
        new string('.', item.Depth) + item.Element.Name.Value + (item.Count is { } count ? $"({count})" : "")));

    [Test]
    public void TheElementsComeInTheOrderOfTheirRowsWithWhatAGroupHoldsRightAfterIt()
    {
        using var timeline = new GroupTestTimeline(
            "out@0+6 0-10, back@1 0-10, title@2+3 1-6, text@3 1-6, deco@4+1 2-5, line@5 2-5, late@3 7-9, early@3 6-7, front@6 0-10");
        GroupContents contents = Read(timeline, "out");

        Assert.Multiple(() =>
        {
            Assert.That(Write(contents), Is.EqualTo("back title(2) .text .deco(1) ..line early late front"));
            Assert.That(contents.Count, Is.EqualTo(6));
            Assert.That(contents.IsEmpty, Is.False);
            Assert.That(contents.Count, Is.EqualTo(GroupLayout.Create(timeline.Scene).Boxes[timeline["out"]].Count));
        });
    }

    [Test]
    public void AnElementInTwoOfTheGroupsIsListedOnce()
    {
        using var timeline = new GroupTestTimeline("out@0+2 0-10, a@1+1 0-5, b@1+1 5-10, long@2 0-10");
        Assert.That(Write(Read(timeline, "out")), Is.EqualTo("a(1) .long b(0)"));
    }

    [Test]
    public void AGroupIsEmptyUnlessItsElementBringsSomethingItself()
    {
        using var timeline = new GroupTestTimeline("g@0+0 0-5, below@1 0-5");
        Assert.That(Read(timeline, "g"), Is.EqualTo(new GroupContents([], 0, true)).Using<GroupContents>(
            (a, b) => a.Count == b.Count && a.IsEmpty == b.IsEmpty && a.Items.Count == b.Items.Count));

        timeline["g"].InsertObject(0, new RectShape());
        Assert.That(Read(timeline, "g").IsEmpty, Is.False);
    }
}
