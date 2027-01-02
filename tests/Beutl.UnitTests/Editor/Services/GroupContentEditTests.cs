using Beutl.Configuration;
using Beutl.Editor.Services;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor.Services;

// Every edit of elements that a group holds, or that come into it, leaves the box around its content.
[TestFixture]
public class GroupContentEditTests
{
    private static readonly EditorConfig s_config = new();

    private static ElementMoveService Moves(GroupTestTimeline timeline)
        => new(timeline.History, s_config, new ElementDuplicateService(timeline.History, s_config));

    private static ElementStructureService Structure(GroupTestTimeline timeline)
        => new(timeline.History, s_config, new DecoderRegistry(new()));

    private static MediaTime Seconds(double seconds) => MediaTime.FromSeconds(seconds);

    // Everything a command on the element acts on.
    private static Element[] Targets(GroupTestTimeline timeline, params string[] names)
        => DuplicateHelper.FindTargets(timeline.Scene, timeline[names].Select(element => element.Id.Value));

    // Runs the edit, checks that one undo takes it back, and gives the timeline after it.
    private static string Edit(GroupTestTimeline timeline, Action edit)
    {
        string before = timeline.ToString();
        int undoCount = timeline.History.UndoCount;
        edit();
        string after = timeline.ToString();
        if (after != before)
        {
            Assert.That(timeline.History.UndoCount, Is.EqualTo(undoCount + 1));
            timeline.History.Undo();
            Assert.That(timeline.ToString(), Is.EqualTo(before));
            timeline.History.Redo();
        }

        return after;
    }

    private static string Move(string timelineText, string[] names, double seconds, int rows)
    {
        using var timeline = new GroupTestTimeline(timelineText);
        return Edit(timeline, () => Moves(timeline).Move(timeline.Scene, Targets(timeline, names), Seconds(seconds), rows));
    }

    [TestCase(1, 0, "g@0+2 1-6, a@1 1-3, b@2 4-8, out@4 0-9")]
    [TestCase(0, 1, "g@1+2 0-5, a@2 0-2, b@3 3-7, out@4 0-9")]
    public void TheBarTakesItsContentAlong(double seconds, int rows, string after)
        => Assert.That(Move("g@0+2 0-5, a@1 0-2, b@2 3-7, out@4 0-9", ["g"], seconds, rows), Is.EqualTo(after));

    [Test]
    public void WhatIsLinkedWithTheContentGoesAlongToo()
    {
        using var timeline = new GroupTestTimeline("g@0+1 0-5, a@1 0-5, sound@3 0-5");
        timeline.Scene.Groups.Add([timeline["a"].Id.Value, timeline["sound"].Id.Value]);

        Assert.That(Targets(timeline, "g").Select(element => element.Name.Value), Is.EqualTo(new[] { "g", "a", "sound" }));
        Assert.That(Targets(timeline, "sound").Select(element => element.Name.Value), Is.EqualTo(new[] { "a", "sound" }));
    }

    // The row right below the content takes an element in, and the box grows to it.
    [TestCase("g@0+1 0-5, a@1 0-5, x@3 0-5", 0, -1, "g@0+2 0-5, a@1 0-5, x@2 0-5")]
    [TestCase("g@0+0 0-5, x@2 0-5", 0, -1, "g@0+1 0-5, x@1 0-5")]
    [TestCase("g@0+2 0-9, a@1 0-5, b@2 0-3, x@3 5-7", 0, -1, "g@0+2 0-9, a@1 0-5, b@2 0-3, x@2 5-7")]
    // Not when it is somewhere else, comes from the same row, or others are on the row already.
    [TestCase("g@0+1 0-5, a@1 0-5, x@4 0-5", 0, -1, "g@0+1 0-5, a@1 0-5, x@3 0-5")]
    [TestCase("g@0+1 0-5, a@1 0-5, x@3 5-7", 0, -1, "g@0+1 0-5, a@1 0-5, x@2 5-7")]
    [TestCase("g@0+1 0-5, a@1 0-5, x@2 6-8", -3, 0, "g@0+1 0-5, a@1 0-5, x@2 3-5")]
    [TestCase("g@0+1 0-5, a@1 0-5, other@2 0-2, x@3 3-5", 0, -1, "g@0+1 0-5, a@1 0-5, other@2 0-2, x@2 3-5")]
    // A box with rows to spare keeps its rows.
    [TestCase("g@0+3 0-5, a@1 0-5, x@4 0-5", 0, -1, "g@0+3 0-5, a@1 0-5, x@3 0-5")]
    [TestCase("g@0+3 0-5, a@1 0-5, x@5 0-5", 0, -1, "g@0+3 0-5, a@1 0-5, x@4 0-5")]
    public void AnElementMovedIn(string before, double seconds, int rows, string after)
        => Assert.That(Move(before, ["x"], seconds, rows), Is.EqualTo(after));

