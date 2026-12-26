using Beutl.Editor.Components.TimelineTab;
using Beutl.ProjectSystem;

namespace Beutl.UnitTests.Editor;

[TestFixture]
public class MarkerSearchTests
{
    [Test]
    public void Searches_names_and_notes_without_matching_owner_labels()
    {
        var scene = new Scene();
        var marker = new SceneMarker(At(1), "Opening", note: "ロゴの登場");
        var clip = new Element { Name = { Value = "Owner label" }, Length = { Value = At(5) } };
        var noteMatch = new ElementMarker(At(2), "Title", note: "Opening logo");
        scene.Markers.Add(marker);
        clip.Markers.Add(noteMatch);
        scene.Children.Add(clip);

        Assert.Multiple(() =>
        {
            Assert.That(
                MarkerSearch.Find(scene, "  OPENING  ").Select(x => x.Marker),
                Is.EqualTo(new Marker[] { marker, noteMatch })
            );
            Assert.That(MarkerSearch.Find(scene, "ロゴ").Single().Marker, Is.SameAs(marker));
            Assert.That(MarkerSearch.Find(scene, "ろご　opening").Single().Marker, Is.SameAs(marker));
            Assert.That(MarkerSearch.Find(scene, "  "), Has.Length.EqualTo(2));
            Assert.That(MarkerSearch.Find(scene, "Owner label"), Is.Empty);
            Assert.That(MarkerSearch.Find(scene, "no match"), Is.Empty);
        });
    }

    [Test]
    public void Includes_clip_edges_and_sorts_scene_times_without_collapsing_duplicates()
    {
        var scene = new Scene();
        var clip = new Element { Start = { Value = At(12) }, Length = { Value = At(2) } };
        var atStart = new ElementMarker(At(0), "Cue");
        var atEnd = new ElementMarker(At(2), "Cue")
        {
            ObjectId = { Value = Guid.NewGuid() },
            PropertyName = { Value = "Opacity" },
        };
        var afterTrim = new ElementMarker(At(3), "Cue");
        var sceneMarker = new SceneMarker(At(14), "Cue");
        scene.Markers.Add(sceneMarker);
        scene.Children.Add(clip);
        clip.Markers.Add(atEnd);
        clip.Markers.Add(afterTrim);
        clip.Markers.Add(atStart);

        var rows = MarkerSearch.Find(scene, "Cue");
        Assert.Multiple(() =>
        {
            Assert.That(rows.Select(x => x.Marker), Is.EqualTo(new Marker[] { atStart, sceneMarker, atEnd }));
            Assert.That(rows.Select(x => x.SceneTime), Is.EqualTo(new[] { At(12), At(14), At(14) }));
            Assert.That(rows[2].Owner, Is.SameAs(clip));
        });
    }

    [Test]
    public void Resolves_current_time_and_rejects_removed_or_trimmed_markers()
    {
        var scene = new Scene();
        var clip = new Element { Start = { Value = At(3) }, Length = { Value = At(4) } };
        var marker = new ElementMarker(At(2), "Cue");
        clip.Markers.Add(marker);
        scene.Children.Add(clip);

        var row = MarkerSearch.Find(scene, "Cue").Single();
        clip.Start.Value = At(7);
        Assert.That(row.TryGetCurrentTime(scene, out var time), Is.True);
        Assert.That(time, Is.EqualTo(At(9)));

        clip.Length.Value = At(1);
        Assert.That(row.TryGetCurrentTime(scene, out _), Is.False);
        clip.Length.Value = At(4);
        clip.Markers.Remove(marker);
        Assert.That(row.TryGetCurrentTime(scene, out _), Is.False);
    }

    private static MediaTime At(int seconds) => MediaTime.FromSeconds(seconds);
}
