using Beutl.Models;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class FrameVersionsTests
{
    [Test]
    public void A_change_gives_only_its_frames_a_version_that_is_new()
    {
        FrameVersions before = FrameVersions.Create();
        FrameVersions once = before.Change([(10, 20)]), twice = once.Change([(15, 30), (40, 41)]);

        Assert.Multiple(() =>
        {
            Assert.That(once[9], Is.EqualTo(before[9]));
            Assert.That(once[10], Is.Not.EqualTo(before[10]));
            Assert.That(once[19], Is.EqualTo(once[10]));
            Assert.That(once[20], Is.EqualTo(before[20]));
            Assert.That(before.Runs, Has.Length.EqualTo(1), "The earlier versions stay as they are.");

            Assert.That(twice[14], Is.EqualTo(once[14]));
            Assert.That(twice[15], Is.Not.EqualTo(once[15]));
            Assert.That(twice[29], Is.EqualTo(twice[15]));
            Assert.That(twice[30], Is.EqualTo(before[30]));
            Assert.That(twice[40], Is.EqualTo(twice[15]));
            Assert.That(twice[41], Is.EqualTo(before[41]));
        });
    }

    [Test]
    public void A_change_of_everything_leaves_one_run()
    {
        FrameVersions versions = FrameVersions.Create().Change([(3, 5), (8, 9)]);
        Assert.That(versions.Runs, Has.Length.EqualTo(5));
        Assert.That(versions.Change([(int.MinValue, int.MaxValue)]).Runs, Has.Length.EqualTo(1));
        Assert.That(versions.Change([(3, 9)]).Runs, Has.Length.EqualTo(3));
        Assert.That(versions.Change([(5, 5)]), Is.SameAs(versions));
    }

    [Test]
    public void Fill_takes_the_versions_of_an_earlier_session_where_nothing_has_changed_since()
    {
        FrameVersions stored = FrameVersions.Create().Change([(10, 20)]);
        FrameVersions opened = FrameVersions.Create(), edited = opened.Change([(15, 25)]);

        FrameVersions filled = edited.Fill(opened[0], stored);

        Assert.Multiple(() =>
        {
            Assert.That(filled[0], Is.EqualTo(stored[0]));
            Assert.That(filled[14], Is.EqualTo(stored[14]));
            Assert.That(filled[15], Is.EqualTo(edited[15]));
            Assert.That(filled[24], Is.EqualTo(edited[24]));
            Assert.That(filled[25], Is.EqualTo(stored[25]));
            Assert.That(FrameVersions.FromRuns(filled.Runs)!.Runs, Is.EqualTo(filled.Runs));
        });
    }

    [Test]
    public void Runs_that_are_not_in_order_are_refused()
    {
        Assert.That(FrameVersions.FromRuns([]), Is.Null);
        Assert.That(FrameVersions.FromRuns([new(0, 1)]), Is.Null);
        Assert.That(FrameVersions.FromRuns([new(int.MinValue, 1), new(5, 2), new(5, 3)]), Is.Null);
    }
}
