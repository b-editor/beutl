using Beutl.Media.Html;
using Beutl.Media.Source;

namespace Beutl.UnitTests.Engine.Html;

/// <summary>
/// The frames of one scene frame that ask for several renders are drawn together: renders of different pages at once, and renders of one
/// page in tabs of their own, which a page is opened in when it is asked for twice at once. The browser is a fake whose draws take a while,
/// so draws that overlap are told from draws in turn.
/// </summary>
[TestFixture]
public sealed class HtmlFrameLaneTests
{
    private static readonly HtmlClipSet s_a = HtmlClipSet.Create(true, ["a"]);
    private static readonly HtmlClipSet s_b = HtmlClipSet.Create(false, ["b", "c"]);

    private static HtmlPageRequest Request(int width = 8) => new("folder", "index.html", width, 8);

    private static HtmlFrameService.FrameJob Job(double seconds, HtmlClipSet? clips, HtmlPageRequest? request = null, CancellationToken token = default)
        => new(request ?? Request(), 1, seconds, 30, "{}", clips, token);

    private static Counter<HtmlFrame> Frame(HtmlFrameService service, double seconds, HtmlClipSet? clips, HtmlPageRequest? request = null)
        => service.GetFrame(request ?? Request(), 1, seconds, 30, "{}", clips, CancellationToken.None);

    private static FakeHtmlPageProvider Provider(int delayMilliseconds = 100) => new()
    {
        Duration = 1000,
        SupportsClipSets = true,
        RenderDelay = TimeSpan.FromMilliseconds(delayMilliseconds),
    };

    // Asks for the two parts at the time as a scene does, a round after another, until the page has a second tab and the two draws
    // overlapped: the tab opens in the background, for the rounds that come after the one that asked for it.
    private static int DrawRoundsUntilTheyOverlap(HtmlFrameService service, FakeHtmlPageProvider provider, double firstSeconds)
    {
        for (int round = 0; round < 40; round++)
        {
            double seconds = firstSeconds + round;
            service.Prefetch([Job(seconds, s_a), Job(seconds, s_b)]);
            Frame(service, seconds, s_a).Release();
            Frame(service, seconds, s_b).Release();
            if (provider.MostDrawsAtOnce >= 2)
            {
                return round;
            }

            Thread.Sleep(50);
        }

        return -1;
    }

    [Test]
    public void Two_frames_of_one_page_are_drawn_by_two_tabs_at_once()
    {
        FakeHtmlPageProvider provider = Provider();
        HtmlFrameService service = HtmlFrameService.For(provider);
        service.MaxLanes = 2;
        // The first tab, which the frames of the page are drawn by until there is another.
        Frame(service, 0, s_a).Release();

        int round = DrawRoundsUntilTheyOverlap(service, provider, 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(round, Is.GreaterThanOrEqualTo(0), "the draws overlapped in some round");
            Assert.That(provider.MostDrawsAtOnce, Is.EqualTo(2));
            Assert.That(provider.Opened, Has.Count.EqualTo(2), "a second tab, and no third");
            Assert.That(service.OpenPageCount, Is.EqualTo(2));
            // Each of them drawn once: a clip that asks for a frame under way waits for it.
            Assert.That(provider.RenderCount, Is.EqualTo(1 + (2 * (round + 1))));
            Assert.That(provider.RenderedOn.Select(r => r.Page).Distinct().Order(), Is.EqualTo(new[] { 0, 1 }));
        }
    }

