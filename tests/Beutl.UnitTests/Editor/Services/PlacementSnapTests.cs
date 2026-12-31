using Beutl.Editor.Services;
using Beutl.Graphics;

namespace Beutl.UnitTests.Editor.Services;

public class PlacementSnapTests
{
    // In a frame of 1920 x 1080. The box is not around the center, as with a text, whose letters are not in the middle of its lines.
    private static PlacementSnap Create(params Point[] others)
        => new(new Point(500, 300), new Rect(400, 240, 220, 100), new Size(1920, 1080), others);

    [Test]
    public void The_center_stops_in_the_middle_of_the_frame()
    {
        PlacementSnapResult result = Create().Apply(new Vector(455, 245), 10);

        Assert.That(result, Is.EqualTo(new PlacementSnapResult(new Vector(460, 240), 960, 540)));
    }

    [Test]
    public void Each_direction_stops_on_its_own()
    {
        PlacementSnapResult result = Create().Apply(new Vector(455, 100), 10);

        Assert.That(result, Is.EqualTo(new PlacementSnapResult(new Vector(460, 100), 960, null)));
    }

    [TestCase(-396, -236, -400, -240, 0, 0)]
    [TestCase(1294, 744, 1300, 740, 1920, 1080)]
    public void The_sides_stop_at_the_edges_of_the_frame(float x, float y, float stopX, float stopY, float lineX, float lineY)
    {
        PlacementSnapResult result = Create().Apply(new Vector(x, y), 10);

        Assert.That(result, Is.EqualTo(new PlacementSnapResult(new Vector(stopX, stopY), lineX, lineY)));
    }

    [Test]
    public void The_center_stops_at_the_nearest_center_of_another_object()
    {
        PlacementSnapResult result = Create(new Point(700, 900), new Point(712, 905)).Apply(new Vector(209, 599), 10);

        Assert.That(result, Is.EqualTo(new PlacementSnapResult(new Vector(212, 600), 712, 900)));
    }

    [Test]
    public void What_is_farther_than_the_distance_goes_on()
    {
        PlacementSnapResult result = Create(new Point(700, 900)).Apply(new Vector(210, 590), 10);

        Assert.That(result, Is.EqualTo(new PlacementSnapResult(new Vector(210, 590), null, null)));
    }
}