    [TestCase("g@0+2 0-5, a@1 0-5, x@2 0-5", 0, 1, "g@0+1 0-5, a@1 0-5, x@3 0-5")]
    [TestCase("g@0+2 0-5, a@1 0-5, x@2 0-5", 6, 0, "g@0+1 0-5, a@1 0-5, x@2 6-11")]
    [TestCase("g@0+1 0-5, x@1 0-5", 0, 1, "g@0+0 0-5, x@2 0-5")]
    [TestCase("g@0+3 0-5, a@2 0-5, x@3 0-5", 0, 1, "g@0+2 0-5, a@2 0-5, x@4 0-5")]
    [TestCase("g@0+4 0-5, a@1 0-5, x@2 0-5", 0, 3, "g@0+4 0-5, a@1 0-5, x@5 0-5")]
    public void AnElementMovedOut(string before, double seconds, int rows, string after)
        => Assert.That(Move(before, ["x"], seconds, rows), Is.EqualTo(after));

    [TestCase("g@0+3 0-5, a@1 0-5, x@3 0-5", 0, -1, "g@0+2 0-5, a@1 0-5, x@2 0-5")]
    [TestCase("g@0+3 0-5, a@1 0-5, x@3 0-4", 2, 0, "g@0+3 0-5, a@1 0-5, x@3 2-6")]
    [TestCase("g@0+3 0-5, x@1 0-5, b@2 0-5, c@3 0-5", 0, 3, "g@0+4 0-5, b@2 0-5, c@3 0-5, x@4 0-5")]
    public void AnElementMovedWithin(string before, double seconds, int rows, string after)
        => Assert.That(Move(before, ["x"], seconds, rows), Is.EqualTo(after));

    [Test]
    public void AGroupMovedIntoAnotherBringsItsRows()
    {
        const string Timeline = "outer@0+1 0-9, x@1 0-9, g@3+3 1-5, a@4 1-5, b@6 1-9";
        Assert.That(Move(Timeline, ["g"], 0, -1), Is.EqualTo("outer@0+5 0-9, x@1 0-9, g@2+3 1-5, a@3 1-5, b@5 1-9"));
        Assert.That(Move("outer@0+5 0-9, x@1 0-9, g@2+3 1-5, a@3 1-5, b@5 1-9", ["g"], 0, 1), Is.EqualTo(Timeline));
    }

    [Test]
    public void TheBoxOfAnOuterGroupFollowsTheInnerOne()
    {
        // The inner box grows to take x in, so the outer one has to reach further too.
        Assert.That(Move("outer@0+2 0-9, g@1+1 0-9, a@2 0-9, x@4 0-9", ["x"], 0, -1),
            Is.EqualTo("outer@0+3 0-9, g@1+2 0-9, a@2 0-9, x@3 0-9"));
        Assert.That(Move("outer@0+3 0-9, g@1+2 0-9, a@2 0-9, x@3 0-9", ["x"], 0, 1),
            Is.EqualTo("outer@0+2 0-9, g@1+1 0-9, a@2 0-9, x@4 0-9"));
    }