    [Test]
    public void A_frame_that_is_asked_for_while_it_is_being_drawn_is_waited_for_and_not_drawn_twice()
    {
        FakeHtmlPageProvider provider = Provider(delayMilliseconds: 200);
        HtmlFrameService service = HtmlFrameService.For(provider);
        service.MaxLanes = 1;

        service.Prefetch([Job(1, s_a), Job(1, s_b)]);
        // The draw of the second part is under way, or waits for the tab of the first one; either way it is the frame that this gives.
        Frame(service, 1, s_b).Release();
        Frame(service, 1, s_a).Release();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.RenderedParts, Has.Count.EqualTo(2));
            Assert.That(provider.RenderedParts.Select(r => r.Parts?.ToString()), Is.EquivalentTo(new[] { "page+a", "b+c" }));
        }
    }

    [Test]
    public void A_frame_that_another_tab_is_drawing_is_waited_for_and_not_drawn_again_by_the_first()
    {
        FakeHtmlPageProvider provider = Provider(delayMilliseconds: 10);
        HtmlFrameService service = HtmlFrameService.For(provider);
        service.MaxLanes = 2;
        Frame(service, 0, s_a).Release();
        Assert.That(DrawRoundsUntilTheyOverlap(service, provider, 1), Is.GreaterThanOrEqualTo(0), "the second tab is open");

        // The second part is the slow one, and is the one that the second tab draws: the first tab is free for a long while before it is done.
        provider.RenderDelayOf = static parts => parts?.ToString() == "b+c" ? TimeSpan.FromMilliseconds(400) : TimeSpan.FromMilliseconds(10);
        int before = provider.RenderedParts.Count;
        service.Prefetch([Job(200, s_a), Job(200, s_b)]);
        Frame(service, 200, s_a).Release();
        Frame(service, 200, s_b).Release();

        Assert.That(provider.RenderedParts.Count - before, Is.EqualTo(2), "each part once, and the second one by the tab that was drawing it");
    }

    [Test]
    public void One_frame_is_not_drawn_ahead_of_the_clip_that_asks_for_it()
    {
        FakeHtmlPageProvider provider = Provider();
        HtmlFrameService service = HtmlFrameService.For(provider);

        service.Prefetch([Job(1, s_a)]);
        service.Prefetch([Job(1, s_a), Job(1, s_a)]);
        Thread.Sleep(150);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.Opened, Is.Empty);
            Assert.That(provider.RenderCount, Is.EqualTo(0));
        }
    }

    [Test]
    public void Starting_renders_together_can_be_turned_off_for_the_provider()
    {
        FakeHtmlPageProvider provider = Provider(delayMilliseconds: 0);
        HtmlFrameService service = HtmlFrameService.For(provider);
        service.Prefetching = false;

        service.Prefetch([Job(1, s_a), Job(1, s_b)]);
        Thread.Sleep(100);

        Assert.That(provider.RenderCount, Is.EqualTo(0));
    }

    [Test]
    public void Frames_that_are_kept_are_not_drawn_ahead_again()
    {
        FakeHtmlPageProvider provider = Provider(delayMilliseconds: 0);
        HtmlFrameService service = HtmlFrameService.For(provider);
        Frame(service, 1, s_a).Release();
        Frame(service, 1, s_b).Release();

        service.Prefetch([Job(1, s_a), Job(1, s_b)]);
        Thread.Sleep(100);

        Assert.That(provider.RenderCount, Is.EqualTo(2));
    }

    [Test]
    public void A_frame_that_could_not_be_drawn_ahead_is_left_to_the_clip_that_asks_for_it_to_report()
    {
        FakeHtmlPageProvider provider = Provider(delayMilliseconds: 0);
        provider.RenderFailure = static (seconds, _) => seconds == 1 ? new InvalidOperationException("the page broke") : null;
        HtmlFrameService service = HtmlFrameService.For(provider);

        service.Prefetch([Job(1, s_a), Job(1, s_b)]);

        HtmlPageException ex = Assert.Throws<HtmlPageException>(() => Frame(service, 1, s_a))!;
        Assert.That(ex.Message, Does.Contain("the page broke"));
    }

    [Test]
    public void With_one_lane_the_frames_of_a_page_are_drawn_in_turn_and_the_frames_of_other_pages_at_once()
    {
        FakeHtmlPageProvider provider = Provider();
        HtmlFrameService service = HtmlFrameService.For(provider);
        service.MaxLanes = 1;

        service.Prefetch([Job(1, s_a), Job(1, s_b)]);
        Frame(service, 1, s_a).Release();
        Frame(service, 1, s_b).Release();
        int onOnePage = provider.MostDrawsAtOnce;

        // Two pages of two sizes are two pages, and are opened and drawn by tabs of their own.
        service.Prefetch([Job(2, s_a, Request(8)), Job(2, s_a, Request(9))]);
        Frame(service, 2, s_a, Request(8)).Release();
        Frame(service, 2, s_a, Request(9)).Release();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(onOnePage, Is.EqualTo(1));
            Assert.That(provider.MostDrawsAtOnce, Is.EqualTo(2));
            Assert.That(provider.Opened, Has.Count.EqualTo(2), "one tab for the page of the first size, and one for the page of the other");
        }
    }

    [Test]
    public void A_second_tab_that_cannot_be_opened_leaves_the_frames_to_the_first()
    {
        FakeHtmlPageProvider provider = Provider(delayMilliseconds: 10);
        provider.OpenFailure = request => provider.Opened.Count > 1 ? new HtmlPageException("no room for another tab") : null;
        HtmlFrameService service = HtmlFrameService.For(provider);
        service.MaxLanes = 2;
        Frame(service, 0, s_a).Release();

        for (int round = 1; round <= 5; round++)
        {
            service.Prefetch([Job(round, s_a), Job(round, s_b)]);
            Frame(service, round, s_a).Release();
            Frame(service, round, s_b).Release();
            Thread.Sleep(30);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.RenderCount, Is.EqualTo(11), "every frame was drawn");
            Assert.That(provider.Opened, Has.Count.EqualTo(2), "the second tab was tried once, and not tried again at once");
            Assert.That(provider.RenderedOn.Select(r => r.Page).Distinct(), Is.EqualTo(new[] { 0 }));
        }
    }

    [Test]
    public void Tabs_besides_the_first_are_limited()
    {
        FakeHtmlPageProvider provider = Provider(delayMilliseconds: 10);
        HtmlFrameService service = HtmlFrameService.For(provider);
        service.MaxLanes = 2;
        service.MaxExtraLanes = 0;
        Frame(service, 0, s_a).Release();

        for (int round = 1; round <= 5; round++)
        {
            service.Prefetch([Job(round, s_a), Job(round, s_b)]);
            Frame(service, round, s_a).Release();
            Frame(service, round, s_b).Release();
        }

        Assert.That(provider.Opened, Has.Count.EqualTo(1));
    }

    [Test]
    public void A_tab_that_is_not_used_for_a_while_is_closed_and_the_others_stay()
    {
        FakeHtmlPageProvider provider = Provider();
        HtmlFrameService service = HtmlFrameService.For(provider);
        service.MaxLanes = 2;
        Frame(service, 0, s_a).Release();
        Assert.That(DrawRoundsUntilTheyOverlap(service, provider, 1), Is.GreaterThanOrEqualTo(0));

        // The tab was drawn with a moment ago, and is not drawn with again.
        service.ExtraLaneIdle = TimeSpan.FromMilliseconds(150);
        Thread.Sleep(400);
        // Any frame of a page that is not kept looks at the tabs.
        Frame(service, 500, s_a).Release();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.DisposedPages, Is.EqualTo(1));
            Assert.That(service.OpenPageCount, Is.EqualTo(1));
        }
    }

    [Test]
    public void Closing_the_service_closes_every_tab()
    {
        FakeHtmlPageProvider provider = Provider();
        HtmlFrameService service = HtmlFrameService.For(provider);
        service.MaxLanes = 2;
        Frame(service, 0, s_a).Release();
        Assert.That(DrawRoundsUntilTheyOverlap(service, provider, 1), Is.GreaterThanOrEqualTo(0));

        service.Clear();

        Assert.That(provider.DisposedPages, Is.EqualTo(2));
    }

    [Test]
    public void A_frame_whose_clip_gave_up_is_not_drawn_ahead()
    {
        FakeHtmlPageProvider provider = Provider(delayMilliseconds: 0);
        HtmlFrameService service = HtmlFrameService.For(provider);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        service.Prefetch([Job(1, s_a, token: cancelled.Token), Job(1, s_b, token: cancelled.Token)]);
        Thread.Sleep(100);

        Assert.That(provider.RenderCount, Is.EqualTo(0));
        // The frame can still be asked for afterwards: nothing is left waiting.
        Frame(service, 1, s_a).Release();
        Assert.That(provider.RenderCount, Is.EqualTo(1));
    }
}
