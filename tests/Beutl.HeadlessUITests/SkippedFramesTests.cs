using Beutl.Media;
using Beutl.Models;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class SkippedFramesTests
{
    [Test]
    public void A_part_counts_from_the_second_skipped_frame_and_joins_its_neighbours()
    {
        var skipped = new SkippedFrames();
        skipped.BeginPlayback(new Rational(30));
        skipped.Add(31);
        Assert.That(skipped.IsEmpty, Is.True, "One frame can be chance.");

        skipped.Add(33);
        skipped.Add(46);
        skipped.Add(47);
        skipped.Add(90);
        skipped.Add(91);
        Assert.That(skipped.GetRanges(), Is.EqualTo(new[] { (30, 60), (90, 105) }));

        skipped.Forget(50);
        Assert.That(skipped.GetRanges(), Is.EqualTo(new[] { (30, 45), (90, 105) }));
    }

    [Test]
    public void Parts_stay_for_the_next_playback_unless_the_frame_rate_changes()
    {
        var skipped = new SkippedFrames();
        skipped.BeginPlayback(new Rational(30));
        skipped.Add(0);
        skipped.BeginPlayback(new Rational(30));
        skipped.Add(1);
        Assert.That(skipped.IsEmpty, Is.True, "Single frames of two playbacks do not add up.");

        skipped.Add(2);
        skipped.BeginPlayback(new Rational(30));
        Assert.That(skipped.GetRanges(), Is.EqualTo(new[] { (0, 15) }));

        skipped.BeginPlayback(new Rational(60));
        Assert.That(skipped.IsEmpty, Is.True);
    }
}