    [Test]
    public void ALockedGroupTakesNothingIn()
    {
        using var timeline = new GroupTestTimeline("g@0+2 0-9, a@1 0-9, b@2 0-3, x@3 4-6");
        timeline["g"].IsLocked.Value = true;
        timeline.History.Commit("Lock");

        Assert.That(Moves(timeline).Move(timeline.Scene, [timeline["x"]], MediaTime.Zero, -1), Is.EqualTo(ElementMoveOutcome.None));
        Assert.That(Moves(timeline).Move(timeline.Scene, Targets(timeline, "g"), Seconds(1), 0), Is.EqualTo(ElementMoveOutcome.None));

        // Next to a locked box its row stays its own.
        Assert.That(Moves(timeline).Move(timeline.Scene, [timeline["x"]], Seconds(1), 1), Is.EqualTo(ElementMoveOutcome.Moved));
        Assert.That(Moves(timeline).Move(timeline.Scene, [timeline["x"]], MediaTime.Zero, -1), Is.EqualTo(ElementMoveOutcome.Moved));
        Assert.That(timeline.ToString(), Is.EqualTo("g@0+2 0-9, a@1 0-9, b@2 0-3, x@3 5-7"));

        // A copy finds its place outside the box, too.
        Assert.That(new ElementDuplicateService(timeline.History, s_config)
            .DuplicateAtClickedPosition(timeline.Scene, [timeline["x"]], Seconds(5), 2, null).Success, Is.True);
        Assert.That(timeline.Scene.GroupElements.Single().GetMembers(timeline.Scene), Is.EquivalentTo(new[] { timeline["a"], timeline["b"] }));
    }

    [Test]
    public void NothingComesIntoALockedGroupByTheWay()
    {
        const string Elements = "g@0+3 5-9, wall@1 2-4, a@2 5-9, x@4 0-2";
        using var timeline = new GroupTestTimeline(Elements);
        timeline["g"].IsLocked.Value = true;
        timeline.History.Commit("Lock");

        // Beside the wall the only place is in the group.
        (MediaTime Start, int Layer) preview = ElementMoveService.PreviewMove(timeline.Scene, [timeline["x"]], timeline["x"], Seconds(2.5), -3);
        Assert.That(preview, Is.EqualTo((MediaTime.Zero, 4)));
        Assert.That(Moves(timeline).Move(timeline.Scene, [timeline["x"]], Seconds(2.5), -3), Is.EqualTo(ElementMoveOutcome.None));

        using var nudge = new ElementNudgeService(timeline.History, s_config);
        nudge.Nudge(timeline.Scene, [timeline["wall"]], 45);
        nudge.Flush();

        // Its last row is free, but one that is put there would be one of its rows.
        new LayerMoveService(timeline.History).ApplyMove(timeline.Scene, 4, 3, [timeline["x"]]);
        Assert.That(timeline.ToString(), Is.EqualTo(Elements));
    }

    [Test]
    public void ARipplePutsNothingIntoALockedGroup()
    {
        using var timeline = new GroupTestTimeline("g@0+1 4-5, x@1 0-2, y@1 6-7, z@1 8-9");
        timeline["g"].IsLocked.Value = true;
        timeline.History.Commit("Lock");
        Structure(timeline).Delete(timeline.Scene, [timeline["x"]], ripple: true);
        Assert.That(timeline.ToString(), Is.EqualTo("g@0+1 4-5, y@1 6-7, z@1 8-9"));

        // One that gets longer pushes the next one on, so that they do not overlap.
        using var growing = new GroupTestTimeline("g@0+1 4-5, x@1 0-1, y@1 1-2");
        growing["g"].IsLocked.Value = true;
        growing.History.Commit("Lock");
        new ElementResizeService(growing.History, s_config, new DecoderRegistry(new()))
            .Resize(growing.Scene, [new(growing["x"], Seconds(0), Seconds(4), 1)], ripple: true);
        Assert.That(growing.ToString(), Is.EqualTo("g@0+1 4-5, x@1 0-4, y@1 4-5"));
    }

    [Test]
    public void AnElementIsAskedForItsLockOnceForEachGroupAroundIt()
    {
        using var timeline = new GroupTestTimeline(
            string.Join(", ", Enumerable.Range(0, 40).Select(row => $"g{row}@{row}+{40 - row} 0-9")) + ", x@40 0-9, other@50+0 0-9");
        timeline["other"].IsLocked.Value = true;
        Assert.That(timeline.Scene.IsElementLocked(timeline["x"]), Is.False);
        timeline["g0"].IsLocked.Value = true;
        Assert.That(timeline.Scene.IsElementLocked(timeline["x"]), Is.True);
    }

