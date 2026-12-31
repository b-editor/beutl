using Beutl.Editor.Components.SubjectFraming;
using Beutl.Matting;

namespace Beutl.UnitTests.Editor.SubjectFraming;

// Where the window goes for the people that were found.
[TestFixture]
public sealed class ShotFramingTests
{
    // Of a picture of 16:9 in a frame of 9:16.
    private const double Window = 81 / 256d;

    [Test]
    public void The_window_stands_still_until_the_person_leaves_the_middle()
    {
        // Two seconds near one place, then another one.
        FramingSample[] samples = Samples(30, i => [Person((i < 15 ? 0.3 : 0.7) + (0.02 * (i % 2)))]);

        List<WindowKnot> calm = Create(samples, FramingWay.WhenNeeded)!;
        List<WindowKnot> always = Create(samples, FramingWay.Always)!;
        List<WindowKnot> still = Create(samples, FramingWay.Fixed)!;

        Assert.Multiple(() =>
        {
            Assert.That(calm.Select(knot => Math.Round(knot.Center, 2)), Is.EqualTo(new[] { 0.31, 0.71 }), "one movement");
            Assert.That(calm[1].Time - calm[0].Time, Is.EqualTo(0.5).Within(0.001));
            Assert.That((calm[0].Time + calm[1].Time) / 2, Is.EqualTo(2.9).Within(0.001), "around the moment when the person left");
            Assert.That(always, Has.Count.EqualTo(samples.Length));
            Assert.That(still, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public void The_window_never_leaves_the_picture_and_keeps_the_face()
    {
        PersonBox lying = new(0.2f, 0.4f, 0.6f, 0.3f, 1);
        PersonBox face = new(0.7f, 0.42f, 0.08f, 0.1f, 1);

        Assert.Multiple(() =>
        {
            Assert.That(Create(Samples(1, _ => [Person(0.02)]), FramingWay.WhenNeeded)!.Single().Center, Is.EqualTo(Window / 2).Within(1e-6));
            Assert.That(ShotFraming.FindPlace(lying, [], Window, isVertical: false), Is.EqualTo(0.5).Within(1e-6));
            Assert.That(ShotFraming.FindPlace(lying, [face], Window, isVertical: false) + (Window / 2), Is.GreaterThan(0.78), "the whole face");
            // Of somebody who does not fit into a flat frame, the head is what counts.
            Assert.That(ShotFraming.FindPlace(new PersonBox(0.3f, 0.2f, 0.3f, 0.8f, 1), [], Window, isVertical: true) - (Window / 2), Is.EqualTo(0.2).Within(0.05));
        });
    }

    [Test]
    public void Each_shot_starts_anew_and_one_without_anybody_shows_the_middle()
    {
        FramingSample[] samples = Samples(30, i => i is >= 10 and < 20 ? [] : [Person(i < 10 ? 0.3 : 0.7)]);

        List<WindowKnot> path = ShotFraming.Create(samples, [0, 2, 4], 6, [], FramingWay.WhenNeeded, Window, isVertical: false)!;

        Assert.That(path.Select(knot => (knot.Time, Math.Round(knot.Center, 2), knot.IsJump)), Is.EqualTo(new[] { (0d, 0.3, false), (2d, 0.5, true), (4d, 0.7, true) }));
        Assert.That(WindowPath.Evaluate(path, 1.99), Is.EqualTo(0.3).Within(1e-6), "The window does not move ahead of a cut.");
        Assert.That(ShotFraming.Create(Samples(10, _ => []), [0], 2, [], FramingWay.WhenNeeded, Window, isVertical: false), Is.Null);
    }

    [Test]
    public void The_largest_person_is_followed_until_somebody_else_is_picked()
    {
        // The other one comes after three seconds, walks past, and is lost for a moment.
        FramingSample[] samples = Samples(40, i =>
            i < 15 || i is 25 or 26 ? [Person(0.25, 0.3)] : [Person(0.25, 0.3), Person(0.9 - (0.01 * i), 0.1)]);

        List<WindowKnot> path = Create(samples, FramingWay.WhenNeeded)!;
        List<WindowKnot> picked = Create(samples, FramingWay.WhenNeeded, new SubjectPick(6, 0.6, 0.5))!;

        Assert.Multiple(() =>
        {
            Assert.That(path.Select(knot => Math.Round(knot.Center, 2)), Is.EqualTo(new[] { 0.25 }));
            Assert.That(WindowPath.Evaluate(picked, 1), Is.EqualTo(0.25).Within(0.05), "Nobody else is there yet.");
            Assert.That(WindowPath.Evaluate(picked, 5.1), Is.EqualTo(0.65).Within(0.06));
            Assert.That(WindowPath.Evaluate(picked, 7.5), Is.EqualTo(0.53).Within(0.06));
        });
    }

    private static List<WindowKnot>? Create(FramingSample[] samples, FramingWay way, params SubjectPick[] picks)
        => ShotFraming.Create(samples, [0], samples[^1].Time, picks, way, Window, isVertical: false);

    // Five a second, as a video is looked at.
    private static FramingSample[] Samples(int count, Func<int, PersonBox[]> people)
        => [.. Enumerable.Range(0, count).Select(i => new FramingSample(i / 5d, new PeopleInPicture(people(i), [])))];

    private static PersonBox Person(double center, double width = 0.15) => new((float)(center - (width / 2)), 0.2f, (float)width, 0.8f, 0.9f);
}
