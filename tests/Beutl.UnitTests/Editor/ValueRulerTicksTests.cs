using System.Globalization;
using Beutl.Editor.Components.Helpers;

namespace Beutl.UnitTests.Editor;

[TestFixture]
[SetCulture("")]
public class ValueRulerTicksTests
{
    private static string[] Texts(double pixelsPerUnit, int first, int count, bool asPower = false)
    {
        var ticks = ValueRulerTicks.Create(pixelsPerUnit);
        return [.. Enumerable.Range(first, count).Select(i => ticks.GetText(i * ticks.TicksPerText, asPower))];
    }

    [TestCase(100, "-0.5 0 0.5 1")]
    [TestCase(48, "-1 0 1 2")]
    [TestCase(47, "-2 0 2 4")]
    [TestCase(20, "-5 0 5 10")]
    [TestCase(2.4, "-20 0 20 40")]
    [TestCase(0.5, "-100 0 100 200")]
    [TestCase(0.001, "-50000 0 50000 100000")]
    [TestCase(24000, "-0.002 0 0.002 0.004")]
    public void The_texts_are_round_at_every_zoom(double pixelsPerUnit, string expected)
    {
        Assert.That(string.Join(' ', Texts(pixelsPerUnit, -1, 4)), Is.EqualTo(expected));
    }

    [Test]
    public void The_error_of_a_double_does_not_show()
    {
        string[] expected = [.. Enumerable.Range(0, 200).Select(i => (i * 0.1m).ToString("0.#", CultureInfo.InvariantCulture))];
        Assert.That(Texts(480, 0, 200), Is.EqualTo(expected));
    }

    [Test]
    public void A_power_of_ten_keeps_every_digit()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Texts(0.00005, 1, 3, asPower: true), Is.EqualTo(new[] { "1e6", "2e6", "3e6" }));
            Assert.That(Texts(48, 1234567, 1, asPower: true), Is.EqualTo(new[] { "1.234567e6" }));
        }
    }

    [Test]
    public void Ticks_lines_and_texts_keep_their_distances()
    {
        using (Assert.EnterMultipleScope())
        {
            for (double pixelsPerUnit = 1e6; pixelsPerUnit > 1e-6; pixelsPerUnit *= 0.83)
            {
                var ticks = ValueRulerTicks.Create(pixelsPerUnit);
                string at = $"at {pixelsPerUnit}";
                double text = ticks.TextStep * pixelsPerUnit;
                Assert.That(text, Is.InRange(ValueRulerTicks.MinTextDistance * 0.99, ValueRulerTicks.MinTextDistance * 2.51), at);
                Assert.That(text / ticks.TicksPerText, Is.GreaterThanOrEqualTo(ValueRulerTicks.MinTickDistance), at);
                Assert.That(ticks.TicksPerText % ticks.TicksPerLine, Is.Zero, at);
                Assert.That(text * ticks.TicksPerLine / ticks.TicksPerText, Is.GreaterThanOrEqualTo(ValueRulerTicks.MinLineDistance), at);

                // The ticks stand on round values too.
                double leading = double.Parse((ticks.TextStep / ticks.TicksPerText).ToString("e10", CultureInfo.InvariantCulture)[..12], CultureInfo.InvariantCulture);
                Assert.That(leading, Is.AnyOf(1d, 2d, 5d), at);
            }
        }
    }

    [Test]
    public void The_ticks_cover_the_view_from_the_bottom_to_the_top()
    {
        // 200 is every 100 px, and 0 is 350 px below the top.
        var ticks = ValueRulerTicks.Create(0.5);
        (long Index, double Y)[] visible = [.. ticks.GetTicks(350, 120, 420)];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(visible.Where(tick => ticks.HasText(tick.Index)).Select(tick => (ticks.GetText(tick.Index), tick.Y)),
                Is.EqualTo(new[] { ("-100", 400d), ("0", 350d), ("100", 300d), ("200", 250d), ("300", 200d), ("400", 150d) }));
            Assert.That(visible.First().Y, Is.EqualTo(420));
            Assert.That(visible.Last().Y, Is.EqualTo(120));
        }
    }

    [TestCase(0, 350)]
    [TestCase(-1, 350)]
    [TestCase(double.NaN, 350)]
    [TestCase(double.PositiveInfinity, 350)]
    [TestCase(double.Epsilon, 350)]
    [TestCase(1, double.NaN)]
    [TestCase(1, double.PositiveInfinity)]
    [TestCase(1, 1e20)]
    public void There_are_no_ticks_without_a_usable_zoom_or_position(double pixelsPerUnit, double baseline)
    {
        Assert.That(ValueRulerTicks.Create(pixelsPerUnit).GetTicks(baseline, 0, 400), Is.Empty);
    }
}
