using Beutl.Editor.Services;
using Beutl.Engine.Expressions;
using Beutl.ProjectSystem;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor.Services;

[TestFixture]
public class GroupRoomTests
{
    // Makes room for rows in the group g, and gives the first of them with the scene afterwards.
    private static (int? Row, string Scene) Make(
        string elements,
        int rows = 1,
        Action<GroupTestTimeline>? prepare = null
    )
    {
        using var timeline = new GroupTestTimeline(elements);
        prepare?.Invoke(timeline);
        GroupElement group = GroupElement.Of(timeline["g"])!.Value;
        bool canMake = GroupRoom.CanMake(timeline.Scene, group);
        int? row = GroupRoom.Make(timeline.Scene, group, rows);
        Assert.That(canMake, Is.EqualTo(row is not null));
        return (row, timeline.ToString());
    }

    [Test]
    public void TheRowBelowTheContentIsTakenWhileNothingElseIsThere()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Make("g@0+1 0-5, a@1 0-5, later@2 6-9"), Is.EqualTo((2, "g@0+2 0-5, a@1 0-5, later@2 6-9")));
            Assert.That(Make("g@0+0 0-5"), Is.EqualTo((1, "g@0+1 0-5")));
            Assert.That(Make("g@0+0 0-5", rows: 2), Is.EqualTo((1, "g@0+2 0-5")));
        });
    }

    [Test]
    public void WhatIsInTheWayMovesDownAndStaysOutOfTheGroup()
    {
        Assert.That(
            Make("g@0+1 0-5, a@1 0-5, other@2 3-9, below@3 0-9, far@5 0-9"),
            Is.EqualTo((2, "g@0+2 0-5, a@1 0-5, other@3 3-9, below@4 0-9, far@5 0-9"))
        );
    }

    [Test]
    public void ALockedRowMovesDownToo()
    {
        (int? row, string scene) = Make("g@0+1 0-5, a@1 0-5", prepare: timeline =>
            timeline.Scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 2 }, IsLocked = { Value = true } })
        );
        Assert.That((row, scene), Is.EqualTo((2, "g@0+2 0-5, a@1 0-5")));
    }

    [Test]
    public void RowsToSpareAreUsedFirst()
    {
        Assert.That(Make("g@0+4 0-5, a@1 0-5"), Is.EqualTo((2, "g@0+4 0-5, a@1 0-5")));
    }

    [Test]
    public void TheGroupsAroundItGrowAlong()
    {
        // The outer group ends with the inner one. What is below it at another time does not come into it.
        Assert.Multiple(() =>
        {
            Assert.That(Make("out@0+2 0-10, g@1+1 2-5, a@2 2-5"), Is.EqualTo((3, "out@0+3 0-10, g@1+2 2-5, a@2 2-5")));
            Assert.That(
                Make("out@0+2 0-10, g@1+1 2-5, a@2 2-5, other@3 7-9"),
                Is.EqualTo((3, "out@0+3 0-10, g@1+2 2-5, a@2 2-5, other@4 7-9"))
            );
            Assert.That(
                Make("out@0+3 0-10, g@1+1 2-5, a@2 2-5, b@3 0-10"),
                Is.EqualTo((3, "out@0+4 0-10, g@1+2 2-5, a@2 2-5, b@4 0-10"))
            );
        });
    }

    [Test]
    public void ALockedGroupAndOneWhoseRowsFollowAnExpressionTakeNothingIn()
    {
        Assert.Multiple(() =>
        {
            Assert.That(
                Make("g@0+1 0-5, a@1 0-5", prepare: timeline => timeline["g"].IsLocked.Value = true).Row,
                Is.Null
            );
            Assert.That(
                Make("out@0+2 0-5, g@1+1 0-5, a@2 0-5", prepare: timeline => timeline["out"].IsLocked.Value = true).Row,
                Is.Null
            );
            Assert.That(
                Make("g@0+1 0-5, a@1 0-5", prepare: timeline =>
                    GroupElement.Of(timeline["g"])!.Value.Portal.Count.Expression = Expression.Create<int>("1")
                ).Row,
                Is.Null
            );
        });
    }
}
