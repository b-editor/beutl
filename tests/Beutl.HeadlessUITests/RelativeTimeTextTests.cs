using Beutl.Editor.Components.Helpers;
using Beutl.Language;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class RelativeTimeTextTests
{
    [Test]
    public void ReadsAsHowLongAgoUntilTheDateIsWhatIdentifiesIt()
    {
        var now = new DateTimeOffset(2026, 8, 19, 12, 0, 0, TimeSpan.Zero);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(RelativeTimeText.Format(now, now), Is.EqualTo(Strings.TimeAgoJustNow));
            Assert.That(RelativeTimeText.Format(now.AddSeconds(30), now), Is.EqualTo(Strings.TimeAgoJustNow));
            Assert.That(
                RelativeTimeText.Format(now.AddMinutes(-5), now),
                Is.EqualTo(string.Format(Strings.TimeAgoMinutesFormat, 5))
            );
            Assert.That(
                RelativeTimeText.Format(now.AddHours(-3), now),
                Is.EqualTo(string.Format(Strings.TimeAgoHoursFormat, 3))
            );
            Assert.That(
                RelativeTimeText.Format(now.AddDays(-2), now),
                Is.EqualTo(string.Format(Strings.TimeAgoDaysFormat, 2))
            );
            Assert.That(
                RelativeTimeText.Format(now.AddDays(-30), now),
                Is.EqualTo(now.AddDays(-30).ToLocalTime().ToString("d")),
                "Past a week the calendar date is what identifies it."
            );
            Assert.That(
                RelativeTimeText.Format(now.AddMinutes(5), now),
                Is.EqualTo(Strings.TimeAgoJustNow),
                "A clock that is ahead of the server must not read as a negative age."
            );
        }
    }
}
