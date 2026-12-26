using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor.Services;

[TestFixture]
public class GroupContentItemTests
{
    // The names of the elements, after a dot for each group that they are in.
    private static string Read(GroupTestTimeline timeline, string group) =>
        string.Join(
            " ",
            GroupContentItem
                .Read(timeline.Scene, GroupElement.Of(timeline[group])!.Value)
                .Select(item => new string('.', item.Depth) + item.Element.Name.Value)
        );

    [Test]
    public void TheElementsComeInTheOrderOfTheirRowsWithWhatAGroupHoldsRightAfterIt()
    {
        using var timeline = new GroupTestTimeline(
            "out@0+6 0-10, back@1 0-10, title@2+3 1-6, text@3 1-6, deco@4+1 2-5, line@5 2-5, late@3 7-9, early@3 6-7, front@6 0-10"
        );
        Assert.That(Read(timeline, "out"), Is.EqualTo("back title .text .deco ..line early late front"));
    }

    [Test]
    public void AnElementInTwoOfTheGroupsIsListedOnce()
    {
        using var timeline = new GroupTestTimeline("out@0+2 0-10, a@1+1 0-5, b@1+1 5-10, long@2 0-10");
        Assert.That(Read(timeline, "out"), Is.EqualTo("a .long b"));
    }
}
