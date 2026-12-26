using Beutl.Media.Html;
using Beutl.Media.Source;

namespace Beutl.UnitTests.Engine.Html;

/// <summary>
/// What a page reports while the browser draws a frame goes with the frame: through the service, out of the cache, and to the times
/// that the page reported it at and to no other, which a page that is as it was could otherwise carry to a time it did not.
/// </summary>
[TestFixture]
public sealed class HtmlFrameWarningTests
{
    private static HtmlPageRequest Request() => new("folder", "index.html", 8, 8);

    private static Counter<HtmlFrame> Frame(HtmlFrameService service, double seconds) =>
        service.GetFrame(Request(), 1, seconds, 30, "{}", clips: null, CancellationToken.None);

    [Test]
    public void A_frame_comes_with_what_the_page_reported_while_it_was_drawn()
    {
        var provider = new FakeHtmlPageProvider
        {
            Duration = 30,
            WarningsAt = static _ => ["seek threw: Error: boom", "console: the page complains"],
        };
        HtmlFrameService service = HtmlFrameService.For(provider);

        Counter<HtmlFrame> frame = Frame(service, 1);

        Assert.That(
            frame.Value.Warnings,
            Is.EqualTo(new[] { "seek threw: Error: boom", "console: the page complains" })
        );
        frame.Release();
    }

    [Test]
    public void A_page_that_reported_nothing_gives_a_frame_with_no_warnings()
    {
        var provider = new FakeHtmlPageProvider { Duration = 30 };
        HtmlFrameService service = HtmlFrameService.For(provider);

        Counter<HtmlFrame> frame = Frame(service, 1);

        Assert.That(frame.Value.Warnings, Is.Empty);
        frame.Release();
    }

    [Test]
    public void A_frame_from_the_cache_keeps_what_the_page_reported_when_it_was_drawn()
    {
        var provider = new FakeHtmlPageProvider
        {
            Duration = 30,
            WarningsAt = static _ => ["console: the page complains"],
        };
        HtmlFrameService service = HtmlFrameService.For(provider);

        Counter<HtmlFrame> drawn = Frame(service, 1);
        Counter<HtmlFrame> cached = Frame(service, 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.RenderCount, Is.EqualTo(1), "the second is the first, from the cache");
            Assert.That(cached.Value, Is.SameAs(drawn.Value));
            Assert.That(cached.Value.Warnings, Is.EqualTo(new[] { "console: the page complains" }));
        }

        drawn.Release();
        cached.Release();
    }

    // The page says it is as it was at every time, and it reported something at the first only. The frame of the first time says it for
    // that time; at the later time the page had nothing to report, so a frame that stood for it would say what is not its own.
    [Test]
    public void A_frame_the_page_reported_something_for_does_not_stand_for_a_later_time()
    {
        var provider = new FakeHtmlPageProvider
        {
            Duration = 30,
            SupportsReuse = true,
            AsItWas = static (_, _) => true,
            WarningsAt = static seconds => Math.Abs(seconds - 1) < 1e-6 ? ["seek threw: Error: boom"] : [],
        };
        HtmlFrameService service = HtmlFrameService.For(provider);

        Counter<HtmlFrame> first = Frame(service, 1);
        Counter<HtmlFrame> later = Frame(service, 2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Value.Warnings, Is.EqualTo(new[] { "seek threw: Error: boom" }));
            Assert.That(
                provider.RenderCount,
                Is.EqualTo(2),
                "the page is drawn at the later time, whatever it says of itself"
            );
            Assert.That(
                provider.ReuseQuestions,
                Is.Empty,
                "a frame with something to say is not one the page is asked to be the same as"
            );
            Assert.That(later.Value, Is.Not.SameAs(first.Value));
            Assert.That(later.Value.Warnings, Is.Empty, "what the page reported at 1 is not what it reported at 2");
        }

        first.Release();
        later.Release();
    }

    // The other way round, which the first does not tell from a service that never reuses a frame: a frame with nothing to say still
    // stands for the times after it, and then the page is the one that says whether it is as it was.
    [Test]
    public void A_frame_with_nothing_to_report_still_stands_for_a_later_time_where_the_page_is_as_it_was()
    {
        var provider = new FakeHtmlPageProvider
        {
            Duration = 30,
            SupportsReuse = true,
            AsItWas = static (_, _) => true,
        };
        HtmlFrameService service = HtmlFrameService.For(provider);

        Counter<HtmlFrame> first = Frame(service, 1);
        Counter<HtmlFrame> later = Frame(service, 2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.RenderCount, Is.EqualTo(1));
            Assert.That(later.Value, Is.SameAs(first.Value));
            Assert.That(provider.ReuseQuestions, Is.EqualTo(new[] { (1.0, 2.0) }).Within(1e-9));
        }

        first.Release();
        later.Release();
    }
}
