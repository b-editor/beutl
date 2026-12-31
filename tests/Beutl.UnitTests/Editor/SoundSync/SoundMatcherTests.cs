using Beutl.Editor.Services.SoundSync;

namespace Beutl.UnitTests.Editor.SoundSync;

[TestFixture]
public sealed class SoundMatcherTests
{
    private const int Rate = SoundTrack.SampleRate;

    [Test]
    public void The_same_talk_is_found_in_two_recordings()
    {
        float[] room = TestRoom.Talk(1, 40);
        SoundTrack camera = Hear(room, 3, 30, seed: 2, noise: 0.2, echo: 0.6);
        SoundTrack recorder = Hear(room, 10.0123, 20, seed: 3);

        SoundMatch match = SoundMatcher.Find(camera, recorder, CancellationToken.None)!;
        SoundMatch other = SoundMatcher.Find(recorder, camera, CancellationToken.None)!;

        Assert.Multiple(() =>
        {
            Assert.That(match.Shift, Is.EqualTo(7.0123).Within(0.0005));
            Assert.That(other.Shift, Is.EqualTo(-7.0123).Within(0.0005));
            Assert.That(match.Drift, Is.Null, "It is too short to tell.");
        });
    }

    [Test]
    public void Two_recordings_that_only_have_a_knock_each_have_no_common_sound()
    {
        SoundTrack one = Knock(Hear(TestRoom.Talk(1, 10), 0, 10, seed: 2), 3);
        SoundTrack other = Knock(Hear(TestRoom.Talk(5, 10), 0, 10, seed: 6), 6);

        Assert.That(SoundMatcher.Find(one, other, CancellationToken.None), Is.Null);

        static SoundTrack Knock(SoundTrack track, double at)
        {
            float[] samples = [.. track.Samples];
            var random = new Random(9);
            for (int i = 0; i < Rate / 50; i++) samples[(int)(at * Rate) + i] += (float)((random.NextDouble() - 0.5) * 2 * Math.Exp(-i / 40.0));
            return new SoundTrack(samples);
        }
    }

    [Test]
    public void A_clock_that_runs_fast_is_measured_over_all_of_the_recordings()
    {
        float[] room = TestRoom.Talk(1, 270);
        SoundTrack camera = Hear(room, 0, 268, seed: 2);
        SoundTrack recorder = Hear(room, 1.5, 262, seed: 3, drift: 60e-6);

        SoundMatch match = SoundMatcher.Find(camera, recorder, CancellationToken.None)!;

        Assert.Multiple(() =>
        {
            // The recorder is further and further ahead, so what it hears at the end lies later in its file.
            Assert.That(match.Drift, Is.EqualTo(-60e-6).Within(2e-6));
            Assert.That(match.ShiftAt(1.5), Is.EqualTo(1.5).Within(0.0005));
            Assert.That(match.Invert().ShiftAt(0), Is.EqualTo(-1.5).Within(0.0005));
        });
    }

    private static SoundTrack Hear(float[] room, double start, double seconds, int seed, double noise = 0.02, double echo = 0.3, double drift = 0)
        => new(TestRoom.Hear(room, start, seconds, seed, noise, echo, drift, Rate));
}