    // A group and what is in it can both be between others on their rows. A change of speed is the group that slides.
    [Test]
    public void AGroupAndItsContentSlideOnce()
    {
        using var timeline = new GroupTestTimeline("f@0 0-2, b@0 4-6, c@1 0-2, m@1 2-4, d@1 4-6");
        timeline.Add("g@0+1 2-4", new DrawableTimeController());
        timeline.History.Commit("Group");
        var service = new ElementResizeService(timeline.History, s_config, new DecoderRegistry(new()));
        ElementSlideLane[] lanes =
        [
            new(timeline["f"], [timeline["g"]], timeline["b"]),
            new(timeline["c"], [timeline["m"]], timeline["d"]),
        ];
        Assert.That(Edit(timeline, () => service.Slide(timeline.Scene, lanes, Seconds(1))),
            Is.EqualTo("f@0 0-3, g@0+1 3-5, b@0 5-6, c@1 0-3, m@1 3-5, d@1 5-6"));
    }

    [Test]
    public void ACountWithAnExpressionIsNeverWritten()
    {
        using var timeline = new GroupTestTimeline("g@0+1 0-5, a@1 0-5, x@3 0-5");
        timeline["g"].Objects.OfType<PortalObject>().Single().Count.Expression
            = new StringExpression<int>("1");
        Moves(timeline).Move(timeline.Scene, [timeline["x"]], MediaTime.Zero, -1);
        Assert.That(timeline.RowsOf("g"), Is.EqualTo(1));
    }

    [Test]
    public void TheDragOfOneElementKeepsTheBoxToo()
    {
        using var timeline = new GroupTestTimeline("g@0+1 0-5, a@1 0-5, x@3 0-5");
        var service = new ElementResizeService(timeline.History, s_config, new DecoderRegistry(new()));
        Assert.That(Edit(timeline, () => service.Resize(timeline.Scene, [new(timeline["x"], Seconds(1), Seconds(5), 2)])),
            Is.EqualTo("g@0+2 0-5, a@1 0-5, x@2 1-6"));

        // A trim of the group changes its time, not its rows, so that its content is back when it is made longer again.
        Assert.That(Edit(timeline, () => service.Resize(timeline.Scene, [new(timeline["g"], Seconds(0), Seconds(0.5), 0)])),
            Is.EqualTo("g@0+2 0-0.5, a@1 0-5, x@2 1-6"));
        service.Resize(timeline.Scene, [new(timeline["g"], Seconds(0), Seconds(5), 0)]);
        Assert.That(Edit(timeline, () => service.Resize(timeline.Scene, [new(timeline["x"], Seconds(5.5), Seconds(0.5), 2)])),
            Is.EqualTo("g@0+1 0-5, a@1 0-5, x@2 5.5-6"), "a part cut off the time of the group is out of it");
    }

    [Test]
    public void ADeletedOrCutElementLetsTheBoxDrawBack()
    {
        using var timeline = new GroupTestTimeline("g@0+3 0-5, a@1 0-5, b@2 0-5, x@3 0-5");
        Assert.That(Edit(timeline, () => Structure(timeline).Delete(timeline.Scene, [timeline["x"]])),
            Is.EqualTo("g@0+2 0-5, a@1 0-5, b@2 0-5"));
        Assert.That(Edit(timeline, () => Structure(timeline).Delete(timeline.Scene, [timeline["a"]])),
            Is.EqualTo("g@0+2 0-5, b@2 0-5"), "a gap above the content stays");
        Assert.That(Edit(timeline, () => Structure(timeline).Delete(timeline.Scene, Targets(timeline, "g"))), Is.Empty);
    }

    [Test]
    public void ANudgeOutOfTheGroupLetsTheBoxDrawBack()
    {
        using var timeline = new GroupTestTimeline("g@0+2 0-5, a@1 0-5, x@2 4-6");
        using var nudge = new ElementNudgeService(timeline.History, s_config);
        nudge.Nudge(timeline.Scene, [timeline["x"]], 15);
        Assert.That(timeline.RowsOf("g"), Is.EqualTo(2));
        nudge.Nudge(timeline.Scene, [timeline["x"]], 15);
        nudge.Flush();
        Assert.That(timeline.ToString(), Is.EqualTo("g@0+1 0-5, a@1 0-5, x@2 5-7"));

        timeline.History.Undo();
        Assert.That(timeline.ToString(), Is.EqualTo("g@0+2 0-5, a@1 0-5, x@2 4-6"));
    }

