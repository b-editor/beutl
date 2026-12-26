using Beutl.ProjectSystem;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor;

public class ElementFollowHistoryTests
{
    [Test]
    public void MovingAMarkerRecordsItsFollowersInTheSameUndoStep()
    {
        var scene = new Scene();
        var marker = new SceneMarker(MediaTime.FromSeconds(2), "hit");
        var first = new Element
        {
            FollowMarker = { Value = "hit" },
            FollowOffset = { Value = MediaTime.FromSeconds(0.5) },
        };
        var second = new Element
        {
            FollowMarker = { Value = "hit" },
            FollowOffset = { Value = MediaTime.FromSeconds(-3) },
        };
        scene.Markers.Add(marker);
        scene.Children.AddRange([first, second]);
        using var harness = new HistoryHarness(scene);

        marker.Time.Value = MediaTime.FromSeconds(4);
        harness.History.Commit("Move marker");

        Assert.That(harness.History.UndoCount, Is.EqualTo(1));
        Assert.That(harness.History.PeekUndo()!.OperationCount, Is.EqualTo(3));
        Assert.That(first.Start.Value, Is.EqualTo(MediaTime.FromSeconds(4.5)));
        Assert.That(second.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));

        Assert.That(harness.History.Undo(), Is.True);
        Assert.That(marker.Time.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
        Assert.That(first.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2.5)));
        Assert.That(second.Start.Value, Is.EqualTo(MediaTime.Zero));
        Assert.That(first.FollowOffset.Value, Is.EqualTo(MediaTime.FromSeconds(0.5)));
        Assert.That(second.FollowOffset.Value, Is.EqualTo(MediaTime.FromSeconds(-3)));

        Assert.That(harness.History.Redo(), Is.True);
        Assert.That(marker.Time.Value, Is.EqualTo(MediaTime.FromSeconds(4)));
        Assert.That(first.Start.Value, Is.EqualTo(MediaTime.FromSeconds(4.5)));
        Assert.That(second.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
        Assert.That(first.FollowOffset.Value, Is.EqualTo(MediaTime.FromSeconds(0.5)));
        Assert.That(second.FollowOffset.Value, Is.EqualTo(MediaTime.FromSeconds(-3)));
        harness.History.Commit("Check for pending edits");
        Assert.That(harness.History.UndoCount, Is.EqualTo(1));
    }

    [Test]
    public void ChangingTempoRecordsTheBeatFollowerInTheSameUndoStep()
    {
        var scene = new Scene { Bpm = { Value = 120 } };
        var follower = new Element
        {
            FollowBeat = { Value = 4.5 },
            FollowOffset = { Value = MediaTime.FromSeconds(0.25) },
        };
        scene.Children.Add(follower);
        using var harness = new HistoryHarness(scene);

        scene.Bpm.Value = 60;
        harness.History.Commit("Change BPM");

        Assert.That(harness.History.UndoCount, Is.EqualTo(1));
        Assert.That(harness.History.PeekUndo()!.OperationCount, Is.EqualTo(2));
        Assert.That(follower.Start.Value, Is.EqualTo(MediaTime.FromSeconds(4.75)));

        Assert.That(harness.History.Undo(), Is.True);
        Assert.That(scene.Bpm.Value, Is.EqualTo(120));
        Assert.That(follower.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2.5)));
        Assert.That(follower.FollowOffset.Value, Is.EqualTo(MediaTime.FromSeconds(0.25)));

        Assert.That(harness.History.Redo(), Is.True);
        Assert.That(scene.Bpm.Value, Is.EqualTo(60));
        Assert.That(follower.Start.Value, Is.EqualTo(MediaTime.FromSeconds(4.75)));
        Assert.That(follower.FollowOffset.Value, Is.EqualTo(MediaTime.FromSeconds(0.25)));
        harness.History.Commit("Check for pending edits");
        Assert.That(harness.History.UndoCount, Is.EqualTo(1));
    }

    [Test]
    public void LoadingALegacyBeatGridMovesFollowersWithoutRecordingAnEdit()
    {
        var scene = new Scene { Bpm = { Value = 120 } };
        var follower = new Element { FollowBeat = { Value = 2 } };
        scene.Children.Add(follower);
        using var harness = new HistoryHarness(scene);

        using (harness.History.SuppressRecording())
        {
            scene.Bpm.Value = 60;
            scene.BeatOffset.Value = MediaTime.FromSeconds(0.25);
        }

        Assert.That(follower.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2.25)));
        Assert.That(follower.FollowOffset.Value, Is.EqualTo(MediaTime.Zero));
        harness.History.Commit();
        Assert.That(harness.History.UndoCount, Is.Zero);
    }

    [Test]
    public void MovingTheFollowerRecordsOffsetAndRestoresTheUnclampedOffsetOnUndo()
    {
        var scene = new Scene();
        scene.Markers.Add(new SceneMarker(MediaTime.FromSeconds(2), "hit"));
        var follower = new Element
        {
            Length = { Value = MediaTime.FromSeconds(1) },
            FollowMarker = { Value = "hit" },
            FollowOffset = { Value = MediaTime.FromSeconds(-3) },
        };
        scene.Children.Add(follower);
        using var harness = new HistoryHarness(scene);

        scene.MoveChild(0, MediaTime.FromSeconds(3), MediaTime.FromSeconds(1), follower, autoAdjustDuration: false);
        harness.History.Commit("Drag element");

        Assert.That(harness.History.UndoCount, Is.EqualTo(1));
        Assert.That(follower.Start.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
        Assert.That(follower.FollowOffset.Value, Is.EqualTo(MediaTime.FromSeconds(1)));

        Assert.That(harness.History.Undo(), Is.True);
        Assert.That(follower.Start.Value, Is.EqualTo(MediaTime.Zero));
        Assert.That(follower.FollowOffset.Value, Is.EqualTo(MediaTime.FromSeconds(-3)));

        Assert.That(harness.History.Redo(), Is.True);
        Assert.That(follower.Start.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
        Assert.That(follower.FollowOffset.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
        Assert.That(follower.FollowMarker.Value, Is.EqualTo("hit"));
        harness.History.Commit("Check for pending edits");
        Assert.That(harness.History.UndoCount, Is.EqualTo(1));
    }
}
