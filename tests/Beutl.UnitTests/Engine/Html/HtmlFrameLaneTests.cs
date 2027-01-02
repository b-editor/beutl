using Beutl.Media;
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
        long start = Environment.TickCount64;
        for (int round = 0; Environment.TickCount64 - start < TestLimits.Hang.TotalMilliseconds; round++)
        {
            double seconds = firstSeconds + round;
            service.Prefetch([Job(seconds, s_a), Job(seconds, s_b)]);
            Frame(service, seconds, s_a).Release();
            Frame(service, seconds, s_b).Release();
            if (provider.MostDrawsAtOnce >= 2)
            {
                return round;
            }

            Thread.Sleep(150);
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
        service.Prefetch([Job(900, s_a), Job(900, s_b)]);
        Frame(service, 900, s_a).Release();
        Frame(service, 900, s_b).Release();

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
    public void A_tab_that_is_not_used_for_a_while_is_closed_by_a_timer_though_no_frame_is_asked_for_any_more()
    {
        FakeHtmlPageProvider provider = Provider();
        HtmlFrameService service = HtmlFrameService.For(provider);
        service.MaxLanes = 2;
        Frame(service, 0, s_a).Release();
        Assert.That(DrawRoundsUntilTheyOverlap(service, provider, 1), Is.GreaterThanOrEqualTo(0));

        // The tab was drawn with a moment ago. Nothing asks the service for a frame from here on, as when playback stops or when every
        // frame is in the cache, and the tab goes when it has been unused for as long as a tab may be.
        service.ExtraLaneIdle = TimeSpan.FromMilliseconds(150);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SpinWait.SpinUntil(() => provider.DisposedPages == 1, TestLimits.Hang), Is.True, "the tab was closed");
            Assert.That(service.OpenPageCount, Is.EqualTo(1), "the first tab stays");
        }
    }

    [Test]
    public void A_tab_is_closed_by_the_timer_that_it_sets_when_it_is_opened()
    {
        FakeHtmlPageProvider provider = Provider();
        HtmlFrameService service = HtmlFrameService.For(provider);
        service.MaxLanes = 2;
        // Set before there is a tab: the tab that is opened sets the timer itself.
        service.ExtraLaneIdle = TimeSpan.FromMilliseconds(700);
        Frame(service, 0, s_a).Release();
        Assert.That(DrawRoundsUntilTheyOverlap(service, provider, 1), Is.GreaterThanOrEqualTo(0));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SpinWait.SpinUntil(() => provider.DisposedPages == 1, TestLimits.Hang), Is.True, "the tab was closed");
            Assert.That(service.OpenPageCount, Is.EqualTo(1));
        }
    }

    [Test]
    public void A_tab_that_is_used_is_not_closed_when_the_timer_wakes()
    {
        FakeHtmlPageProvider provider = Provider(delayMilliseconds: 10);
        HtmlFrameService service = HtmlFrameService.For(provider);
        service.MaxLanes = 2;
        Frame(service, 0, s_a).Release();
        Assert.That(DrawRoundsUntilTheyOverlap(service, provider, 1), Is.GreaterThanOrEqualTo(0));
        int opened = provider.Opened.Count;
        service.ExtraLaneIdle = TimeSpan.FromMilliseconds(400);

        // A frame every 100 ms for more than twice as long as a tab may go unused.
        long last = Environment.TickCount64;
        long longestPause = 0;
        for (int round = 0; round < 12; round++)
        {
            double seconds = 900 + round;
            service.Prefetch([Job(seconds, s_a), Job(seconds, s_b)]);
            Frame(service, seconds, s_a).Release();
            Frame(service, seconds, s_b).Release();
            Thread.Sleep(100);
            longestPause = Math.Max(longestPause, Environment.TickCount64 - last);
            last = Environment.TickCount64;
        }

        if (longestPause >= service.ExtraLaneIdle.TotalMilliseconds)
            Assert.Inconclusive($"The machine stood still for {longestPause} ms, so the tab did go unused.");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.DisposedPages, Is.Zero, "a tab that draws is not unused");
            Assert.That(provider.Opened, Has.Count.EqualTo(opened), "and it was not opened again");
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
    public void A_page_that_is_as_it_was_is_asked_once_for_a_frame_that_is_drawn_ahead_and_not_again_by_the_clip_that_waits_for_it()
    {
        FakeHtmlPageProvider provider = Provider(delayMilliseconds: 0);
        provider.SupportsReuse = true;
        provider.AsItWas = static (_, _) => true;
        HtmlFrameService service = HtmlFrameService.For(provider);
        service.MaxLanes = 1;
        // What the tab drew last of each part.
        Counter<HtmlFrame> a1 = Frame(service, 1, s_a);
        Counter<HtmlFrame> b1 = Frame(service, 1, s_b);

        service.Prefetch([Job(2, s_a), Job(2, s_b)]);
        Counter<HtmlFrame> a2 = Frame(service, 2, s_a);
        Counter<HtmlFrame> b2 = Frame(service, 2, s_b);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.ReuseQuestions, Has.Count.EqualTo(2), "each part was asked about once, by the draw ahead, and not again by its clip");
            Assert.That(provider.RenderCount, Is.EqualTo(2));
            Assert.That(a2.Value, Is.SameAs(a1.Value));
            Assert.That(b2.Value, Is.SameAs(b1.Value));
        }

        a1.Release();
        b1.Release();
        a2.Release();
        b2.Release();
    }

    [Test]
    public void Frames_that_stand_for_the_frames_of_other_times_do_not_weigh_the_picture_again_and_leave_the_frame_that_was_drawn_where_it_is()
    {
        FakeHtmlPageProvider provider = Provider(delayMilliseconds: 0);
        provider.SupportsReuse = true;
        provider.AsItWas = static (_, _) => true;
        HtmlFrameService service = HtmlFrameService.For(provider);
        // Room for one frame of 8 by 8 pixels, which is 256 bytes, and not for two.
        service.FrameBudgetBytes = 300;
        Frame(service, 1, s_a).Release();
        for (int second = 2; second <= 20; second++)
        {
            Frame(service, second, s_a).Release();
        }

        // The frame that was drawn is still the one that the next time is compared with, and is kept as it was.
        Frame(service, 1, s_a).Release();
        Frame(service, 21, s_a).Release();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.RenderCount, Is.EqualTo(1));
            Assert.That(provider.ReuseQuestions, Has.Count.EqualTo(20), "one for each time, and none for the time that was kept");
        }
    }

    [Test]
    public void A_picture_that_is_kept_under_two_times_stays_in_the_budget_until_both_of_them_go()
    {
        FakeHtmlPageProvider provider = Provider(delayMilliseconds: 0);
        provider.SupportsReuse = true;
        provider.AsItWas = static (_, _) => true;
        HtmlFrameService service = HtmlFrameService.For(provider);
        // Room for one frame of 8 by 8 pixels, which is 256 bytes, and not for two.
        service.FrameBudgetBytes = 300;

        // The picture of the first part is kept under 1, where it was drawn, and under 2, where the page was as it was.
        Frame(service, 1, s_a).Release();
        Frame(service, 2, s_a).Release();
        // The second part does not fit beside it. The first is pushed out under both of its times, and not under the older one only,
        // which would leave the picture in memory under the other while the cache counts the bytes of one picture.
        Frame(service, 3, s_b).Release();

        Assert.That(provider.FramesInMemory, Is.EqualTo(1), "only the frame of the second part is in memory");
    }

    [Test]
    public void Pictures_that_are_kept_under_many_times_are_pushed_out_with_all_of_their_times_when_new_frames_come()
    {
        FakeHtmlPageProvider provider = Provider(delayMilliseconds: 0);
        provider.SupportsReuse = true;
        // The page holds still for ten seconds at a time, and is another picture after them.
        provider.AsItWas = static (drawn, now) => Math.Floor(drawn / 10) == Math.Floor(now / 10);
        HtmlFrameService service = HtmlFrameService.For(provider);

        // Six pictures, each kept under ten times.
        for (int second = 0; second < 60; second++)
        {
            Frame(service, second, s_a).Release();
        }

        // The editor is scrubbed through them: a time of each picture is asked for, and the cache answers with the frame that it kept under that
        // time, which makes that time the last used and leaves the frame that was drawn where it was.
        for (int stretch = 0; stretch < 6; stretch++)
        {
            Frame(service, (stretch * 10) + 5, s_a).Release();
        }

        // The budget now holds three pictures, and the page goes on to new ones, each held still for ten seconds.
        service.FrameBudgetBytes = (3 * 256) + 1;
        for (int second = 60; second < 120; second++)
        {
            Frame(service, second, s_a).Release();
            Assert.That(provider.FramesInMemory, Is.LessThanOrEqualTo(3), $"after the frame at {second}");
        }

        Assert.That(provider.FramesInMemory, Is.EqualTo(3), "the cache is full, and not emptied to make room");
    }

    [Test]
    public void The_frames_that_stand_for_others_are_limited_in_number()
    {
        FakeHtmlPageProvider provider = Provider(delayMilliseconds: 0);
        provider.SupportsReuse = true;
        provider.AsItWas = static (_, _) => true;
        HtmlFrameService service = HtmlFrameService.For(provider);
        service.MaxFrameEntries = 5;

        for (int second = 1; second <= 30; second++)
        {
            Frame(service, second, s_a).Release();
        }

        Assert.That(service.CachedFrameCount, Is.LessThanOrEqualTo(5));
    }

    [Test]
    public void A_second_tab_whose_entry_was_closed_before_it_was_opened_is_not_opened()
    {
        FakeHtmlPageProvider provider = Provider(delayMilliseconds: 0);
        HtmlFrameService service = HtmlFrameService.For(provider);
        service.MaxLanes = 2;
        Frame(service, 0, s_a).Release();
        using var reached = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        service.BeforeOpening = lane =>
        {
            if (lane == 1)
            {
                reached.Set();
                release.Wait();
            }
        };

        // The second tab is opened by a thread of its own, which has its entry and not yet the gate of it.
        service.Prefetch([Job(1, s_a), Job(1, s_b)]);
        Assert.That(reached.Wait(TestLimits.Hang), Is.True);
        Thread.Sleep(100);
        service.Clear();
        release.Set();
        Thread.Sleep(300);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.Opened, Has.Count.EqualTo(1), "no page was opened for a tab that had been closed");
            Assert.That(provider.DisposedPages, Is.EqualTo(provider.Opened.Count));
        }
    }

    [Test]
    public void A_first_tab_whose_entry_was_evicted_before_it_was_opened_is_not_opened()
    {
        FakeHtmlPageProvider provider = Provider(delayMilliseconds: 0);
        HtmlFrameService service = HtmlFrameService.For(provider);
        service.MaxOpenPages = 1;
        using var reached = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int held = 0;
        service.BeforeOpening = _ =>
        {
            if (Interlocked.Exchange(ref held, 1) == 0)
            {
                reached.Set();
                release.Wait();
            }
        };

        // A frame of one page has made its entry, which is not open, and waits for the gate of it.
        Task first = Task.Run(() => Frame(service, 1, s_a, Request(8)).Release());
        Assert.That(reached.Wait(TestLimits.Hang), Is.True);
        // A frame of another page needs the room, and the entry that is not open is the oldest.
        Frame(service, 1, s_a, Request(9)).Release();
        release.Set();
        Assert.That(first.Wait(TestLimits.Hang), Is.True);
        service.Clear();

        Assert.That(provider.DisposedPages, Is.EqualTo(provider.Opened.Count), "every page that was opened was closed");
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

    [Test]
    public void Sequential_lookahead_pipelines_upcoming_frames_across_lanes_without_duplicate_draws()
    {
        FakeHtmlPageProvider provider = Provider(delayMilliseconds: 60);
        HtmlFrameService service = HtmlFrameService.For(provider);
        service.MaxLanes = 3;

        const int totalFrames = 18;
        for (int i = 0; i < totalFrames; i++)
        {
            double seconds = i / 30.0;
            var current = Job(seconds, null);
            var ahead = new List<HtmlFrameService.FrameJob>();
            for (int k = 1; k <= 3 && i + k < totalFrames; k++)
            {
                ahead.Add(Job((i + k) / 30.0, null));
            }

            service.PrefetchAhead(in current, ahead);
            Frame(service, seconds, null).Release();
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.MostDrawsAtOnce, Is.GreaterThanOrEqualTo(2), "upcoming frames overlapped across multiple tabs");
            Assert.That(provider.Opened.Count, Is.InRange(2, 3), "extra lanes opened up to MaxLanes");
            Assert.That(provider.RenderCount, Is.EqualTo(totalFrames), "each frame was drawn exactly once");
        }
    }

    [Test]
    public void Sequential_lookahead_does_not_open_extra_tabs_for_a_static_page()
    {
        FakeHtmlPageProvider provider = Provider(delayMilliseconds: 10);
        provider.SupportsReuse = true;
        provider.AsItWas = static (_, _) => true;
        HtmlFrameService service = HtmlFrameService.For(provider);
        service.MaxLanes = 3;

        for (int i = 0; i < 10; i++)
        {
            double seconds = i / 30.0;
            var current = Job(seconds, null);
            service.PrefetchAhead(in current, [Job((i + 1) / 30.0, null), Job((i + 2) / 30.0, null)]);
            if (i > 0)
            {
                Assert.That(service.OpenPageCount, Is.EqualTo(1), "no pending extra tab was requested for a static page");
            }

            Frame(service, seconds, null).Release();
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(service.OpenPageCount, Is.EqualTo(1));
            Assert.That(provider.Opened, Has.Count.EqualTo(1), "a static page keeps a single tab");
            Assert.That(provider.RenderCount, Is.EqualTo(1), "subsequent frames were reused without extra renders");
        }
    }

    [Test]
    public void Sequential_lookahead_does_not_prefetch_past_the_page_duration()
    {
        FakeHtmlPageProvider provider = Provider(delayMilliseconds: 10);
        provider.Duration = 3 / 30.0;
        HtmlFrameService service = HtmlFrameService.For(provider);
        service.MaxLanes = 2;

        // Draw two fresh frames so lookahead is armed, then request at the page end.
        Frame(service, 0 / 30.0, null).Release();
        Frame(service, 1 / 30.0, null).Release();
        Frame(service, 3 / 30.0, null).Release();
        int rendersAtEnd = provider.RenderCount;

        var current = Job(3 / 30.0, null);
        service.PrefetchAhead(in current, [Job(4 / 30.0, null), Job(5 / 30.0, null)]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(service.OpenPageCount, Is.EqualTo(1), "no pending extra tab was requested past the page duration");
            Assert.That(provider.RenderCount, Is.EqualTo(rendersAtEnd));
            Assert.That(provider.Opened, Has.Count.EqualTo(1), "no extra tab was opened past the page duration");
        }
    }

    [Test]
    public void Sequential_lookahead_does_not_open_extra_tabs_without_frame_contract()
    {
        FakeHtmlPageProvider provider = Provider(delayMilliseconds: 10);
        provider.HasFrameContract = false;
        HtmlFrameService service = HtmlFrameService.For(provider);
        service.MaxLanes = 3;

        for (int i = 0; i < 6; i++)
        {
            double seconds = i / 30.0;
            var current = Job(seconds, null);
            service.PrefetchAhead(in current, [Job((i + 1) / 30.0, null), Job((i + 2) / 30.0, null)]);
            if (i > 0)
            {
                Assert.That(service.OpenPageCount, Is.EqualTo(1), "no pending extra tab was requested without the frame contract");
            }

            Frame(service, seconds, null).Release();
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(service.OpenPageCount, Is.EqualTo(1));
            Assert.That(provider.Opened, Has.Count.EqualTo(1), "a non-seeking page stays on one tab");
            Assert.That(provider.MostDrawsAtOnce, Is.EqualTo(1));
        }
    }

    [Test]
    public void Prefetch_and_lookahead_reuse_bounded_background_worker_threads()
    {
        FakeHtmlPageProvider provider = Provider(delayMilliseconds: 5);
        HtmlFrameService service = HtmlFrameService.For(provider);
        service.MaxLanes = 2;

        for (int round = 0; round < 20; round++)
        {
            double seconds = round + 1;
            service.Prefetch([Job(seconds, s_a), Job(seconds, s_b)]);
            Frame(service, seconds, s_a).Release();
            Frame(service, seconds, s_b).Release();
        }

        for (int i = 0; i < 12; i++)
        {
            double seconds = 100 + (i / 30.0);
            var current = Job(seconds, null);
            service.PrefetchAhead(in current, [Job(100 + ((i + 1) / 30.0), null), Job(100 + ((i + 2) / 30.0), null)]);
            Frame(service, seconds, null).Release();
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(service.CreatedWorkerThreadCount, Is.GreaterThan(0));
            Assert.That(service.CreatedWorkerThreadCount, Is.LessThanOrEqualTo(service.MaxBackgroundWorkers));
            Assert.That(service.CreatedWorkerThreadCount, Is.LessThan(20), "worker threads are reused across frames instead of spawning one per frame");
        }
    }

    [Test]
    public void Idle_timer_does_not_close_an_extra_lane_while_it_is_actively_drawing()
    {
        FakeHtmlPageProvider provider = Provider(delayMilliseconds: 20);
        HtmlFrameService service = HtmlFrameService.For(provider);
        service.MaxLanes = 2;
        Frame(service, 0, s_a).Release();
        Assert.That(DrawRoundsUntilTheyOverlap(service, provider, 1), Is.GreaterThanOrEqualTo(0), "the second tab is open");

        using var drawEntered = new ManualResetEventSlim();
        using var releaseDraw = new ManualResetEventSlim();
        provider.DrawParts = (request, seconds, parts) =>
        {
            if (seconds == 900 && parts?.ToString() == "b+c")
            {
                drawEntered.Set();
                releaseDraw.Wait(TestLimits.Hang);
            }

            return new Bitmap(request.Width, request.Height, BitmapColorType.Bgra8888, BitmapAlphaType.Premul, BitmapColorSpace.Srgb);
        };

        service.ExtraLaneIdle = TimeSpan.FromMilliseconds(80);
        service.Prefetch([Job(900, s_a), Job(900, s_b)]);
        Task drawB = Task.Run(() => Frame(service, 900, s_b).Release());
        Frame(service, 900, s_a).Release();

        Assert.That(drawEntered.Wait(TestLimits.Hang), Is.True, "lane 1 entered DrawParts");
        Thread.Sleep(250); // short wait: let ExtraLaneIdle elapse while lane 1 is actively drawing

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.DisposedPages, Is.Zero, "an actively drawing extra lane must not be evicted or closed");
            Assert.That(service.OpenPageCount, Is.EqualTo(2), "the active extra lane stays registered");
        }

        releaseDraw.Set();
        Assert.That(drawB.Wait(TestLimits.Hang), Is.True);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SpinWait.SpinUntil(() => provider.DisposedPages == 1, TestLimits.Hang), Is.True, "once idle after drawing, the extra lane closes");
            Assert.That(service.OpenPageCount, Is.EqualTo(1));
        }
    }

    [Test]
    public void Clear_disarms_and_disposes_the_idle_timer()
    {
        FakeHtmlPageProvider provider = Provider();
        HtmlFrameService service = HtmlFrameService.For(provider);
        service.MaxLanes = 2;
        Frame(service, 0, s_a).Release();
        Assert.That(DrawRoundsUntilTheyOverlap(service, provider, 1), Is.GreaterThanOrEqualTo(0));
        Assert.That(service.HasIdleTimer, Is.True);

        service.Clear();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(service.HasIdleTimer, Is.False);
            Assert.That(service.OpenPageCount, Is.EqualTo(0));
            Assert.That(provider.DisposedPages, Is.EqualTo(2));
        }
    }

    [Test]
    public void Burst_prefetch_beyond_idle_workers_grows_pool_for_concurrent_pages()
    {
        FakeHtmlPageProvider provider = Provider(delayMilliseconds: 0);
        HtmlFrameService service = HtmlFrameService.For(provider);
        service.MaxLanes = 2;

        // Warm up 2 worker threads and let them settle back to idle.
        service.Prefetch([Job(1, s_a, Request(8)), Job(1, s_a, Request(9))]);
        Frame(service, 1, s_a, Request(8)).Release();
        Frame(service, 1, s_a, Request(9)).Release();

        // Now burst 4 distinct pages at once; all 4 must overlap concurrently on 4 workers.
        using var allEntered = new CountdownEvent(4);
        using var release = new ManualResetEventSlim();
        provider.DrawParts = (request, seconds, _) =>
        {
            if (seconds == 2)
            {
                allEntered.Signal();
                release.Wait(TestLimits.Hang);
            }

            return new Bitmap(request.Width, request.Height, BitmapColorType.Bgra8888, BitmapAlphaType.Premul, BitmapColorSpace.Srgb);
        };

        service.Prefetch([
            Job(2, s_a, Request(10)),
            Job(2, s_a, Request(11)),
            Job(2, s_a, Request(12)),
            Job(2, s_a, Request(13)),
        ]);

        bool overlapped = allEntered.Wait(TestLimits.Hang);
        release.Set();

        Frame(service, 2, s_a, Request(10)).Release();
        Frame(service, 2, s_a, Request(11)).Release();
        Frame(service, 2, s_a, Request(12)).Release();
        Frame(service, 2, s_a, Request(13)).Release();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(overlapped, Is.True, "burst prefetch must grow beyond currently idle workers to overlap independent page draws");
            Assert.That(provider.MostDrawsAtOnce, Is.GreaterThanOrEqualTo(4));
            Assert.That(service.CreatedWorkerThreadCount, Is.LessThanOrEqualTo(service.MaxBackgroundWorkers));
        }
    }
}
