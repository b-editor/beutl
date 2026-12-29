using Beutl.Editor.Services;
using Beutl.Media.Mattes;

namespace Beutl.UnitTests.Editor;

// What a click makes of the clicks that pick the subjects of a picture. The masks are squares of a matte of 100 x 100.
[TestFixture]
public sealed class SubjectPickMathTests
{
    private const int Side = 100;

    // The pixels [left, left + width) x [top, top + height) are the subject's.
    private static BackgroundMatte Square(int left, int top, int width = 20, int height = 20)
    {
        var values = new byte[Side * Side];
        for (int y = top; y < top + height; y++)
        {
            for (int x = left; x < left + width; x++)
                values[(y * Side) + x] = 255;
        }

        return new BackgroundMatte(Side, Side, values);
    }

    private static BackgroundRemovalPicks Picks(params BackgroundRemovalPick[] picks) => new(picks);

    [Test]
    public void A_click_that_touches_a_picked_subject_belongs_to_it_and_else_starts_one()
    {
        BackgroundRemovalPicks picks = Picks(new BackgroundRemovalPick(0, 0.2f, 0.2f, true, 0));
        (int, BackgroundMatte)[] picked = [(0, Square(10, 10))];
        // The nearest columns are 2 apart, within the gap; then 11 apart.
        BackgroundRemovalPicks near = SubjectPickMath.Click(picks, 0, 0.4f, 0.2f, false, picked, Square(31, 10))!;
        BackgroundRemovalPicks far = SubjectPickMath.Click(picks, 0, 0.5f, 0.2f, false, picked, Square(40, 10))!;
        BackgroundRemovalPicks nothing = SubjectPickMath.Click(picks, 0, 0.9f, 0.9f, false, picked, null)!;

        Assert.Multiple(() =>
        {
            Assert.That(near[1], Is.EqualTo(new BackgroundRemovalPick(0, 0.4f, 0.2f, true, 0)));
            Assert.That(far[1], Is.EqualTo(new BackgroundRemovalPick(0, 0.5f, 0.2f, true, 1)));
            Assert.That(nothing[1].Subject, Is.EqualTo(1));
        });
    }

    [Test]
    public void A_click_that_touches_two_subjects_belongs_to_the_one_it_shares_the_most_with()
    {
        (int, BackgroundMatte)[] picked = [(0, Square(10, 10)), (1, Square(50, 10))];

        Assert.Multiple(() =>
        {
            Assert.That(SubjectPickMath.FindTouched(picked, Square(28, 10, 24)), Is.EqualTo(0).Or.EqualTo(1));
            Assert.That(SubjectPickMath.FindTouched(picked, Square(28, 10, 30)), Is.EqualTo(1));
            Assert.That(SubjectPickMath.FindTouched(picked, Square(10, 50)), Is.Null);
        });
    }

    [Test]
    public void The_gap_counts_points_that_are_near_and_not_only_those_that_are_shared()
    {
        Assert.Multiple(() =>
        {
            Assert.That(SubjectPickMath.CountTouching(Square(33, 10), Square(10, 10), gap: 0), Is.Zero);
            // The column 33 is 4 past the last column of the other, 29.
            Assert.That(SubjectPickMath.CountTouching(Square(33, 10), Square(10, 10), gap: 3), Is.Zero);
            Assert.That(SubjectPickMath.CountTouching(Square(33, 10), Square(10, 10), gap: 4), Is.EqualTo(20));
        });
    }

    [Test]
    public void A_click_on_what_is_picked_takes_away_from_that_subject_with_or_without_Alt()
    {
        BackgroundRemovalPicks picks = Picks(
            new BackgroundRemovalPick(0, 0.2f, 0.2f, true, 0), new BackgroundRemovalPick(0, 0.6f, 0.2f, true, 1));
        (int, BackgroundMatte)[] picked = [(0, Square(10, 10)), (1, Square(50, 10))];

        Assert.Multiple(() =>
        {
            Assert.That(SubjectPickMath.TakesAway(picked, 0.6f, 0.2f, asked: false), Is.True);
            Assert.That(SubjectPickMath.TakesAway(picked, 0.9f, 0.9f, asked: false), Is.False);
            Assert.That(SubjectPickMath.Click(picks, 0, 0.6f, 0.2f, false, picked, null)![2],
                Is.EqualTo(new BackgroundRemovalPick(0, 0.6f, 0.2f, false, 1)));
            Assert.That(SubjectPickMath.Click(picks, 0, 0.2f, 0.2f, true, picked, null)![2],
                Is.EqualTo(new BackgroundRemovalPick(0, 0.2f, 0.2f, false, 0)));
            // With nothing under it there is nothing to take away.
            Assert.That(SubjectPickMath.Click(picks, 0, 0.9f, 0.9f, true, picked, null), Is.Null);
        });
    }

