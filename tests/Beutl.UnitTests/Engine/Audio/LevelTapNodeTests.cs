using Beutl.Audio.Graph;
using Beutl.Audio.Graph.Nodes;
using Beutl.Media;

namespace Beutl.UnitTests.Engine.Audio;

[TestFixture]
public class LevelTapNodeTests
{
    private const int SampleRate = 96000;
    private const int Read = 1024;

    private static LevelTapNode CreateTap()
    {
        var tap = new LevelTapNode { ZIndex = 0, TimeOffset = MediaTime.Zero };
        tap.AddInput(new RampInputNode(SampleRate));
        return tap;
    }

    private static void Pull(LevelTapNode tap, int start, int count)
        => tap.Process(AudioTestContexts.Exact(MediaTime.FromSamples(start, SampleRate), count, SampleRate)).Dispose();

    private static TimeRange Second(int index) => new(MediaTime.FromSeconds(index), MediaTime.FromSeconds(1));

    private static float PeakAt(LevelTapNode tap, int sample)
    {
        foreach (LevelTapNode.PeakSegment segment in tap.Segments)
        {
            long index = sample - segment.Start.ToSamples(SampleRate, MidpointRounding.AwayFromZero);
            if (index >= 0 && index < segment.Count)
                return segment.Buffer.GetChannelData(0)[(int)index];
        }

        return float.NaN;
    }

    // A pitch shift pulls a second of 96 kHz audio in more than 64 reads.
    [Test]
    public void Record_ManySmallReadsInOneBlock_KeepsTheWholeBlock()
    {
        using LevelTapNode tap = CreateTap();
        int next = 0;
        for (int block = 0; block < 3; block++)
        {
            tap.BeginBlock(Second(block));
            for (; next < (block + 1) * SampleRate + 4 * Read; next += Read)
                Pull(tap, next, Read);

            for (int sample = block * SampleRate; sample < next; sample += 997)
            {
                if (PeakAt(tap, sample) != sample * 0.01f)
                    Assert.Fail($"Sample {sample} of block {block} holds {PeakAt(tap, sample)}.");
            }

            Assert.That(tap.Segments.Sum(segment => segment.Count), Is.LessThan(3 * SampleRate));
        }
    }

    [Test]
    public void Record_ReadInsideAMergedRun_ReplacesWhatFollows()
    {
        using LevelTapNode tap = CreateTap();
        tap.BeginBlock(Second(0));
        Pull(tap, 0, Read);
        Pull(tap, Read, Read);
        Pull(tap, Read / 2, Read / 4);

        Assert.Multiple(() =>
        {
            Assert.That(PeakAt(tap, Read / 2 - 1), Is.EqualTo((Read / 2 - 1) * 0.01f));
            Assert.That(PeakAt(tap, Read / 2), Is.EqualTo(Read / 2 * 0.01f));
            Assert.That(PeakAt(tap, Read), Is.NaN);
            Assert.That(tap.Segments.Sum(segment => segment.Count), Is.EqualTo(Read / 2 + Read / 4));
        });
    }
}
