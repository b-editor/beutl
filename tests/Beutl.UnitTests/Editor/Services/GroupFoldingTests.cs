using Beutl.Configuration;
using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor.Services;

[TestFixture]
public class GroupFoldingTests
{
    private static GroupFolding Fold(GroupTestTimeline timeline, params string[] groups) =>
        GroupFolding.Create(timeline.Scene, element => groups.Contains(element.Name.Value));

    private static string Names(IEnumerable<Element> elements) =>
        string.Join(" ", elements.Select(element => element.Name.Value).Order());

    private static string HiddenRows(GroupFolding folding) =>
        string.Join(" ", Enumerable.Range(0, 12).Where(folding.HidesRow));

    // The stripes from the top: the names, and where they are in the group.
    private static string Stripes(GroupFolding folding, Element group) =>
        string.Join(
            ", ",
            folding
                .Groups[group]
                .Stripes.OrderBy(stripe => stripe.Slot)
                .ThenBy(stripe => stripe.Start)
                .Select(stripe => $"{stripe.Slot}:{stripe.Element.Name.Value} {stripe.Start:0.##}-{stripe.End:0.##}")
        );

    private static string Tail(GroupFolding folding, Element element)
    {
        FoldedTail tail = folding.Tails[element];
        return $"{tail.Group.Name.Value} {tail.Line}: "
            + string.Join(" ", tail.Parts.Select(part => $"{part.Start:0.##}-{part.End:0.##}"));
    }

    [Test]
    public void AFoldedGroupHidesItsContentAndTheRowsThatHoldNothingElse()
    {
        using var timeline = new GroupTestTimeline(
            "video@0 0-9, g@1+4 2-6, a@2 2-6, b@3 3-6, c@4 2-4, other@3 7-9, below@6 0-9"
        );
        GroupFolding folding = Fold(timeline, "g");
        Element group = timeline["g"];

        Assert.Multiple(() =>
        {
            Assert.That(Names(folding.Hidden), Is.EqualTo("a b c"));
            Assert.That(
                HiddenRows(folding),
                Is.EqualTo("2 4 5"),
                "row 3 holds something else, row 5 is a spare one of the group"
            );
            Assert.That((folding.GetLines(1), folding.GetLines(0)), Is.EqualTo((1, 0)));
            Assert.That(folding.Tails, Is.Empty);
            Assert.That(Stripes(folding, group), Is.EqualTo("0:a 0-1, 1:b 0.25-1, 2:c 0-0.5"));
            Assert.That(
                new[] { "a", "other" }.Select(name => folding.IsIn(group)(timeline[name])),
                Is.EqualTo(new[] { true, false })
            );
        });
    }

    [Test]
    public void NothingIsFoldedUntilAGroupIs()
    {
        using var timeline = new GroupTestTimeline("g@0+1 0-5, a@1 0-5");
        Assert.That(Fold(timeline), Is.SameAs(GroupFolding.None));
        Assert.That(Fold(timeline, "a"), Is.SameAs(GroupFolding.None), "an element that is no group cannot be folded");
    }

    [Test]
    public void WhatLastsLongerShowsBesideTheBarOnLinesOfItsOwn()
    {
        using var timeline = new GroupTestTimeline("g@0+4 4-8, early@1 2-8, late@2 5-10, both@3 0-12, in@4 5-6");
        GroupFolding folding = Fold(timeline, "g");

        Assert.Multiple(() =>
        {
            Assert.That(Tail(folding, timeline["early"]), Is.EqualTo("g 0: 0-0.33"));
            Assert.That(
                Tail(folding, timeline["late"]),
                Is.EqualTo("g 0: 0.6-1"),
                "the other side has lines of its own"
            );
            Assert.That(
                Tail(folding, timeline["both"]),
                Is.EqualTo("g 1: 0-0.33 0.67-1"),
                "both parts are on one line"
            );
            Assert.That(folding.Tails, Has.Count.EqualTo(3));
            Assert.That(folding.Groups[timeline["g"]].Lines, Is.EqualTo(2));
            // The stripe of one that shows beside the bar is in the middle of its line there.
            Assert.That(
                Stripes(folding, timeline["g"]),
                Is.EqualTo("0:in 0.25-0.5, 1:late 0.25-1, 2:early 0-1, 6:both 0-1")
            );
        });
    }

