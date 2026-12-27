using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Graphics;

namespace Beutl.HeadlessUITests;

// The angle of a linear gradient on an object that is twice as wide as high.
[TestFixture]
public sealed class GradientLineTests
{
    private static readonly Size s_size = new(200, 100);

    private static RelativePoint At(float x, float y) => new(x, y, RelativeUnit.Relative);

    [Test]
    [TestCase(0, 0.5f, 1, 0.5f, 0)]
    [TestCase(0.5f, 0, 0.5f, 1, 90)]
    [TestCase(1, 0.5f, 0, 0.5f, 180)]
    [TestCase(0.5f, 1, 0.5f, 0, 270)]
    [TestCase(0, 0, 1, 1, 26.57f)]
    [TestCase(0, 0, 0.5f, 1, 45)]
    [TestCase(0.3f, 0.3f, 0.3f, 0.3f, 0)]
    public void An_angle_is_that_of_the_line_as_it_lies_on_the_object(float startX, float startY, float endX, float endY, float angle)
        => Assert.That(GradientLine.GetAngle(At(startX, startY), At(endX, endY), s_size), Is.EqualTo(angle).Within(0.01f));

    [Test]
    public void A_line_from_edge_to_edge_still_is_one_after_each_quarter()
    {
        (RelativePoint Start, RelativePoint End) line = (At(0, 0.5f), At(1, 0.5f));

        line = GradientLine.Turn(line.Start, line.End, s_size, 90);
        Assert.That(line, Is.EqualTo((At(0.5f, 0), At(0.5f, 1))));

        line = GradientLine.Turn(line.Start, line.End, s_size, 180);
        Assert.That(line, Is.EqualTo((At(1, 0.5f), At(0, 0.5f))));

        line = GradientLine.Turn(line.Start, line.End, s_size, 360);
        Assert.That(line, Is.EqualTo((At(0, 0.5f), At(1, 0.5f))));
    }

    [Test]
    [TestCase(10)]
    [TestCase(45)]
    [TestCase(200)]
    [TestCase(-30)]
    public void Any_angle_can_be_set_around_the_middle_of_the_line(float angle)
    {
        (RelativePoint start, RelativePoint end) = GradientLine.Turn(At(0.2f, 0.1f), At(0.4f, 0.9f), s_size, angle);

        Assert.Multiple(() =>
        {
            Assert.That(GradientLine.GetAngle(start, end, s_size), Is.EqualTo((angle + 360) % 360).Within(0.02f));
            Assert.That((start.Point.X + end.Point.X) / 2, Is.EqualTo(0.3f).Within(1e-4f));
            Assert.That((start.Point.Y + end.Point.Y) / 2, Is.EqualTo(0.5f).Within(1e-4f));
        });
    }

    // One that covers half of the object does so in every direction, and back at the first angle it is the line it was.
    [Test]
    public void A_line_covers_as_much_as_before_and_comes_back_to_where_it_was()
    {
        (RelativePoint start, RelativePoint end) = GradientLine.Turn(At(0.25f, 0.5f), At(0.75f, 0.5f), s_size, 90);
        Assert.That((start, end), Is.EqualTo((At(0.5f, 0.25f), At(0.5f, 0.75f))));

        (start, end) = GradientLine.Turn(start, end, s_size, 0);
        Assert.That((start, end), Is.EqualTo((At(0.25f, 0.5f), At(0.75f, 0.5f))));
    }

    [Test]
    public void Points_in_pixels_stay_in_pixels_and_a_line_of_no_length_gets_one()
    {
        (RelativePoint start, RelativePoint end) = GradientLine.Turn(
            new RelativePoint(0, 50, RelativeUnit.Absolute), new RelativePoint(200, 50, RelativeUnit.Absolute), s_size, 90);
        Assert.That((start, end), Is.EqualTo((new RelativePoint(100, 0, RelativeUnit.Absolute), new RelativePoint(100, 100, RelativeUnit.Absolute))));

        (start, end) = GradientLine.Turn(At(0.5f, 0.5f), At(0.5f, 0.5f), s_size, 0);
        Assert.That((start, end), Is.EqualTo((At(0, 0.5f), At(1, 0.5f))));
    }
}
