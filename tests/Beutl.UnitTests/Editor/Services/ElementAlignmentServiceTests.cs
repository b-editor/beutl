using System.Collections.Immutable;
using Beutl.Configuration;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor.Services;

[TestFixture]
public class ElementAlignmentServiceTests
{
    // Lines up the named elements and gives the scene afterwards. The playhead is at 4 seconds.
    private static string Align(
        string elements,
        ElementAlignment alignment,
        string names,
        Action<GroupTestTimeline>? prepare = null
    )
    {
        using var timeline = new GroupTestTimeline(elements);
        prepare?.Invoke(timeline);
        timeline.History.Commit("Setup");
        string before = timeline.ToString();
        int undoCount = timeline.History.UndoCount;
        var service = new ElementAlignmentService(timeline.History, new EditorConfig());

        bool moved = service.Align(timeline.Scene, timeline[names.Split(' ')], alignment, MediaTime.FromSeconds(4));
        string after = timeline.ToString();
        Assert.That(moved, Is.EqualTo(after != before));
        Assert.That(timeline.History.UndoCount, Is.EqualTo(undoCount + (moved ? 1 : 0)));
        if (moved)
        {
            timeline.History.Undo();
            Assert.That(timeline.ToString(), Is.EqualTo(before));
        }

        return after;
    }

    [Test]
    public void TheElementsLineUp()
    {
        const string Elements = "a@0 1-3, b@1 2-7, c@2 7-8";
        Assert.Multiple(() =>
        {
            Assert.That(Align(Elements, ElementAlignment.Start, "c a b"), Is.EqualTo("a@0 1-3, b@1 1-6, c@2 1-2"));
            Assert.That(Align(Elements, ElementAlignment.End, "c a b"), Is.EqualTo("a@0 6-8, b@1 3-8, c@2 7-8"));
            Assert.That(Align(Elements, ElementAlignment.Playhead, "c a b"), Is.EqualTo("a@0 4-6, b@1 4-9, c@2 4-5"));
            Assert.That(Align(Elements, ElementAlignment.Sequence, "c a b"), Is.EqualTo("a@0 1-3, b@1 3-8, c@2 8-9"));
        });
    }

    [Test]
    public void ThoseOnOneRowKeepTheirDistanceButForASequence()
    {
        const string Elements = "a@0 1-3, x@1 2-3, y@1 5-6";
        Assert.Multiple(() =>
        {
            Assert.That(Align(Elements, ElementAlignment.Start, "a x y"), Is.EqualTo("a@0 1-3, x@1 1-2, y@1 4-5"));
            Assert.That(Align(Elements, ElementAlignment.End, "a x y"), Is.EqualTo("a@0 4-6, x@1 2-3, y@1 5-6"));
            Assert.That(Align(Elements, ElementAlignment.Sequence, "a x y"), Is.EqualTo("a@0 1-3, x@1 3-4, y@1 4-5"));
        });
    }

    [Test]
    public void OneThatWouldLandOnSomethingElseStopsBesideIt()
    {
        Assert.Multiple(() =>
        {
            Assert.That(
                Align("a@0 1-3, wall@1 0-2, b@1 5-6", ElementAlignment.Start, "a b"),
                Is.EqualTo("a@0 1-3, wall@1 0-2, b@1 2-3")
            );
            Assert.That(
                Align("a@0 1-9, b@1 2-3, wall@1 7-10", ElementAlignment.End, "a b"),
                Is.EqualTo("a@0 1-9, b@1 6-7, wall@1 7-10")
            );
            Assert.That(
                Align("a@0 1-3, b@1 2-4, wall@1 4-6", ElementAlignment.Sequence, "a b"),
                Is.EqualTo("a@0 1-3, wall@1 4-6, b@1 6-8"),
                "a sequence goes on after it"
            );
            Assert.That(
                Align("a@0 1-3, wall@1 0-5, b@1 5-6", ElementAlignment.Start, "a b"),
                Is.EqualTo("a@0 1-3, wall@1 0-5, b@1 5-6"),
                "there is no room at all"
            );
            Assert.That(
                Align("a@0 1-3, wall@1 4-5, b@1 6-7", ElementAlignment.Start, "a b"),
                Is.EqualTo("a@0 1-3, b@1 1-2, wall@1 4-5"),
                "the place itself is free"
            );
        });
    }

    [Test]
    public void AGroupTakesItsContentAlong()
    {
        Assert.Multiple(() =>
        {
            Assert.That(
                Align("a@0 1-3, g@1+1 4-8, in@2 5-8", ElementAlignment.Start, "a g"),
                Is.EqualTo("a@0 1-3, g@1+1 1-5, in@2 2-5")
            );
            Assert.That(
                Align("a@0 1-3, g@1+1 4-8, in@2 5-8", ElementAlignment.Start, "a g in"),
                Is.EqualTo("a@0 1-3, g@1+1 1-5, in@2 2-5"),
                "what is in it is no element of its own"
            );
            Assert.That(
                Align("a@0 1-3, g@1+1 4-8, in@2 1-8", ElementAlignment.Start, "a g"),
                Is.EqualTo("a@0 1-3, g@1+1 3-7, in@2 0-7"),
                "nothing begins before the timeline"
            );
        });
    }

    [Test]
    public void LinkedElementsMoveTogetherAndLockedOnesStay()
    {
        Assert.Multiple(() =>
        {
            Assert.That(
                Align("a@0 1-3, v@1 4-6, s@2 4-7", ElementAlignment.Start, "a v", timeline =>
                    timeline.Scene.Groups.Add(ImmutableHashSet.Create(timeline["v"].Id.Value, timeline["s"].Id.Value))
                ),
                Is.EqualTo("a@0 1-3, v@1 1-3, s@2 1-4")
            );
            Assert.That(
                Align("a@0 1-3, b@1 4-6, c@2 5-7", ElementAlignment.Start, "a b c", timeline =>
                    timeline["b"].IsLocked.Value = true
                ),
                Is.EqualTo("a@0 1-3, b@1 4-6, c@2 1-3")
            );
            Assert.That(
                Align("a@0 0-5, x@1 5-6, b@1 10-11", ElementAlignment.Sequence, "a b", timeline =>
                    timeline.Scene.Groups.Add(ImmutableHashSet.Create(timeline["a"].Id.Value, timeline["x"].Id.Value))
                ),
                Is.EqualTo("a@0 0-5, x@1 5-6, b@1 6-7"),
                "the next one does not land on what came along with the one before"
            );
        });
    }

    [Test]
    public void ABoxFollowsWhatMovesOutOfItsTime()
    {
        Assert.That(
            Align("a@0 8-9, g@1+2 1-4, x@2 1-4, y@3 1-2", ElementAlignment.Start, "a y"),
            Is.EqualTo("a@0 1-2, g@1+2 1-4, x@2 1-4, y@3 1-2")
        );
        Assert.That(
            Align("a@0 1-9, g@1+2 1-4, x@2 1-4, y@3 1-2", ElementAlignment.End, "a y"),
            Is.EqualTo("a@0 1-9, g@1+1 1-4, x@2 1-4, y@3 8-9")
        );
    }
}