    // What an inner group holds can lie before the outer one, or after it.
    [Test]
    public void ContentThatNeverMeetsTheFoldedGroupShowsAsLongAsItIs()
    {
        using var timeline = new GroupTestTimeline("out@0+3 4-8, in@1+2 2-10, before@2 2-3, after@3 9-10");
        GroupFolding folding = Fold(timeline, "out");
        Assert.That(Tail(folding, timeline["before"]), Does.EndWith(": 0-1"));
        Assert.That(Tail(folding, timeline["after"]), Does.EndWith(": 0-1"));
    }

    [Test]
    public void AFoldedGroupInAFoldedOneIsContentOfIt()
    {
        using var timeline = new GroupTestTimeline("out@0+4 0-10, back@1 0-10, in@2+2 2-6, a@3 2-6, b@4 2-8");
        GroupFolding inner = Fold(timeline, "in");
        GroupFolding outer = Fold(timeline, "in", "out");

        Assert.Multiple(() =>
        {
            Assert.That(
                (Names(inner.Hidden), Names(inner.Groups.Keys), HiddenRows(inner)),
                Is.EqualTo(("a b", "in", "3 4"))
            );
            Assert.That(Tail(inner, timeline["b"]), Is.EqualTo("in 0: 0.67-1"));
            Assert.That(
                (Names(outer.Hidden), Names(outer.Groups.Keys), HiddenRows(outer)),
                Is.EqualTo(("a b back in", "out", "1 2 3 4"))
            );
            Assert.That(outer.Tails, Is.Empty, "the outer group covers all of it");
            Assert.That(
                Stripes(outer, timeline["out"]),
                Is.EqualTo("0:back 0-1, 1:a 0.2-0.6, 2:b 0.2-0.8"),
                "the bar of the inner group has no stripe"
            );
        });
    }

    [Test]
    public void AnElementInTwoFoldedGroupsShowsOnlyWhereNeitherIs()
    {
        using var timeline = new GroupTestTimeline("g@0+1 0-4, h@0+1 4-8, long@1 0-10");
        GroupFolding folding = Fold(timeline, "g", "h");
        Assert.That(Tail(folding, timeline["long"]), Is.EqualTo("h 0: 0.8-1"), "beside the last one");
        Assert.That(
            folding.FindTails(new TimeRange(MediaTime.FromSeconds(7), MediaTime.FromSeconds(1)), 0, 0),
            Is.Empty
        );
        Assert.That(
            folding.FindTails(new TimeRange(MediaTime.FromSeconds(7), MediaTime.FromSeconds(2)), 0, 0),
            Is.EqualTo(new[] { timeline["long"] })
        );
        Assert.That(
            folding.FindTails(new TimeRange(MediaTime.FromSeconds(7), MediaTime.FromSeconds(2)), 1, 3),
            Is.Empty
        );
    }

    [Test]
    public void ThePartsBesideTwoBarsOnARowDoNotMeet()
    {
        using var timeline = new GroupTestTimeline("g@0+2 0-4, h@0+2 6-9, a@1 0-7, b@2 5-9, c@2 1-4, late@2 9-12");
        GroupFolding folding = Fold(timeline, "g", "h");
        Assert.Multiple(() =>
        {
            Assert.That(
                Tail(folding, timeline["b"]),
                Is.EqualTo("h 1: 0-0.25"),
                "beside a, which is on the first line"
            );
            Assert.That(folding.Groups.Values.Select(group => group.Lines), Is.EqualTo(new[] { 1, 2 }));
        });
    }

    [Test]
    public void APartBesideABarGoesBelowTheNextBar()
    {
        using var timeline = new GroupTestTimeline("g@0+3 0-4, h@0+1 5-9, a@1 0-4, long@3 1-8, b@1 5-9");
        GroupFolding folding = Fold(timeline, "g", "h");
        Assert.That(Tail(folding, timeline["long"]), Is.EqualTo("g 1: 0.43-1"));
        Assert.That(timeline["g", "h"].Select(group => folding.Groups[group].Lines), Is.EqualTo(new[] { 2, 1 }));
    }

