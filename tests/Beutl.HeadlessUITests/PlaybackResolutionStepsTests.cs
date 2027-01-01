using Beutl.Models;

using Step = Beutl.Models.PlaybackResolutionSteps.Step;

namespace Beutl.HeadlessUITests;

// Plays with times that are made up, so nothing here waits or depends on the speed of the machine.
[TestFixture]
public class PlaybackResolutionStepsTests
{
    private const double FrameTime = 1000 / 30d;
    private static readonly Step s_full = new(1), s_half = new(0.5f), s_quarter = new(0.25f), s_few = new(0.25f, 4);

    [Test]
    public void Goes_down_within_a_few_frames_and_stays_where_it_keeps_up()
    {
        Playback playback = new(1, (step, _) => step == s_full ? 55 : step == s_half ? 27 : 23);

        playback.Play(frames: 1800);

        Assert.That(playback.Changes.Select(static change => (change.Frame, change.Step)), Is.EqualTo(new[] { (3, s_half) }));
    }

    [Test]
    public void Takes_fewer_samples_when_no_resolution_keeps_up()
    {
        Playback playback = new(1, (step, _) => step == s_full ? 120 : step == s_half ? 80 : step == s_quarter ? 50 : 12);

        playback.Play(frames: 1800);

        Assert.That(playback.Changes.Take(3).Select(static change => change.Step), Is.EqualTo(new[] { s_half, s_quarter, s_few }));
        Assert.That(playback.Steps.Current, Is.EqualTo(s_few));
        Assert.That(playback.Changes, Has.Count.EqualTo(3), "What is known about the step above is enough to stay.");
    }

    // The time goes into reading a video, for example.
    [Test]
    public void Goes_back_at_once_when_no_step_helps_and_tries_again_much_later()
    {
        Playback playback = new(1, (_, _) => 50);

        playback.Play(frames: 400);
        Assert.Multiple(() =>
        {
            Assert.That(playback.Changes.Select(static change => change.Step), Is.EqualTo(new[] { s_half, s_few, s_full }));
            Assert.That(playback.Changes[^1].Frame, Is.LessThan(15));
        });

        playback.Play(frames: 400);
        Assert.That(playback.Changes, Has.Count.EqualTo(6), "It tries once more after half a minute.");
    }

    [Test]
    public void Goes_up_again_after_two_seconds_with_room()
    {
        Playback playback = new(1, (step, frame) => frame < 60 ? (step == s_full ? 55 : 27) : step == s_full ? 8 : 5);

        playback.Play(frames: 60);
        TimeSpan isLighter = playback.Now;
        playback.Play(frames: 300);

        Assert.That(playback.Changes.Select(static change => change.Step), Is.EqualTo(new[] { s_half, s_full }));
        Assert.That(playback.Changes[1].Time - isLighter, Is.InRange(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2.5)));
    }

    [Test]
    public void A_step_up_that_does_not_hold_is_taken_back_and_waits_longer_each_time()
    {
        // At a half there always seems to be room, as the frames take less than when the two were compared.
        Playback playback = new(1, (step, frame) => step == s_full ? 45 : frame < 30 ? 30 : Math.Max(4, 20 - frame / 200d));

        playback.Play(frames: 3600);

        int[] raises = [.. playback.Changes.Where(static change => change.Step == s_full).Select(static change => change.Frame)];
        Assert.That(raises, Has.Length.LessThanOrEqualTo(4), "Two minutes of playback.");
        Assert.That(raises.Zip(raises.Skip(1), static (a, b) => b - a), Is.All.GreaterThan(300));
        Assert.That(playback.Steps.Current, Is.EqualTo(s_half));
    }

    [Test]
    public void One_long_frame_and_slow_frames_with_many_ready_change_nothing()
    {
        Playback playback = new(1, static (_, frame) => frame % 40 == 20 ? 150 : 15);

        playback.Play(frames: 600);

        Assert.That(playback.Changes, Is.Empty);
    }

    [Test]
    public void Tells_what_comes_next_while_there_is_time_to_prepare_it()
    {
        var steps = new PlaybackResolutionSteps(1, TimeSpan.FromMilliseconds(FrameTime));
        for (int i = 0; i < 4; i++)
            Assert.That(steps.Report(TimeSpan.FromMilliseconds(55 * i), TimeSpan.FromMilliseconds(55), readyFrames: 40), Is.False);

        Assert.That(steps.Upcoming, Is.EqualTo(s_half));
        Assert.That(steps.Current, Is.EqualTo(s_full));
    }

    [TestCase(0.65f, new[] { 0.65f, 0.5f, 0.25f, 0.25f })]
    [TestCase(0.5f, new[] { 0.5f, 0.25f, 0.25f })]
    [TestCase(0.2f, new[] { 0.2f, 0.2f })]
    public void Only_goes_to_scales_below_the_one_of_the_preview(float fitted, float[] scales)
    {
        // Each step brings something, but not enough.
        int drawn = 0;
        Playback playback = new(fitted, (_, _) => 400 * Math.Pow(0.99, drawn++));
        var seen = new List<float> { playback.Steps.Current.Scale };

        playback.Play(frames: 60);
        seen.AddRange(playback.Changes.Select(static change => change.Step.Scale).Take(scales.Length - 1));

        Assert.That(seen.Distinct(), Is.SubsetOf(scales.Distinct()));
        Assert.That(playback.Changes.Select(static change => change.Step), Has.Some.EqualTo(new Step(scales[^1], 4)));
    }

    // Draws one frame after the other, shows one in each frame time and skips those that are late, as playback does.
    private sealed class Playback(float fittedScale, Func<Step, int, double> cost)
    {
        private const int MaxReadyFrames = 60;
        private double _now;
        private double _ready;
        private int _frame;

        public PlaybackResolutionSteps Steps { get; } = new(fittedScale, TimeSpan.FromMilliseconds(FrameTime));

        public TimeSpan Now => TimeSpan.FromMilliseconds(_now);

        public List<(int Frame, Step Step, TimeSpan Time)> Changes { get; } = [];

        public void Play(int frames)
        {
            for (int i = 0; i < frames; i++, _frame++)
            {
                double drawn = cost(Steps.Current, _frame);
                // The drawing waits while enough frames are ready.
                double passed = Math.Max(drawn, _ready >= MaxReadyFrames ? FrameTime : 0);
                _now += passed;
                _ready = Math.Max(0, _ready - passed / FrameTime);
                if (Steps.Report(Now, TimeSpan.FromMilliseconds(drawn), (int)_ready))
                    Changes.Add((_frame, Steps.Current, Now));
                _ready++;
            }
        }
    }
}