    [Test]
    public void ASplitCutsTheContentAndFitsBothHalves()
    {
        using var timeline = new GroupTestTimeline("g@0+3 0-6, a@1 0-6, b@2 0-3, c@3 0-2, far@4 0-9");
        Assert.That(Edit(timeline, () => Structure(timeline).Split(timeline.Scene, Targets(timeline, "g"), Seconds(4))),
            Is.EqualTo("g@0+3 0-4, g@0+1 4-6, a@1 0-4, a@1 4-6, b@2 0-3, c@3 0-2, far@4 0-9"));

        using var nested = new GroupTestTimeline("outer@0+3 4-9, inner@1+2 0-6, a@2 0-6, b@3 0-3");
        Assert.That(Edit(nested, () => Structure(nested).Split(nested.Scene, Targets(nested, "inner"), Seconds(4))),
            Is.EqualTo("outer@0+2 4-9, inner@1+2 0-4, inner@1+1 4-6, a@2 0-4, a@2 4-6, b@3 0-3"));

        using var spare = new GroupTestTimeline("g@0+5 0-6, a@1 0-6, b@2 0-3");
        Assert.That(Edit(spare, () => Structure(spare).Split(spare.Scene, Targets(spare, "g"), Seconds(4))),
            Is.EqualTo("g@0+5 0-4, g@0+5 4-6, a@1 0-4, a@1 4-6, b@2 0-3"));
    }

    // A group leaves its gap on all of its rows, and one that closes it takes its content along.
    [TestCase("g@0+2 0-5, a@1 0-5, b@2 1-4, loose@2 6-8, h@0+2 9-14, c@1 9-12, d@2 10-14, row@3 6-8", "g",
        "h@0+2 4-9, c@1 4-7, loose@2 1-3, d@2 5-9, row@3 6-8")]
    [TestCase("x@0 0-2, g@0+1 3-6, a@1 3-5, other@1 7-9", "x", "g@0+1 1-4, a@1 1-3, other@1 7-9")]
    // The elements below an effect stay when others are in their way, and close up among themselves as ever.
    [TestCase("x@0 0-2, g@0+1 4-8, a@1 0-4, b@1 4-8", "x", "g@0+1 2-6, a@1 0-4, b@1 4-8")]
    [TestCase("g@0+1 0-9, x@1 0-2, a@1 3-5, b@1 10-12", "x", "g@0+1 0-9, a@1 1-3, b@1 8-10")]
    // What stays of one group is in the way of the content of the next.
    [TestCase("x@0 0-1, g@0+2 10-12, a@1 10-12, c@2 10-12, wall@2 8-10, h@0+1 13-15, b@1 12-15", "x",
        "g@0+2 9-11, h@0+1 12-14, a@1 10-12, b@1 12-15, wall@2 8-10, c@2 10-12")]
    public void ARippleDeleteMovesGroupsAsAWhole(string before, string deleted, string after)
    {
        using var timeline = new GroupTestTimeline(before);
        Assert.That(Edit(timeline, () => Structure(timeline).Delete(timeline.Scene, Targets(timeline, deleted), ripple: true)),
            Is.EqualTo(after));
    }

    [Test]
    public void ARippleDeleteOfTheBarAloneLeavesItsContentAndTheRowsOfItAlone()
    {
        // As an agent can ask for it.
        using var timeline = new GroupTestTimeline("g@0+1 0-5, a@1 1-3, loose@1 6-7, x@0 6-8");
        Assert.That(Edit(timeline, () => Structure(timeline).Delete(timeline.Scene, [timeline["g"]], ripple: true)),
            Is.EqualTo("x@0 1-3, a@1 1-3, loose@1 6-7"));
    }

