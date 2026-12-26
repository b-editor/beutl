using Beutl.Media.Html;
using Beutl.Media.Source;

namespace Beutl.UnitTests.Engine.Html;

/// <summary>
/// A page that is as it was when it drew a frame is not drawn again: the frame is the frame at the later time, which is what makes a
/// title that holds still cost nothing after the first frame of it. The page is the one that says so, and a page that cannot say is drawn
/// every time.
/// </summary>
[TestFixture]
public sealed class HtmlFrameReuseTests
{
    private static HtmlPageRequest Request() => new("folder", "index.html", 8, 8);

    private static Counter<HtmlFrame> Frame(
        HtmlFrameService service,
        double seconds,
        HtmlClipSet? clips = null,
        string variables = "{}"
    ) => service.GetFrame(Request(), 1, seconds, 30, variables, clips, CancellationToken.None);

    private static FakeHtmlPageProvider Provider(Func<double, double, bool>? asItWas) =>
        new()
        {
            Duration = 30,
            SupportsClipSets = true,
            SupportsReuse = true,
            AsItWas = asItWas,
        };

    [Test]
    public void A_page_that_is_as_it_was_gives_the_frame_it_drew_before()
    {
        FakeHtmlPageProvider provider = Provider(static (_, _) => true);
        HtmlFrameService service = HtmlFrameService.For(provider);

        Counter<HtmlFrame> first = Frame(service, 1);
        Counter<HtmlFrame> second = Frame(service, 1 + (1 / 30.0));
        Counter<HtmlFrame> third = Frame(service, 2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.RenderCount, Is.EqualTo(1), "the page was drawn once");
            Assert.That(second.Value, Is.SameAs(first.Value));
            Assert.That(third.Value, Is.SameAs(first.Value));
            // The page is asked about the frame that it drew, which is the one that the later frames are.
            Assert.That(provider.ReuseQuestions, Is.EqualTo(new[] { (1.0, 1 + (1 / 30.0)), (1.0, 2.0) }).Within(1e-9));
        }