    [Test]
    public void BothPartsOfAGroupThatIsCutHaveTheirOwnLines()
    {
        using var timeline = new GroupTestTimeline("g@1+3 1-3, a@2 1-3, b@3 1.2-3.6, c@4 0.7-2");
        new ElementStructureService(timeline.History, new EditorConfig(), new DecoderRegistry(new())).Split(
            timeline.Scene,
            [timeline["g"]],
            MediaTime.FromSeconds(1.8)
        );
        GroupFolding folding = GroupFolding.Create(timeline.Scene, element => element.Name.Value == "g");
        Assert.That(
            folding.Tails.Values.Select(tail => (tail.Group.Start.Value.ToSeconds(), tail.Line)),
            Is.EquivalentTo(new[] { (1.0, 0), (1.8, 0) })
        );
        Assert.That(folding.Groups.Values.Select(group => group.Lines), Is.EqualTo(new[] { 1, 1 }));
    }

    [Test]
    public void WhatABarShowsStandsForWhatItHides()
    {
        using var timeline = new GroupTestTimeline("g@1+3 1-3, a@2 1-3, b@3 1-4, other@4 5-6, c@4 1-2");
        GroupFolding folding = Fold(timeline, "g");
        Assert.Multiple(() =>
        {
            Assert.That(
                timeline["a", "b", "other", "g"].Select(element => folding.GetShown(element).Name.Value),
                Is.EqualTo(new[] { "g", "b", "other", "g" })
            );
            Assert.That(Enumerable.Range(0, 6).Select(folding.GetShownRow), Is.EqualTo(new[] { 0, 1, 1, 1, 4, 5 }));
        });
    }

    [Test]
    public void GroupsBesideEachOtherHideTheirRowsTogether()
    {
        using var timeline = new GroupTestTimeline(
            "g@1+2 0-4, a@2 0-4, b@3 0-4, h@2+3 5-9, c@4 5-9, d@5 5-9, i@7+1 0-4, e@8 0-4"
        );
        GroupFolding folding = Fold(timeline, "g", "h", "i");
        Assert.Multiple(() =>
        {
            Assert.That(HiddenRows(folding), Is.EqualTo("3 4 5 8"), "row 2 has the bar of h");
            Assert.That(
                Enumerable.Range(0, 10).Select(folding.GetShownRow),
                Is.EqualTo(new[] { 0, 1, 2, 1, 1, 1, 6, 7, 7, 9 })
            );
            Assert.That(
                Enumerable.Range(0, 10).Select(folding.GetLines),
                Is.EqualTo(new[] { 0, 1, 1, 0, 0, 0, 0, 1, 0, 0 })
            );
        });
    }

    [Test]
    public void RowsWithoutALineOfTheirOwnAreLeftOut()
    {
        using var timeline = new GroupTestTimeline(
            "g@0+6 0-6, "
                + string.Join(", ", Enumerable.Range(1, 6).Select(row => $"a{row}@{row} 0-3, b{row}@{row} 3-6"))
        );
        Assert.That(
            Stripes(Fold(timeline, "g"), timeline["g"]),
            Is.EqualTo("0:a1 0-0.5, 0:b1 0.5-1, 1:a2 0-0.5, 1:b2 0.5-1, 2:a3 0-0.5, 2:b3 0.5-1, 3:a4 0-0.5, 3:b4 0.5-1")
        );
    }

    [Test]
    public void AGroupWithACountThatIsTooLargeHidesNoMoreThanItsRows()
    {
        using var timeline = new GroupTestTimeline("g@0+2147483647 0-5, a@1 0-5, other@4 6-9");
        GroupFolding folding = Fold(timeline, "g");
        Assert.That(HiddenRows(folding), Is.EqualTo("1 2 3 5 6 7 8 9 10 11"));
    }
}