    [TestCase("g@0+1 0-5, a@1 0-3, loose@1 6-7, h@0+1 8-10, b@1 8-10", 0, 3, "g@0+1 0-3, h@0+1 6-8, a@1 0-3, loose@1 4-5, b@1 6-8")]
    [TestCase("g@0+1 0-5, a@1 0-3, loose@1 6-7, h@0+1 8-10, b@1 8-10", 0, 6, "g@0+1 0-6, h@0+1 9-11, a@1 0-3, loose@1 7-8, b@1 9-11")]
    [TestCase("g@0+1 0-5, a@1 4-5, loose@1 6-7", 0, 3, "g@0+1 0-3, a@1 4-5, loose@1 6-7")]
    [TestCase("h@0+1 0-2, b@1 0-2, g@0+1 2-6, a@1 4-6", 3, 6, "h@0+1 1-3, g@0+1 3-6, b@1 1-3, a@1 4-6")]
    // It grows as far as there is room for what is before it on its rows.
    [TestCase("g@0+1 4-6, a@1 4-6, loose@1 1-3", 1, 6, "g@0+1 3-6, loose@1 0-2, a@1 4-6")]
    public void ARippleTrimOfAGroupShiftsAllOfItsRows(string before, double start, double end, string after)
    {
        using var timeline = new GroupTestTimeline(before);
        var service = new ElementResizeService(timeline.History, s_config, new DecoderRegistry(new()));
        Assert.That(Edit(timeline, () => service.Resize(
            timeline.Scene, [new(timeline["g"], Seconds(start), Seconds(end - start), 0)], ripple: true)), Is.EqualTo(after));
    }

    [Test]
    public void ARippleTrimOfAGroupPushesNothingOntoALockedElementOrBeforeTheStart()
    {
        using var timeline = new GroupTestTimeline("g@0+2 3-5, a@1 3-5, first@1 0-2, loose@2 6-7, locked@2 9-10");
        timeline["locked"].IsLocked.Value = true;
        timeline.History.Commit("Lock");
        var service = new ElementResizeService(timeline.History, s_config, new DecoderRegistry(new()));

        service.Resize(timeline.Scene, [new(timeline["g"], Seconds(1), Seconds(4), 0)], ripple: true);
        Assert.That(timeline.ToString(), Is.EqualTo("g@0+2 3-5, first@1 0-2, a@1 3-5, loose@2 6-7, locked@2 9-10"));

        service.Resize(timeline.Scene, [new(timeline["g"], Seconds(3), Seconds(9), 0)], ripple: true);
        Assert.That(timeline.ToString(), Is.EqualTo("g@0+2 3-7, first@1 0-2, a@1 3-5, loose@2 8-9, locked@2 9-10"));
    }

    [Test]
    public void AClosedGapMovesGroupsAsAWhole()
    {
        using var timeline = new GroupTestTimeline("x@0 0-2, g@0+1 4-6, a@1 4-6, h@0+1 9-12, b@1 10-11, y@1 0-1");
        var service = new ElementGapService(timeline.History, s_config);
        Assert.That(Edit(timeline, () => service.CloseGapAfter(timeline.Scene, timeline["x"])),
            Is.EqualTo("x@0 0-2, g@0+1 2-4, h@0+1 7-10, y@1 0-1, a@1 2-4, b@1 8-9"));

        // The content keeps its place in its group, rather than closing up to what is before it.
        Assert.That(Edit(timeline, () => service.CloseAllGaps(timeline.Scene)),
            Is.EqualTo("x@0 0-2, g@0+1 2-4, h@0+1 4-7, y@1 0-1, a@1 2-4, b@1 5-6"));
    }

    [Test]
    public void GapsAmongTheContentOfOneGroupClose()
    {
        using var timeline = new GroupTestTimeline("g@0+1 0-20, a@1 0-2, b@1 3-5, c@1 8-9, late@1 22-24");
        Assert.That(Edit(timeline, () => new ElementGapService(timeline.History, s_config).CloseAllGaps(timeline.Scene)),
            Is.EqualTo("g@0+1 0-20, a@1 0-2, b@1 2-4, c@1 4-5, late@1 5-7"));
    }

    // Two that start together stay, whichever comes first, as one of them is the first of the group.
    [TestCase("g@0+1 5-10, x@1 0-1, a@1 6-12, b@1 6-8")]
    [TestCase("g@0+1 5-10, x@1 0-1, b@1 6-8, a@1 6-12")]
    public void ContentThatStartsTogetherKeepsItsPlace(string elements)
    {
        using var timeline = new GroupTestTimeline(elements);
        Assert.That(new ElementGapService(timeline.History, s_config).CloseAllGaps(timeline.Scene), Is.Zero);
        Assert.That(timeline.ToString(), Is.EqualTo(elements));
    }

