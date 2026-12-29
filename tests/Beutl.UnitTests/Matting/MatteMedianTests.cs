using Beutl.Matting;
using Beutl.Media.Mattes;

namespace Beutl.UnitTests.Matting;

[TestFixture]
public sealed class MatteMedianTests
{
    // Longer than a vector, and with a rest.
    private const int Length = 131;

    [Test]
    public void It_is_the_value_in_the_middle([Values(3, 4, 5)] int count)
    {
        BackgroundMatte[] mattes = [.. Enumerable.Range(0, count).Select(seed => Create(new Random(seed)))];

        BackgroundMatte median = MatteMedian.Of(mattes);

        // Of four, the farthest from the frame has no say.
        int voices = count == 4 ? 3 : count;
        byte[] expected =
        [
            .. Enumerable.Range(0, Length).Select(i => mattes.Take(voices).Select(matte => matte.Values[i]).Order().ElementAt(voices / 2)),
        ];
        Assert.That(median.Values.ToArray(), Is.EqualTo(expected));
    }

    [Test]
    public void One_or_two_stay_what_the_frame_itself_has([Values(1, 2)] int count)
    {
        BackgroundMatte[] mattes = [.. Enumerable.Range(0, count).Select(seed => Create(new Random(seed)))];

        Assert.That(MatteMedian.Of(mattes), Is.SameAs(mattes[0]));
    }

    private static BackgroundMatte Create(Random random)
    {
        var values = new byte[Length];
        random.NextBytes(values);
        return new BackgroundMatte(Length, 1, values);
    }
}
