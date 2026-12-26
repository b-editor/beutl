using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.UnitTests.ProjectSystem;

public class ElementFollowTests
{
    [Test]
    public void MarkerFollowerMovesWhenTheMarkerChangesAndWaitsWhenItIsMissing()
    {
        var scene = new Scene();
        var marker = new SceneMarker(MediaTime.FromSeconds(2), "hit");
        var element = new Element { FollowOffset = { Value = new MediaTime(17) } };
        scene.Markers.Add(marker);
        scene.Children.Add(element);

        element.FollowMarker.Value = "hit";
        Assert.That(element.Start.Value, Is.EqualTo(marker.Time.Value + new MediaTime(17)));

        marker.Time.Value = MediaTime.FromSeconds(3);
        Assert.That(element.Start.Value, Is.EqualTo(marker.Time.Value + new MediaTime(17)));

        marker.Name.Value = "Hit";
        marker.Time.Value = MediaTime.FromSeconds(4);
        Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(3) + new MediaTime(17)));
        Assert.That(element.FollowMarker.Value, Is.EqualTo("hit"));

        marker.Name.Value = "hit";
        Assert.That(element.Start.Value, Is.EqualTo(marker.Time.Value + new MediaTime(17)));

        scene.Markers.Remove(marker);
        marker.Time.Value = MediaTime.FromSeconds(5);
        Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(4) + new MediaTime(17)));

        scene.Markers.Add(marker);
        Assert.That(element.Start.Value, Is.EqualTo(marker.Time.Value + new MediaTime(17)));
        Assert.That(scene.TimingAffectsRender, Is.False);
    }

    [Test]
    public void MarkerFollowerUsesTheEarliestMarkerWithThatName()
    {
        var scene = new Scene();
        var early = new SceneMarker(MediaTime.FromSeconds(1), "hit");
        var later = new SceneMarker(MediaTime.FromSeconds(2), "hit");
        var element = new Element { FollowMarker = { Value = "hit" } };
        scene.Markers.AddRange([later, early]);
        scene.Children.Add(element);
        Assert.That(element.Start.Value, Is.EqualTo(early.Time.Value));

        early.Time.Value = MediaTime.FromSeconds(3);
        Assert.That(element.Start.Value, Is.EqualTo(later.Time.Value));
    }

    [Test]
    public void FractionalBeatFollowerMovesWithTempoAndGridOffset()
    {
        var scene = new Scene { Bpm = { Value = 120 } };
        var element = new Element { FollowBeat = { Value = 4.5 } };
        scene.Children.Add(element);
        Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2.25)));

        scene.Bpm.Value = 60;
        Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(4.5)));

        scene.BeatOffset.Value = MediaTime.FromSeconds(0.125);
        Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(4.625)));

        element.FollowOffset.Value = MediaTime.FromSeconds(-5);
        Assert.That(element.Start.Value, Is.EqualTo(MediaTime.Zero));
        Assert.That(element.FollowOffset.Value, Is.EqualTo(MediaTime.FromSeconds(-5)));

        scene.BeatOffset.Value = MediaTime.FromSeconds(1);
        Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(0.5)));
        Assert.That(scene.TimingAffectsRender, Is.False);
    }

    [Test]
    public void DirectMoveUpdatesOffsetWhileTheMarkerExists()
    {
        var scene = new Scene();
        var marker = new SceneMarker(MediaTime.FromSeconds(2), "hit");
        var element = new Element { FollowMarker = { Value = "hit" } };
        scene.Markers.Add(marker);
        scene.Children.Add(element);

        element.Start.Value = MediaTime.FromSeconds(1.5);
        Assert.That(element.FollowMarker.Value, Is.EqualTo("hit"));
        Assert.That(element.FollowOffset.Value, Is.EqualTo(MediaTime.FromSeconds(-0.5)));

        scene.Markers.Remove(marker);
        element.Start.Value = MediaTime.FromSeconds(7);
        Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(7)));
        Assert.That(element.FollowOffset.Value, Is.EqualTo(MediaTime.FromSeconds(-0.5)));
    }

    [Test]
    public void SettingAnAnchorClearsTheOtherAndUpdatesTheSceneIndex()
    {
        var scene = new Scene();
        var marker = new SceneMarker(MediaTime.FromSeconds(2), "hit");
        var element = new Element { FollowMarker = { Value = "hit" } };
        scene.Markers.Add(marker);
        scene.Children.Add(element);

        element.FollowBeat.Value = 2;
        Assert.That(element.FollowMarker.Value, Is.Null);
        marker.Time.Value = MediaTime.FromSeconds(3);
        Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));

        element.FollowMarker.Value = "hit";
        Assert.That(element.FollowBeat.Value, Is.Null);
        scene.Bpm.Value = 60;
        Assert.That(element.Start.Value, Is.EqualTo(marker.Time.Value));
    }

    [Test]
    public void DisabledAndHiddenElementsFollowUntilRemoved()
    {
        var scene = new Scene();
        var marker = new SceneMarker(MediaTime.FromSeconds(2), "hit");
        var element = new Element
        {
            FollowMarker = { Value = "hit" },
            IsEnabled = { Value = false },
            IsVisibleInOutput = { Value = false },
        };
        scene.Markers.Add(marker);
        scene.Children.Add(element);
        Assert.That(element.Start.Value, Is.EqualTo(marker.Time.Value));

        marker.Time.Value = MediaTime.FromSeconds(3);
        Assert.That(element.Start.Value, Is.EqualTo(marker.Time.Value));

        scene.Children.Remove(element);
        marker.Time.Value = MediaTime.FromSeconds(4);
        Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(3)));

        scene.Children.Add(element);
        Assert.That(element.Start.Value, Is.EqualTo(marker.Time.Value));
    }

    [Test]
    public void TimingChangesOnlyMoveFollowers()
    {
        var scene = new Scene();
        var marker = new SceneMarker(MediaTime.FromSeconds(2), "hit");
        var nonFollower = new Element();
        var markerFollower = new Element { FollowMarker = { Value = "hit" } };
        var beatFollower = new Element { FollowBeat = { Value = 2 } };
        scene.Markers.Add(marker);
        scene.Children.AddRange([nonFollower, markerFollower, beatFollower]);

        int nonFollowerChanges = 0;
        int markerChanges = 0;
        int beatChanges = 0;
        nonFollower.Start.ValueChanged += (_, _) => nonFollowerChanges++;
        markerFollower.Start.ValueChanged += (_, _) => markerChanges++;
        beatFollower.Start.ValueChanged += (_, _) => beatChanges++;
        marker.Time.Value = MediaTime.FromSeconds(3);
        scene.Bpm.Value = 90;

        Assert.Multiple(() =>
        {
            Assert.That(nonFollowerChanges, Is.Zero);
            Assert.That(markerChanges, Is.EqualTo(1));
            Assert.That(beatChanges, Is.EqualTo(1));
        });
    }

    // A start an Element carries into a scene is kept and the offset is measured from it: a copy pasted into a scene with
    // another tempo stays where it was put, and so does a start saved by a version that does not know following.
    [Test]
    public void AFollowerReadIntoAnotherSceneKeepsItsStart()
    {
        var source = new Scene { Bpm = { Value = 120 } };
        var original = new Element { FollowBeat = { Value = 4 } };
        source.Children.Add(original);
        Assert.That(original.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)));

        var copy = (Element)
            CoreSerializer.DeserializeFromJsonObject(CoreSerializer.SerializeToJsonObject(original), typeof(Element));
        var target = new Scene { Bpm = { Value = 60 } };
        target.Children.Add(copy);
        Assert.Multiple(() =>
        {
            Assert.That(copy.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(copy.FollowOffset.Value, Is.EqualTo(MediaTime.FromSeconds(-2)));
        });

        target.Bpm.Value = 120;
        Assert.That(copy.Start.Value, Is.EqualTo(MediaTime.Zero));
    }

    [Test]
    public void SceneRoundTripPreservesFollowerStartsAndOffsets()
    {
        var scene = new Scene { Bpm = { Value = 90 }, BeatOffset = { Value = new MediaTime(53) } };
        scene.Markers.Add(new SceneMarker(MediaTime.FromSeconds(2), "hit"));
        var markerFollower = new Element
        {
            FollowMarker = { Value = "hit" },
            FollowOffset = { Value = new MediaTime(17) },
        };
        var beatFollower = new Element { FollowBeat = { Value = 4.5 }, FollowOffset = { Value = new MediaTime(-29) } };
        var waitingFollower = new Element
        {
            FollowMarker = { Value = "missing" },
            Start = { Value = MediaTime.FromSeconds(10) },
        };
        scene.Children.AddRange([markerFollower, beatFollower, waitingFollower]);

        var json = CoreSerializer.SerializeToJsonObject(
            scene,
            new CoreSerializerOptions { Mode = CoreSerializationMode.EmbedReferencedObjects }
        );
        var loaded = (Scene)CoreSerializer.DeserializeFromJsonObject(json, typeof(Scene));

        Assert.Multiple(() =>
        {
            for (int i = 0; i < scene.Children.Count; i++)
            {
                Element before = scene.Children[i];
                Element after = loaded.Children[i];
                Assert.That(after.Start.Value, Is.EqualTo(before.Start.Value));
                Assert.That(after.FollowMarker.Value, Is.EqualTo(before.FollowMarker.Value));
                Assert.That(after.FollowBeat.Value, Is.EqualTo(before.FollowBeat.Value));
                Assert.That(after.FollowOffset.Value, Is.EqualTo(before.FollowOffset.Value));
            }
        });

        loaded.Markers[0].Time.Value = MediaTime.FromSeconds(4);
        Assert.That(loaded.Children[0].Start.Value, Is.EqualTo(MediaTime.FromSeconds(4) + new MediaTime(17)));
    }
}