        first.Release();
        second.Release();
        third.Release();
    }

    [Test]
    public void A_page_that_changed_is_drawn_again()
    {
        FakeHtmlPageProvider provider = Provider(static (_, _) => false);
        HtmlFrameService service = HtmlFrameService.For(provider);

        Counter<HtmlFrame> first = Frame(service, 1);
        Counter<HtmlFrame> second = Frame(service, 1 + (1 / 30.0));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.RenderCount, Is.EqualTo(2));
            Assert.That(second.Value, Is.Not.SameAs(first.Value));
            Assert.That(provider.ReuseQuestions, Has.Count.EqualTo(1));
        }

        first.Release();
        second.Release();
    }

    [Test]
    public void A_page_is_compared_with_the_frame_it_drew_last_and_not_with_one_it_took_for_it()
    {
        // As it was for half a second after a draw.
        FakeHtmlPageProvider provider = Provider(static (drawn, now) => Math.Abs(now - drawn) < 0.5);
        HtmlFrameService service = HtmlFrameService.For(provider);

        using (Assert.EnterMultipleScope())
        {
            Counter<HtmlFrame> a = Frame(service, 1.0);
            Counter<HtmlFrame> b = Frame(service, 1.3);
            Counter<HtmlFrame> c = Frame(service, 1.6);
            Counter<HtmlFrame> d = Frame(service, 1.9);

            Assert.That(b.Value, Is.SameAs(a.Value));
            Assert.That(
                c.Value,
                Is.Not.SameAs(a.Value),
                "at 1.6 the page is not as it was at 1.0, even though it was at 1.3"
            );
            Assert.That(d.Value, Is.SameAs(c.Value));
            Assert.That(provider.RenderCount, Is.EqualTo(2));
            Assert.That(provider.ReuseQuestions, Is.EqualTo(new[] { (1.0, 1.3), (1.0, 1.6), (1.6, 1.9) }).Within(1e-9));

            a.Release();
            b.Release();
            c.Release();
            d.Release();
        }
    }

    [Test]
    public void Parts_of_a_page_are_compared_with_the_frames_of_the_same_parts()
    {
        FakeHtmlPageProvider provider = Provider(static (_, _) => true);
        HtmlFrameService service = HtmlFrameService.For(provider);
        HtmlClipSet a = HtmlClipSet.ForClip("a");
        HtmlClipSet b = HtmlClipSet.ForClip("b");

        Counter<HtmlFrame> a1 = Frame(service, 1, a);
        Counter<HtmlFrame> b1 = Frame(service, 1, b);
        Counter<HtmlFrame> a2 = Frame(service, 2, a);
        Counter<HtmlFrame> b2 = Frame(service, 2, b);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.RenderedParts.Select(r => r.Parts?.ToString()), Is.EqualTo(new[] { "a", "b" }));
            Assert.That(b1.Value, Is.Not.SameAs(a1.Value), "another part is another frame");
            Assert.That(a2.Value, Is.SameAs(a1.Value));
            Assert.That(b2.Value, Is.SameAs(b1.Value));
        }

        a1.Release();
        b1.Release();
        a2.Release();
        b2.Release();
    }

    [Test]
    public void A_page_with_other_variables_is_drawn_and_not_compared()
    {
        FakeHtmlPageProvider provider = Provider(static (_, _) => true);
        HtmlFrameService service = HtmlFrameService.For(provider);

        Counter<HtmlFrame> plain = Frame(service, 1);
        Counter<HtmlFrame> other = Frame(service, 2, variables: """{"title":"x"}""");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.RenderCount, Is.EqualTo(2));
            Assert.That(other.Value, Is.Not.SameAs(plain.Value));
            Assert.That(provider.ReuseQuestions, Is.Empty, "no frame of this page was drawn with these variables");
        }

        plain.Release();
        other.Release();
    }

    [Test]
    public void A_frame_that_the_cache_let_go_of_is_not_asked_about()
    {
        FakeHtmlPageProvider provider = Provider(static (_, _) => true);
        HtmlFrameService service = HtmlFrameService.For(provider);
        // Room for the frame that was drawn last only.
        service.FrameBudgetBytes = 1;

        Counter<HtmlFrame> a1 = Frame(service, 1, HtmlClipSet.ForClip("a"));
        Counter<HtmlFrame> b1 = Frame(service, 1, HtmlClipSet.ForClip("b"));
        Counter<HtmlFrame> a2 = Frame(service, 2, HtmlClipSet.ForClip("a"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                provider.RenderCount,
                Is.EqualTo(3),
                "the frame of a at 1 was gone, and there was nothing to be as it was"
            );
            Assert.That(provider.ReuseQuestions, Is.Empty);
        }

        a1.Release();
        b1.Release();
        a2.Release();
    }

    [Test]
    public void Reuse_can_be_turned_off_for_the_provider()
    {
        FakeHtmlPageProvider provider = Provider(static (_, _) => true);
        HtmlFrameService service = HtmlFrameService.For(provider);
        service.ReuseFrames = false;

        Counter<HtmlFrame> first = Frame(service, 1);
        Counter<HtmlFrame> second = Frame(service, 2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.RenderCount, Is.EqualTo(2));
            Assert.That(provider.ReuseQuestions, Is.Empty);
        }

        first.Release();
        second.Release();
    }

    [Test]
    public void A_page_that_cannot_say_is_drawn_for_every_time()
    {
        FakeHtmlPageProvider provider = Provider(static (_, _) => true);
        provider.SupportsReuse = false;
        HtmlFrameService service = HtmlFrameService.For(provider);

        Counter<HtmlFrame> first = Frame(service, 1);
        Counter<HtmlFrame> second = Frame(service, 2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.RenderCount, Is.EqualTo(2));
            Assert.That(second.Value, Is.Not.SameAs(first.Value));
        }

        first.Release();
        second.Release();
    }

    [Test]
    public void A_page_that_fails_while_it_is_compared_is_dropped_and_the_frame_before_stays()
    {
        FakeHtmlPageProvider provider = Provider(static (_, _) => false);
        HtmlFrameService service = HtmlFrameService.For(provider);

        Counter<HtmlFrame> first = Frame(service, 1);
        provider.RenderFailure = static (seconds, _) =>
            seconds > 1.5 ? new InvalidOperationException("the page broke") : null;

        using (Assert.EnterMultipleScope())
        {
            Assert.Throws<HtmlPageException>(() => Frame(service, 2));
            Assert.That(provider.DisposedPages, Is.EqualTo(1), "the page that broke is closed");
        }

        // The frame that was kept is served without opening the page again.
        Counter<HtmlFrame> again = Frame(service, 1);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(again.Value, Is.SameAs(first.Value));
            Assert.That(provider.Opened, Has.Count.EqualTo(1));
        }

        first.Release();
        again.Release();
    }
}