    [Test]
    public void Taking_away_on_a_frame_without_a_set_of_the_subject_starts_one_inside_what_it_shows()
    {
        BackgroundRemovalPicks picks = Picks(new BackgroundRemovalPick(0, 0.2f, 0.2f, true, 0));
        BackgroundMatte tracked = Square(10, 10, 60, 40);
        BackgroundRemovalPicks changed = SubjectPickMath.Click(picks, 30, 0.2f, 0.2f, false, [(0, tracked)], null)!;

        Assert.Multiple(() =>
        {
            Assert.That(changed, Has.Count.EqualTo(3));
            Assert.That(changed[1] with { X = 0, Y = 0 }, Is.EqualTo(new BackgroundRemovalPick(30, 0, 0, true, 0)));
            Assert.That(SubjectPickMath.SubjectAt([(0, tracked)], changed[1].X, changed[1].Y), Is.Zero);
            // Away from the click that takes away, not beside it.
            Assert.That(changed[1].X, Is.GreaterThan(0.35f));
            Assert.That(changed[2], Is.EqualTo(new BackgroundRemovalPick(30, 0.2f, 0.2f, false, 0)));
        });
    }

    [Test]
    public void The_set_of_a_new_frame_keeps_the_clicks_that_still_hold_there()
    {
        BackgroundRemovalPicks picks = Picks(
            new BackgroundRemovalPick(0, 0.2f, 0.2f, true, 0),
            // These rule the frame 30: one on what it shows, one off it, and one where the click takes away.
            new BackgroundRemovalPick(10, 0.3f, 0.3f, true, 0),
            new BackgroundRemovalPick(10, 0.9f, 0.9f, true, 0),
            new BackgroundRemovalPick(10, 0.6f, 0.4f, true, 0),
            new BackgroundRemovalPick(40, 0.5f, 0.2f, true, 0));
        BackgroundRemovalPicks changed = SubjectPickMath.Click(picks, 30, 0.6f, 0.4f, false, [(0, Square(10, 10, 60, 40))], null)!;

        Assert.That(changed.Skip(5), Is.EqualTo(new BackgroundRemovalPick[]
        {
            new(30, 0.3f, 0.3f, true, 0), new(30, 0.6f, 0.4f, false, 0),
        }));
    }

    // As a saucer that is added to its cup on a later frame. Without the cup's clicks the frame would keep the saucer alone.
    [Test]
    public void What_is_added_on_a_new_frame_comes_with_what_the_frame_shows_already()
    {
        BackgroundRemovalPicks picks = Picks(
            new BackgroundRemovalPick(0, 0.2f, 0.2f, true, 0), new BackgroundRemovalPick(0, 0.9f, 0.9f, true, 0));
        (int, BackgroundMatte)[] picked = [(0, Square(10, 10))];
        BackgroundRemovalPicks added = SubjectPickMath.Click(picks, 30, 0.4f, 0.2f, false, picked, Square(31, 10))!;
        BackgroundRemovalPicks again = SubjectPickMath.Click(added, 30, 0.4f, 0.3f, false, picked, Square(31, 10))!;
        BackgroundRemovalPicks other = SubjectPickMath.Click(picks, 30, 0.8f, 0.8f, false, picked, Square(50, 50))!;

        Assert.Multiple(() =>
        {
            Assert.That(added.Skip(2), Is.EqualTo(new BackgroundRemovalPick[]
            {
                new(30, 0.2f, 0.2f, true, 0), new(30, 0.4f, 0.2f, true, 0),
            }));
            Assert.That(again.Skip(4), Is.EqualTo(new BackgroundRemovalPick[] { new(30, 0.4f, 0.3f, true, 0) }), "Only the first.");
            Assert.That(other.Skip(2), Is.EqualTo(new BackgroundRemovalPick[] { new(30, 0.8f, 0.8f, true, 1) }), "Another subject.");
        });
    }

    [Test]
    public void Nothing_is_added_past_the_clicks_that_are_kept()
    {
        var full = new BackgroundRemovalPicks(
            Enumerable.Range(0, BackgroundRemovalPicks.MaxCount).Select(_ => new BackgroundRemovalPick(0, 0.5f, 0.5f, true, 0)));

        Assert.That(SubjectPickMath.Click(full, 0, 0.9f, 0.9f, false, [], null), Is.Null);
    }
}