    [Test]
    public void AGroupThatFollowsAMarkerTakesItsContentAlong()
    {
        using var timeline = new GroupTestTimeline("g@0+2 2-6, a@1 2-4, b@2 3-9, out@3 2-6");
        var marker = new SceneMarker(Seconds(2), "hit");
        timeline.Scene.Markers.Add(marker);
        timeline["g"].FollowMarker.Value = "hit";
        // One that follows the marker itself moves with it once, not twice.
        timeline["b"].FollowOffset.Value = Seconds(1);
        timeline["b"].FollowMarker.Value = "hit";
        timeline.History.Commit("Follow");

        Assert.That(Edit(timeline, () =>
        {
            marker.Time.Value = Seconds(5);
            timeline.History.Commit("Marker");
        }), Is.EqualTo("g@0+2 5-9, a@1 5-7, b@2 6-12, out@3 2-6"));
    }

    [Test]
    public void WhatIsInAGroupThatFollowsTheMarkerItselfMovesOnce()
    {
        using var timeline = new GroupTestTimeline("outer@0+2 2-8, inner@1+1 2-6, a@2 2-4");
        var marker = new SceneMarker(Seconds(2), "hit");
        timeline.Scene.Markers.Add(marker);
        timeline["outer"].FollowMarker.Value = "hit";
        timeline["inner"].FollowMarker.Value = "hit";

        marker.Time.Value = Seconds(5);
        Assert.That(timeline.ToString(), Is.EqualTo("outer@0+2 5-11, inner@1+1 5-9, a@2 5-7"));
    }

    [Test]
    public void AGroupThatFollowsAMarkerStopsWhereItsContentWouldStartBeforeZero()
    {
        using var timeline = new GroupTestTimeline("g@0+1 5-10, a@1 4-6");
        var marker = new SceneMarker(Seconds(5), "hit");
        timeline.Scene.Markers.Add(marker);
        timeline["g"].FollowMarker.Value = "hit";

        marker.Time.Value = Seconds(0);
        Assert.That(timeline.ToString(), Is.EqualTo("g@0+1 1-6, a@1 0-2"));
        marker.Time.Value = Seconds(5);
        Assert.That((timeline["g"].Start.Value, timeline["a"].Start.Value), Is.EqualTo((Seconds(5), Seconds(4))), "it comes back with the marker");
    }

    [TestCase(false)]
    [TestCase(true)]
    public void AGroupStoppedBeforeZeroKeepsItsFollowOffsetWhenTheSceneIsRead(bool embedded)
    {
        using var timeline = new GroupTestTimeline("g@0+1 5-10, a@1 4-6");
        timeline.Scene.Markers.Add(new SceneMarker(Seconds(5), "hit"));
        timeline["g"].FollowMarker.Value = "hit";
        timeline.Scene.Markers[0].Time.Value = Seconds(0);

        Scene loaded;
        if (embedded)
        {
            var json = CoreSerializer.SerializeToJsonObject(timeline.Scene, new CoreSerializerOptions { Mode = CoreSerializationMode.EmbedReferencedObjects });
            loaded = (Scene)CoreSerializer.DeserializeFromJsonObject(json, typeof(Scene));
        }
        else
        {
            CoreSerializer.StoreToUri(timeline.Scene, timeline.Scene.Uri!);
            loaded = CoreSerializer.RestoreFromUri<Scene>(timeline.Scene.Uri!);
        }

        Element group = loaded.Children.Single(element => element.Name.Value == "g");
        Element content = loaded.Children.Single(element => element.Name.Value == "a");
        Assert.That((group.Start.Value, group.FollowOffset.Value), Is.EqualTo((Seconds(1), MediaTime.Zero)));
        loaded.Markers[0].Time.Value = Seconds(5);
        Assert.That((group.Start.Value, content.Start.Value), Is.EqualTo((Seconds(5), Seconds(4))));
    }

