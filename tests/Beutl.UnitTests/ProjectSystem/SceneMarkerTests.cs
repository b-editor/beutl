using System.ComponentModel;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.UnitTests.ProjectSystem;

[TestFixture]
public class SceneMarkerTests
{
    [Test]
    public void DefaultConstructor_HasYellowColorAndEmptyStrings()
    {
        var marker = new SceneMarker();

        Assert.That(marker.Time.Value, Is.EqualTo(MediaTime.Zero));
        Assert.That(marker.Color.Value, Is.EqualTo(Colors.Yellow));
        Assert.That(marker.Note.Value, Is.EqualTo(string.Empty));
        Assert.That(marker.Name.Value, Is.EqualTo(string.Empty));
    }

    [Test]
    public void ParameterizedConstructor_AssignsValues()
    {
        var marker = new SceneMarker(
            MediaTime.FromSeconds(2),
            name: "intro",
            color: Colors.Red,
            note: "first marker");

        Assert.That(marker.Time.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
        Assert.That(marker.Name.Value, Is.EqualTo("intro"));
        Assert.That(marker.Color.Value, Is.EqualTo(Colors.Red));
        Assert.That(marker.Note.Value, Is.EqualTo("first marker"));
    }

    [Test]
    public void ParameterizedConstructor_NullsBecomeDefaults()
    {
        var marker = new SceneMarker(MediaTime.FromSeconds(1));

        Assert.That(marker.Name.Value, Is.EqualTo(string.Empty));
        Assert.That(marker.Color.Value, Is.EqualTo(Colors.Yellow));
        Assert.That(marker.Note.Value, Is.EqualTo(string.Empty));
    }

    [Test]
    public void Time_NegativeValueIsClampedToZero()
    {
        var marker = new SceneMarker { Time = { Value = MediaTime.FromSeconds(-1) } };

        Assert.That(marker.Time.Value, Is.EqualTo(MediaTime.Zero));
    }

    [Test]
    public void Time_PositiveValueIsAssigned()
    {
        var marker = new SceneMarker { Time = { Value = MediaTime.FromSeconds(3.5) } };

        Assert.That(marker.Time.Value, Is.EqualTo(MediaTime.FromSeconds(3.5)));
    }

    [Test]
    public void Note_AssigningNullKeepsEmptyString()
    {
        var marker = new SceneMarker { Note = { Value = "hello" } };

        marker.Note.Value = null!;

        Assert.That(marker.Note.Value, Is.EqualTo(string.Empty));
    }

    [Test]
    public void Color_RaisesPropertyChanged()
    {
        var marker = new SceneMarker();
        var captured = new List<string?>();
        ((INotifyPropertyChanged)marker.Color).PropertyChanged += (_, e) => captured.Add(e.PropertyName);

        marker.Color.Value = Colors.Blue;

        Assert.That(captured, Is.EqualTo(new[] { nameof(IProperty<Color>.Value) }));
        Assert.That(marker.Color.Value, Is.EqualTo(Colors.Blue));
    }

    [Test]
    public void Time_RaisesPropertyChanged()
    {
        var marker = new SceneMarker();
        var captured = new List<string?>();
        ((INotifyPropertyChanged)marker.Time).PropertyChanged += (_, e) => captured.Add(e.PropertyName);

        marker.Time.Value = MediaTime.FromSeconds(1);

        Assert.That(captured, Is.EqualTo(new[] { nameof(IProperty<MediaTime>.Value) }));
    }

    [Test]
    public void A_marker_pinned_to_the_frame_keeps_its_point_through_a_save()
    {
        var pinned = new SceneMarker(MediaTime.FromSeconds(2), "pin") { Position = { Value = new Point(120.5f, 64f) } };
        var timeOnly = new SceneMarker(MediaTime.FromSeconds(3), "time");

        var readPinned = (SceneMarker)CoreSerializer.DeserializeFromJsonObject(
            CoreSerializer.SerializeToJsonObject(pinned), typeof(SceneMarker));
        var readTimeOnly = (SceneMarker)CoreSerializer.DeserializeFromJsonObject(
            CoreSerializer.SerializeToJsonObject(timeOnly), typeof(SceneMarker));

        Assert.Multiple(() =>
        {
            Assert.That(readPinned.Position.Value, Is.EqualTo(new Point(120.5f, 64f)));
            Assert.That(readPinned.IsPinned, Is.True);
            Assert.That(readPinned.Time.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(readTimeOnly.Position.Value, Is.Null);
            Assert.That(readTimeOnly.IsPinned, Is.False);
        });
    }
}