    [Test]
    public void AGroupMovedElsewhereIsMeasuredFromWhereItWasSaved()
    {
        using var timeline = new GroupTestTimeline("g@0+1 5-10, a@1 4-6");
        timeline.Scene.Markers.Add(new SceneMarker(Seconds(5), "hit"));
        timeline["g"].FollowMarker.Value = "hit";
        timeline.Scene.Markers[0].Time.Value = Seconds(0);
        var json = CoreSerializer.SerializeToJsonObject(timeline.Scene, new CoreSerializerOptions { Mode = CoreSerializationMode.EmbedReferencedObjects });
        json["Elements"]![0]!["FollowOffset"] = CoreSerializer.SerializeToJsonObject(new Element { FollowOffset = { Value = Seconds(-2) } })["FollowOffset"]!.DeepClone();
        // The content is no longer at zero, so it did not stop the group there.
        json["Elements"]![1]!["Start"] = CoreSerializer.SerializeToJsonObject(new Element { Start = { Value = Seconds(0.5) } })["Start"]!.DeepClone();

        var loaded = (Scene)CoreSerializer.DeserializeFromJsonObject(json, typeof(Scene));

        Assert.That(loaded.Children[0].FollowOffset.Value, Is.EqualTo(Seconds(1)));
    }

    [TestCase(0, 5, "x@0 0-9, y@1 0-9, g@2+2 0-5, a@3 0-5, b@4 0-5")]
    [TestCase(0, 2, "g@0+2 0-5, a@1 0-5, b@2 0-5, x@3 0-9, y@4 0-9")]
    // Between the rows of the group a row joins it; above the first and below the last it does not.
    [TestCase(3, 1, "g@0+3 0-5, x@1 0-9, a@2 0-5, b@3 0-5, y@4 0-9")]
    [TestCase(3, 0, "x@0 0-9, g@1+2 0-5, a@2 0-5, b@3 0-5, y@4 0-9")]
    [TestCase(4, 3, "g@0+2 0-5, a@1 0-5, b@2 0-5, y@3 0-9, x@4 0-9")]
    [TestCase(1, 2, "g@0+2 0-5, b@1 0-5, a@2 0-5, x@3 0-9, y@4 0-9")]
    [TestCase(1, 3, "g@0+1 0-5, b@1 0-5, x@2 0-9, a@3 0-5, y@4 0-9")]
    [TestCase(1, 0, "a@0 0-5, g@1+1 0-5, b@2 0-5, x@3 0-9, y@4 0-9")]
    public void AMovedRow(int from, int to, string after)
    {
        using var timeline = new GroupTestTimeline("g@0+2 0-5, a@1 0-5, b@2 0-5, x@3 0-9, y@4 0-9");
        Element[] row = [.. timeline.Scene.Children.Where(element => element.ZIndex.Value == from)];
        // The rows below the last one are there to drop on, but take nothing further down than the row that moves.
        to = Math.Min(to, 4);

        Assert.That(Edit(timeline, () => new LayerMoveService(timeline.History).ApplyMove(timeline.Scene, from, to, row)),
            Is.EqualTo(after));
    }

    [Test]
    public void AMovedRowTakesTheRowsOfItsGroupsUpToo()
    {
        using var timeline = new GroupTestTimeline("x@0 0-9, g@1+2 0-5, a@2 0-5, b@3 0-5, late@2 6-9, y@4 0-9");
        TimelineLayer named = new() { ZIndex = { Value = 2 }, Name = { Value = "Names" } };
        timeline.Scene.Layers.Add(named);
        timeline.History.Commit("Name");
        Assert.That(Edit(timeline, () => new LayerMoveService(timeline.History).ApplyMove(timeline.Scene, 1, 0, [timeline["g"]])),
            Is.EqualTo("g@0+2 0-5, a@1 0-5, late@1 6-9, b@2 0-5, x@3 0-9, y@4 0-9"));
        Assert.That(named.ZIndex.Value, Is.EqualTo(1));
    }

    [Test]
    public void ARowOfAnInnerGroupMovesTheOuterBox()
    {
        using var timeline = new GroupTestTimeline("outer@0+3 0-9, x@1 0-9, g@2+1 0-9, a@3 0-9, y@4 0-9");
        Assert.That(Edit(timeline, () => new LayerMoveService(timeline.History).ApplyMove(timeline.Scene, 2, 4, [timeline["g"]])),
            Is.EqualTo("outer@0+1 0-9, x@1 0-9, y@2 0-9, g@3+1 0-9, a@4 0-9"));
    }
}
