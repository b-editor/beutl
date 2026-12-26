using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Html;
using Beutl.Media.Source;

namespace Beutl.UnitTests.Engine.Html;

[TestFixture]
public sealed class HtmlFrameServiceTests
{
    private static HtmlPageRequest Request(int width = 8, int height = 8, float scale = 1f) =>
        new("folder", "index.html", width, height, scale);

    private static Counter<HtmlFrame> Frame(
        HtmlFrameService service,
        double seconds,
        string variables = "{}",
        HtmlPageRequest? request = null,
        long revision = 1
    ) => service.GetFrame(request ?? Request(), revision, seconds, 30, variables, CancellationToken.None);

    [Test]
    public void A_frame_is_drawn_once_and_then_served_from_the_cache()
    {
        var provider = new FakeHtmlPageProvider();
        HtmlFrameService service = HtmlFrameService.For(provider);

        Counter<HtmlFrame> first = Frame(service, 0.5);
        // Less than half a frame later is the same frame.
        Counter<HtmlFrame> again = Frame(service, 0.5 + (1 / 60.0) - 0.001);
        Counter<HtmlFrame> next = Frame(service, 0.5 + (1 / 30.0));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.Opened, Has.Count.EqualTo(1));
            Assert.That(provider.RenderCount, Is.EqualTo(2));
            Assert.That(again.Value, Is.SameAs(first.Value));
            Assert.That(next.Value, Is.Not.SameAs(first.Value));
            Assert.That(provider.Renders[0].Seconds, Is.EqualTo(15 / 30.0).Within(1e-9));
            Assert.That(provider.Renders[1].Seconds, Is.EqualTo(16 / 30.0).Within(1e-9));
        }

        first.Release();
        again.Release();
        next.Release();
    }

    [Test]
    public void Frames_of_one_page_are_kept_apart_by_the_parts_that_they_draw()
    {
        var provider = new FakeHtmlPageProvider { Duration = 10, SupportsClipSets = true };
        HtmlFrameService service = HtmlFrameService.For(provider);
        HtmlClipSet both = HtmlClipSet.Create(false, ["a", "b"]);

        Counter<HtmlFrame> whole = service.GetFrame(Request(), 1, 1, 30, "{}", clips: null, CancellationToken.None);
        Counter<HtmlFrame> a = service.GetFrame(
            Request(),
            1,
            1,
            30,
            "{}",
            HtmlClipSet.ForClip("a"),
            CancellationToken.None
        );
        Counter<HtmlFrame> together = service.GetFrame(Request(), 1, 1, 30, "{}", both, CancellationToken.None);
        // The same parts, made another way, are the same frame.
        Counter<HtmlFrame> togetherAgain = service.GetFrame(
            Request(),
            1,
            1,
            30,
            "{}",
            HtmlClipSet.Create(false, ["b", "a"]),
            CancellationToken.None
        );
        // A clip id of one part is a set of one part.
        Counter<HtmlFrame> byIdentifier = service.GetFrame(Request(), 1, 1, 30, "{}", "a", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.Opened, Has.Count.EqualTo(1));
            Assert.That(
                provider.RenderedParts.Select(r => r.Parts?.ToString()),
                Is.EqualTo(new[] { null, "a", "a+b" })
            );
            Assert.That(togetherAgain.Value, Is.SameAs(together.Value));
            Assert.That(byIdentifier.Value, Is.SameAs(a.Value));
            Assert.That(together.Value, Is.Not.SameAs(whole.Value));
        }

        whole.Release();
        a.Release();
        together.Release();
        togetherAgain.Release();
        byIdentifier.Release();
    }

    [Test]
    public void The_order_of_a_page_is_asked_at_each_time_and_kept_for_every_scale_it_is_drawn_at()
    {
        var provider = new FakeHtmlPageProvider
        {
            Duration = 10,
            SupportsClipSets = true,
            PaintOrder = new Dictionary<string, int> { ["a"] = 1, ["b"] = 2 },
        };
        HtmlFrameService service = HtmlFrameService.For(provider);

        IReadOnlyDictionary<string, HtmlClipPaintInfo>? first = Clips(service, Request(), 1, 0.5, "{}");
        // The same time at another scale: the page that answers is the one that is open, and what it said is kept.
        IReadOnlyDictionary<string, HtmlClipPaintInfo>? sameTime = Clips(service, Request(scale: 2f), 1, 0.5, "{}");
        // Another time is another question, since a page can stack its clips differently as it plays.
        IReadOnlyDictionary<string, HtmlClipPaintInfo>? later = Clips(service, Request(), 1, 3, "{}");
        // The order is of the page as the variables make it, and the next set of them is another question.
        IReadOnlyDictionary<string, HtmlClipPaintInfo>? other = Clips(service, Request(), 1, 3, "{\"n\":2}");
        // A time that was asked is not asked again, however long ago.
        IReadOnlyDictionary<string, HtmlClipPaintInfo>? again = Clips(service, Request(), 1, 0.5, "{}");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                first!.ToDictionary(p => p.Key, p => p.Value.PaintOrder),
                Is.EqualTo(new Dictionary<string, int> { ["a"] = 1, ["b"] = 2 })
            );
            Assert.That(sameTime, Is.SameAs(first));
            Assert.That(again, Is.SameAs(first));
            Assert.That(later, Is.Not.Null);
            Assert.That(other, Is.Not.Null);
            Assert.That(provider.PaintOrderTimes, Is.EqualTo(new[] { 0.5, 3, 3 }));
            Assert.That(
                provider.Opened,
                Has.Count.EqualTo(1),
                "a page of the file was open already, whatever its scale"
            );
        }
    }

    [Test]
    public void The_styles_of_the_clips_are_asked_for_only_by_a_question_that_wants_them_and_kept_for_the_ones_that_do_not()
    {
        var style = new HtmlClipStyle(
            "multiply",
            "",
            1,
            new Rect(0, 0, 10, 10),
            [],
            StackingContext: false,
            BackdropRoot: false,
            ShapedBox: false,
            DescendantBlend: false,
            DescendantBackdrop: false
        );
        var provider = new FakeHtmlPageProvider
        {
            Duration = 10,
            SupportsClipSets = true,
            ClipsAt = _ => new Dictionary<string, HtmlClipPaintInfo> { ["a"] = new(1, style), ["b"] = new(2) },
        };
        HtmlFrameService service = HtmlFrameService.For(provider);

        IReadOnlyDictionary<string, HtmlClipPaintInfo>? plain = Clips(service, Request(), 1, 1, "{}");
        // What was kept has no styles, so a question that wants them is asked again, and what answers it serves the ones that do not.
        IReadOnlyDictionary<string, HtmlClipPaintInfo>? styled = Clips(
            service,
            Request(),
            1,
            1,
            "{}",
            includeStyles: true
        );
        IReadOnlyDictionary<string, HtmlClipPaintInfo>? plainAfter = Clips(service, Request(), 1, 1, "{}");
        IReadOnlyDictionary<string, HtmlClipPaintInfo>? styledAgain = Clips(
            service,
            Request(),
            1,
            1,
            "{}",
            includeStyles: true
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(plain!["a"].Style, Is.Null, "the page was not asked for them");
            Assert.That(styled!["a"].Style, Is.EqualTo(style));
            Assert.That(styled["b"].Style, Is.Null, "a clip that the page has no style for is as it was");
            Assert.That(plainAfter, Is.SameAs(styled));
            Assert.That(styledAgain, Is.SameAs(styled));
            Assert.That(provider.ClipQueries, Is.EqualTo(new[] { (1.0, false), (1.0, true) }));
        }
    }

    [Test]
    public void A_page_that_stacks_its_clips_differently_as_it_plays_is_asked_at_each_time_it_is_drawn_at()
    {
        // The script of the page puts b over a for the first two seconds, and a over b after that.
        var provider = new FakeHtmlPageProvider
        {
            Duration = 10,
            SupportsClipSets = true,
            PaintOrderAt = seconds =>
                seconds < 2
                    ? new Dictionary<string, int> { ["a"] = 1, ["b"] = 2 }
                    : new Dictionary<string, int> { ["a"] = 2, ["b"] = 1 },
        };
        HtmlFrameService service = HtmlFrameService.For(provider);

        IReadOnlyDictionary<string, HtmlClipPaintInfo>? early = Clips(service, Request(), 1, 1, "{}");
        IReadOnlyDictionary<string, HtmlClipPaintInfo>? late = Clips(service, Request(), 1, 3, "{}");
        IReadOnlyDictionary<string, HtmlClipPaintInfo>? earlyAgain = Clips(service, Request(), 1, 1, "{}");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                early!.ToDictionary(p => p.Key, p => p.Value.PaintOrder),
                Is.EqualTo(new Dictionary<string, int> { ["a"] = 1, ["b"] = 2 })
            );
            Assert.That(
                late!.ToDictionary(p => p.Key, p => p.Value.PaintOrder),
                Is.EqualTo(new Dictionary<string, int> { ["a"] = 2, ["b"] = 1 }),
                "the order at 3 s is not the one the page had at 1 s"
            );
            Assert.That(earlyAgain, Is.SameAs(early));
            Assert.That(provider.PaintOrderTimes, Is.EqualTo(new[] { 1.0, 3.0 }));
        }
    }

    [Test]
    public void A_time_past_the_end_of_the_page_is_the_end_of_it_and_one_answer()
    {
        var provider = new FakeHtmlPageProvider
        {
            Duration = 2,
            SupportsClipSets = true,
            PaintOrder = new Dictionary<string, int> { ["a"] = 1 },
        };
        HtmlFrameService service = HtmlFrameService.For(provider);

        PaintOrder(service, Request(), 1, 2, 30, "{}", CancellationToken.None);
        PaintOrder(service, Request(), 1, 5, 30, "{}", CancellationToken.None);
        PaintOrder(service, Request(), 1, 9, 30, "{}", CancellationToken.None);

        Assert.That(provider.PaintOrderTimes, Is.EqualTo(new[] { 2.0 }), "the page is at its end for each of them");
    }

    [Test]
    public void The_orders_that_are_kept_are_few_and_the_one_used_longest_ago_is_asked_again()
    {
        var provider = new FakeHtmlPageProvider
        {
            Duration = 100,
            SupportsClipSets = true,
            PaintOrder = new Dictionary<string, int> { ["a"] = 1 },
        };
        HtmlFrameService service = HtmlFrameService.For(provider);
        service.MaxPaintOrders = 3;

        foreach (double seconds in new[] { 1.0, 2.0, 3.0 })
        {
            PaintOrder(service, Request(), 1, seconds, 30, "{}", CancellationToken.None);
        }

        // 1 s is used again, so 2 s is the one that has gone unused the longest when 4 s needs the room.
        PaintOrder(service, Request(), 1, 1, 30, "{}", CancellationToken.None);
        PaintOrder(service, Request(), 1, 4, 30, "{}", CancellationToken.None);
        int asked = provider.PaintOrderQueries;
        PaintOrder(service, Request(), 1, 1, 30, "{}", CancellationToken.None);
        PaintOrder(service, Request(), 1, 3, 30, "{}", CancellationToken.None);
        PaintOrder(service, Request(), 1, 4, 30, "{}", CancellationToken.None);
        int keptAsked = provider.PaintOrderQueries;
        PaintOrder(service, Request(), 1, 2, 30, "{}", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(asked, Is.EqualTo(4));
            Assert.That(keptAsked, Is.EqualTo(4), "1 s, 3 s and 4 s are kept");
            Assert.That(provider.PaintOrderQueries, Is.EqualTo(5), "2 s was let go");
        }
    }

    [Test]
    public void A_page_that_cannot_say_how_it_paints_is_not_asked_again()
    {
        var provider = new FakeHtmlPageProvider
        {
            Duration = 10,
            SupportsClipSets = true,
            PaintOrder = null,
        };
        HtmlFrameService service = HtmlFrameService.For(provider);

        IReadOnlyDictionary<string, int>? first = PaintOrder(
            service,
            Request(),
            1,
            1,
            30,
            "{}",
            CancellationToken.None
        );
        IReadOnlyDictionary<string, int>? second = PaintOrder(
            service,
            Request(),
            1,
            2,
            30,
            "{}",
            CancellationToken.None
        );
        IReadOnlyDictionary<string, int>? otherVariables = PaintOrder(
            service,
            Request(),
            1,
            3,
            30,
            "{\"n\":2}",
            CancellationToken.None
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Is.Null);
            Assert.That(second, Is.Null);
            Assert.That(otherVariables, Is.Null);
            Assert.That(
                provider.PaintOrderQueries,
                Is.EqualTo(1),
                "it is the page that cannot say, at any time and with any variables"
            );
        }
    }

    [Test]
    public void The_order_of_another_state_of_the_file_is_asked_again()
    {
        var provider = new FakeHtmlPageProvider
        {
            Duration = 10,
            SupportsClipSets = true,
            PaintOrder = new Dictionary<string, int> { ["a"] = 1 },
        };
        HtmlFrameService service = HtmlFrameService.For(provider);

        PaintOrder(service, Request(), 1, 1, 30, "{}", CancellationToken.None);
        PaintOrder(service, Request(), 2, 1, 30, "{}", CancellationToken.None);

        Assert.That(provider.PaintOrderQueries, Is.EqualTo(2));
    }

    [Test]
    public void Frames_of_different_frame_rates_are_kept_by_the_time_they_show()
    {
        var provider = new FakeHtmlPageProvider { Duration = 10 };
        HtmlFrameService service = HtmlFrameService.For(provider);

        // Frame 15 of 30 fps is 0.5 s, and frame 15 of 60 fps is 0.25 s: the number alone does not name a frame.
        Counter<HtmlFrame> half = service.GetFrame(Request(), 1, 0.5, 30, "{}", CancellationToken.None);
        Counter<HtmlFrame> quarter = service.GetFrame(Request(), 1, 0.25, 60, "{}", CancellationToken.None);
        // Frame 30 of 60 fps is 0.5 s as well, which is already drawn.
        Counter<HtmlFrame> halfAgain = service.GetFrame(Request(), 1, 0.5, 60, "{}", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.Renders.Select(r => r.Seconds), Is.EqualTo(new[] { 0.5, 0.25 }).Within(1e-9));
            Assert.That(quarter.Value, Is.Not.SameAs(half.Value));
            Assert.That(halfAgain.Value, Is.SameAs(half.Value));
        }

        half.Release();
        quarter.Release();
        halfAgain.Release();
    }

    [Test]
    public void The_length_a_page_gave_for_one_set_of_variables_does_not_cut_the_frames_of_another()
    {
        var provider = new FakeHtmlPageProvider { Duration = 1 };
        HtmlFrameService service = HtmlFrameService.For(provider);

        // The page opens with the first set of variables and says it is one second long.
        Frame(service, 0.5, "{\"n\":1}").Release();
        // A page can take its length from a variable, so for another set it is not known, and the time asked for is given.
        Frame(service, 3, "{\"n\":5}").Release();
        // The first set is still held to the length the page gave for it.
        Frame(service, 9, "{\"n\":1}").Release();

        Assert.That(provider.Renders.Select(r => r.Seconds), Is.EqualTo(new[] { 0.5, 3, 1 }).Within(1e-9));
    }

    [Test]
    public void The_page_is_asked_for_a_frame_at_the_time_of_its_frame_number()
    {
        var provider = new FakeHtmlPageProvider { Duration = 10 };
        HtmlFrameService service = HtmlFrameService.For(provider);

        // 0.1 s at 30 fps is frame 3; 3 / 30 is not exactly the 0.1 that was asked for, and the page is given the former.
        Frame(service, 0.1).Release();
        Frame(service, 1.0).Release();

        Assert.That(provider.Renders.Select(r => r.Seconds), Is.EqualTo(new[] { 3 / 30.0, 30 / 30.0 }).Within(1e-9));
    }

    [Test]
    public void A_time_past_the_end_of_the_page_shows_its_last_frame()
    {
        var provider = new FakeHtmlPageProvider { Duration = 1 };
        HtmlFrameService service = HtmlFrameService.For(provider);

        Counter<HtmlFrame> late = Frame(service, 5);
        Counter<HtmlFrame> later = Frame(service, 9);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.RenderCount, Is.EqualTo(1));
            Assert.That(provider.Renders[0].Seconds, Is.EqualTo(1.0).Within(1e-9));
            Assert.That(later.Value, Is.SameAs(late.Value));
        }

        late.Release();
        later.Release();
    }

    [Test]
    public void A_page_that_gives_no_length_is_not_held_to_one()
    {
        var provider = new FakeHtmlPageProvider { Duration = null };
        HtmlFrameService service = HtmlFrameService.For(provider);

        Frame(service, 40).Release();

        Assert.That(provider.Renders[0].Seconds, Is.EqualTo(40.0).Within(1e-9));
    }

    // A page can take its length from a variable (#5805): it reads the variables while it loads, and loads again for new values, so its length
    // is the one that those values give. The fake page says 3 for Three, 8 for Eight and 20 for any other values.
    private const string Three = "{\"seconds\":3}";
    private const string Eight = "{\"seconds\":8}";

    private static double? LengthOf(string? variables) =>
        variables switch
        {
            Three => 3,
            Eight => 8,
            _ => 20,
        };

    [Test]
    public void A_page_that_takes_its_length_from_a_variable_says_it_again_when_new_values_load_it()
    {
        var provider = new FakeHtmlPageProvider { DurationOf = LengthOf };
        HtmlFrameService service = HtmlFrameService.For(provider);

        Frame(service, 0, Three).Release();
        bool threeKnown = service.TryGetKnownDuration("folder", "index.html", Three, out double three);
        bool eightBefore = service.TryGetKnownDuration("folder", "index.html", Eight, out _);
        Frame(service, 0, Eight).Release();
        bool eightKnown = service.TryGetKnownDuration("folder", "index.html", Eight, out double eight);
        bool threeStill = service.TryGetKnownDuration("folder", "index.html", Three, out double threeAgain);
        bool latest = service.TryGetKnownDuration("folder", "index.html", out double latestSeconds);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(threeKnown, Is.True);
            Assert.That(three, Is.EqualTo(3));
            Assert.That(
                eightBefore,
                Is.False,
                "The length for other values is not known until the page has been drawn with them."
            );
            Assert.That(eightKnown, Is.True);
            Assert.That(eight, Is.EqualTo(8));
            Assert.That(threeStill, Is.True);
            Assert.That(threeAgain, Is.EqualTo(3), "The first values have the length that the page gave for them.");
            Assert.That(latest, Is.True);
            Assert.That(latestSeconds, Is.EqualTo(8), "Of the file, the last that a page gave.");
            Assert.That(provider.Opened, Has.Count.EqualTo(1), "One page, which loaded again.");
            Assert.That(service.TryGetKnownDuration("folder", "index.html", "{\"seconds\":5}", out _), Is.False);
            Assert.That(service.TryGetKnownDuration("folder", "other.html", Three, out _), Is.False);
        }
    }

    [Test]
    public void The_frames_of_each_set_of_values_are_held_to_the_end_of_the_page_for_those_values()
    {
        var provider = new FakeHtmlPageProvider { DurationOf = LengthOf };
        HtmlFrameService service = HtmlFrameService.For(provider);

        Frame(service, 0.5, Three).Release();
        // The page says 8 once it has loaded for these values; until then the time that was asked for is the time that it is drawn at.
        Frame(service, 6, Eight).Release();
        // Now the length for them is known, and a time past it is the end of the page.
        Frame(service, 20, Eight).Release();
        Frame(service, 20, Three).Release();

        Assert.That(provider.Renders.Select(r => r.Seconds), Is.EqualTo(new[] { 0.5, 6, 8, 3 }).Within(1e-9));
    }

    [Test]
    public void A_question_about_the_clips_with_new_values_learns_the_length_for_them()
    {
        var provider = new FakeHtmlPageProvider
        {
            DurationOf = LengthOf,
            SupportsClipSets = true,
            PaintOrder = new Dictionary<string, int> { ["a"] = 1 },
        };
        HtmlFrameService service = HtmlFrameService.For(provider);
        Frame(service, 0, Three).Release();

        service.GetClips(Request(), 1, 0, 30, Eight, includeStyles: false, CancellationToken.None);
        bool known = service.TryGetKnownDuration("folder", "index.html", Eight, out double seconds);
        // And a time past the end is held to it, for the question as for the frame.
        service.GetClips(Request(), 1, 20, 30, Eight, includeStyles: false, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(known, Is.True);
            Assert.That(seconds, Is.EqualTo(8));
            Assert.That(provider.ClipQueries.Select(q => q.Seconds), Is.EqualTo(new[] { 0.0, 8 }).Within(1e-9));
        }
    }

    [Test]
    public void A_question_about_the_clips_is_held_to_the_end_of_the_page_for_its_values_as_a_frame_is()
    {
        var provider = new FakeHtmlPageProvider
        {
            DurationOf = LengthOf,
            SupportsClipSets = true,
            PaintOrder = new Dictionary<string, int> { ["a"] = 1 },
        };
        HtmlFrameService service = HtmlFrameService.For(provider);

        // The tab loaded the first values (3 s) and then the second (8 s), and holds the second now.
        Frame(service, 0, Three).Release();
        Frame(service, 0, Eight).Release();

        // The question about the first values, past their end, is the question at 3 s, as the frame is the frame at 3 s: the order and the styles
        // that the clips are grouped and drawn by are those of the time that the frame is drawn at.
        service.GetClips(Request(), 1, 20, 30, Three, includeStyles: false, CancellationToken.None);
        Frame(service, 20, Three).Release();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.ClipQueries.Select(q => q.Seconds), Is.EqualTo(new[] { 3.0 }).Within(1e-9));
            Assert.That(provider.Renders.Select(r => r.Seconds).Last(), Is.EqualTo(3.0).Within(1e-9));
        }
    }

    [Test]
    public void A_question_that_a_tab_of_another_scale_answers_is_held_to_the_end_of_the_page_by_the_length_that_tab_gave()
    {
        var provider = new FakeHtmlPageProvider
        {
            DurationOf = LengthOf,
            SupportsClipSets = true,
            PaintOrder = new Dictionary<string, int> { ["a"] = 1 },
        };
        HtmlFrameService service = HtmlFrameService.For(provider);

        // The page is open at twice the density, and said 3 s for these values there.
        Frame(service, 0, Three, Request(scale: 2f)).Release();

        // A clip at the ordinary density asks about its clips at 20 s: no tab of its own is open, and the one that is answers it, as it
        // answers it without a page of its own to open. The length that tab gave is the page's, at any density, and the frame that the clip
        // asks for next is held to it as well.
        service.GetClips(Request(scale: 1f), 1, 20, 30, Three, includeStyles: false, CancellationToken.None);
        Frame(service, 20, Three, Request(scale: 1f)).Release();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.ClipQueries.Select(q => q.Seconds), Is.EqualTo(new[] { 3.0 }).Within(1e-9));
            Assert.That(provider.Renders.Select(r => r.Seconds).Last(), Is.EqualTo(3.0).Within(1e-9));
            Assert.That(
                provider.Opened,
                Has.Count.EqualTo(2),
                "The question opened no page; the frame at the other density did."
            );
        }
    }

    [Test]
    public void An_answer_that_is_kept_for_the_end_of_the_page_is_found_for_a_later_time_without_opening_the_page()
    {
        var provider = new FakeHtmlPageProvider
        {
            DurationOf = LengthOf,
            SupportsClipSets = true,
            PaintOrder = new Dictionary<string, int> { ["a"] = 1 },
        };
        HtmlFrameService service = HtmlFrameService.For(provider);
        service.MaxOpenPages = 1;

        // The first question is at the end of the page, which the page says when it is opened, and it is kept for that time.
        service.GetClips(Request(), 1, 20, 30, Three, includeStyles: false, CancellationToken.None);
        // Another page takes the only place, and the first is closed.
        Frame(service, 0, "{}", new HtmlPageRequest("folder", "other.html", 8, 8)).Release();
        int opened = provider.Opened.Count;

        // A later time past the end is the same answer, and it is found where it was kept: the page is not opened to look.
        service.GetClips(Request(), 1, 25, 30, Three, includeStyles: false, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                provider.Opened,
                Has.Count.EqualTo(opened),
                "The page that was closed was not opened for an answer that is kept."
            );
            Assert.That(provider.ClipQueries.Select(q => q.Seconds), Is.EqualTo(new[] { 3.0 }).Within(1e-9));
        }
    }

    [Test]
    public void A_length_that_the_limit_let_go_of_comes_back_with_the_frame_that_is_kept()
    {
        var provider = new FakeHtmlPageProvider { DurationOf = LengthOf };
        HtmlFrameService service = HtmlFrameService.For(provider);
        service.MaxDurations = 2;

        // A clip that does not move is drawn once, and its frame is kept.
        Frame(service, 0.5, Three).Release();
        // A clip whose values animate fills the limit, and every length goes, the first clip's too.
        Frame(service, 0, "{\"n\":1}").Release();
        Frame(service, 0, "{\"n\":2}").Release();
        bool goneBefore = service.TryGetKnownDuration("folder", "index.html", Three, out _);
        int drawn = provider.RenderCount;

        // The page is not asked for the first clip's frame again, which is served from the cache, and the length is there again all the same.
        Frame(service, 0.5, Three).Release();
        bool back = service.TryGetKnownDuration("folder", "index.html", Three, out double seconds);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(goneBefore, Is.False, "The limit let it go.");
            Assert.That(provider.RenderCount, Is.EqualTo(drawn), "The frame was served from the cache.");
            Assert.That(back, Is.True);
            Assert.That(seconds, Is.EqualTo(3));
        }
    }

    [Test]
    public void A_frame_over_a_backdrop_with_new_values_learns_the_length_for_them()
    {
        var provider = new FakeHtmlPageProvider
        {
            DurationOf = LengthOf,
            SupportsClipSets = true,
            SupportsBackdrop = true,
        };
        HtmlFrameService service = HtmlFrameService.For(provider);
        Frame(service, 0, Three).Release();
        using var backdrop = new Bitmap(8, 8, BitmapColorType.Bgra8888, BitmapAlphaType.Premul, BitmapColorSpace.Srgb);

        service
            .GetFrameOver(Request(), 1, 0, 30, Eight, HtmlClipSet.ForClip("a"), backdrop, CancellationToken.None)
            .Release();
        bool known = service.TryGetKnownDuration("folder", "index.html", Eight, out double seconds);
        service
            .GetFrameOver(Request(), 1, 20, 30, Eight, HtmlClipSet.ForClip("a"), backdrop, CancellationToken.None)
            .Release();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(known, Is.True);
            Assert.That(seconds, Is.EqualTo(8));
            Assert.That(provider.RenderedOver.Select(r => r.Seconds), Is.EqualTo(new[] { 0.0, 8 }).Within(1e-9));
        }
    }

    [Test]
    public void The_length_that_a_page_is_asked_for_is_the_one_for_the_values_of_the_request()
    {
        var provider = new FakeHtmlPageProvider { DurationOf = LengthOf };
        HtmlFrameService service = HtmlFrameService.For(provider);
        HtmlPageRequest three = Request() with { VariablesJson = Three };
        HtmlPageRequest eight = Request() with { VariablesJson = Eight };

        double? opened = service.GetDuration(three, 1, CancellationToken.None);
        double? notDrawnWithThese = service.GetDuration(eight, 1, CancellationToken.None);
        Frame(service, 0, Eight).Release();
        double? drawnWithThese = service.GetDuration(eight, 1, CancellationToken.None);
        double? firstAgain = service.GetDuration(three, 1, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(opened, Is.EqualTo(3));
            Assert.That(notDrawnWithThese, Is.Null, "The page is open, and has not been drawn with these values.");
            Assert.That(drawnWithThese, Is.EqualTo(8));
            Assert.That(firstAgain, Is.EqualTo(3));
            Assert.That(provider.Opened, Has.Count.EqualTo(1));
        }
    }

    [Test]
    public void The_lengths_that_are_kept_are_let_go_of_when_there_would_be_too_many()
    {
        var provider = new FakeHtmlPageProvider { DurationOf = static _ => 5 };
        HtmlFrameService service = HtmlFrameService.For(provider);
        service.MaxDurations = 3;

        // A clip whose values animate has a set for each of its frames.
        for (int n = 1; n <= 5; n++)
        {
            Frame(service, 0, "{\"n\":" + n + "}").Release();
        }

        // The first three filled it, the fourth let them go, and the last two are kept.
        bool[] known =
        [
            .. Enumerable
                .Range(1, 5)
                .Select(n => service.TryGetKnownDuration("folder", "index.html", "{\"n\":" + n + "}", out _)),
        ];

        Assert.That(known, Is.EqualTo(new[] { false, false, false, true, true }));
    }

    [Test]
    public void The_length_of_a_page_is_known_once_it_has_been_opened()
    {
        var provider = new FakeHtmlPageProvider { Duration = 3.5 };
        HtmlFrameService service = HtmlFrameService.For(provider);

        Assert.That(service.TryGetKnownDuration("folder", "index.html", out _), Is.False);
        Frame(service, 0).Release();
        bool known = service.TryGetKnownDuration("folder", "index.html", out double seconds);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(known, Is.True);
            Assert.That(seconds, Is.EqualTo(3.5));
            Assert.That(service.TryGetKnownDuration("folder", "other.html", out _), Is.False);
        }
    }

    [Test]
    public void The_variables_are_part_of_what_a_frame_is()
    {
        var provider = new FakeHtmlPageProvider();
        HtmlFrameService service = HtmlFrameService.For(provider);

        Frame(service, 0, "{\"a\":1}").Release();
        Frame(service, 0, "{\"a\":2}").Release();
        Frame(service, 0, "{\"a\":1}").Release();

        Assert.That(provider.Renders.Select(r => r.Variables), Is.EqualTo(new[] { "{\"a\":1}", "{\"a\":2}" }));
    }

    [Test]
    public void The_page_opens_with_the_variables_of_the_first_frame()
    {
        var provider = new FakeHtmlPageProvider();
        HtmlFrameService service = HtmlFrameService.For(provider);

        Frame(service, 0, "{\"title\":\"x\"}").Release();

        Assert.That(provider.Opened[0].VariablesJson, Is.EqualTo("{\"title\":\"x\"}"));
    }

    [Test]
    public void A_changed_file_is_not_shown_from_the_frames_of_the_old_one()
    {
        var provider = new FakeHtmlPageProvider();
        HtmlFrameService service = HtmlFrameService.For(provider);

        Frame(service, 0, revision: 1).Release();
        Frame(service, 0, revision: 2).Release();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.RenderCount, Is.EqualTo(2));
            Assert.That(provider.Opened, Has.Count.EqualTo(2));
        }
    }

    [Test]
    public void A_failed_drawing_drops_the_page_and_the_next_frame_opens_it_again()
    {
        int attempts = 0;
        var provider = new FakeHtmlPageProvider
        {
            RenderFailure = (_, _) => ++attempts == 2 ? new HtmlPageException("The worker stopped.") : null,
        };
        HtmlFrameService service = HtmlFrameService.For(provider);

        Frame(service, 0).Release();
        HtmlPageException? failure = Assert.Throws<HtmlPageException>(() => Frame(service, 1));
        int openPagesAfterFailure = service.OpenPageCount;
        Counter<HtmlFrame> recovered = Frame(service, 2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure!.Message, Is.EqualTo("The worker stopped."));
            Assert.That(openPagesAfterFailure, Is.Zero);
            Assert.That(provider.DisposedPages, Is.EqualTo(1));
            Assert.That(provider.Opened, Has.Count.EqualTo(2));
            Assert.That(recovered.Value.IsDisposed, Is.False);
        }

        recovered.Release();
    }

    [Test]
    public void A_failure_that_is_not_the_providers_own_is_reported_as_one()
    {
        var provider = new FakeHtmlPageProvider { RenderFailure = (_, _) => new IOException("pipe broken") };
        HtmlFrameService service = HtmlFrameService.For(provider);

        HtmlPageException? failure = Assert.Throws<HtmlPageException>(() => Frame(service, 0));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure!.Failure, Is.EqualTo(HtmlPageFailure.Failed));
            Assert.That(failure.InnerException, Is.TypeOf<IOException>());
            Assert.That(service.OpenPageCount, Is.Zero);
        }
    }

    [Test]
    public void A_page_that_cannot_be_opened_is_not_asked_for_again_at_once()
    {
        var provider = new FakeHtmlPageProvider
        {
            OpenFailure = _ => new HtmlPageException("The page did not load.", HtmlPageFailure.Failed),
        };
        HtmlFrameService service = HtmlFrameService.For(provider);

        HtmlPageException? first = Assert.Throws<HtmlPageException>(() => Frame(service, 0));
        HtmlPageException? second = Assert.Throws<HtmlPageException>(() => Frame(service, 1));
        int openedWhileWaiting = provider.Opened.Count;

        service.OpenRetryDelay = TimeSpan.Zero;
        provider.OpenFailure = null;
        Counter<HtmlFrame> opened = Frame(service, 2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first!.Failure, Is.EqualTo(HtmlPageFailure.Failed));
            Assert.That(second!.Message, Is.EqualTo("The page did not load."));
            Assert.That(openedWhileWaiting, Is.EqualTo(1));
            Assert.That(provider.Opened, Has.Count.EqualTo(2));
        }

        opened.Release();
    }

    [TestCase(
        HtmlPageFailure.RendererMissing,
        TestName = "A_browser_that_is_not_installed_is_asked_again_by_the_next_frame"
    )]
    [TestCase(
        HtmlPageFailure.RendererInstalling,
        TestName = "A_browser_that_is_being_downloaded_is_asked_again_by_the_next_frame"
    )]
    public void A_browser_that_is_not_there_yet_is_asked_again_by_the_next_frame(HtmlPageFailure kind)
    {
        var provider = new FakeHtmlPageProvider { OpenFailure = _ => new HtmlPageException("No browser.", kind) };
        HtmlFrameService service = HtmlFrameService.For(provider);

        HtmlPageException? first = Assert.Throws<HtmlPageException>(() => Frame(service, 0));
        HtmlPageException? second = Assert.Throws<HtmlPageException>(() => Frame(service, 1));
        // The browser is installed between two frames.
        provider.OpenFailure = null;
        Counter<HtmlFrame> installed = Frame(service, 2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first!.Failure, Is.EqualTo(kind));
            Assert.That(second!.Failure, Is.EqualTo(kind));
            Assert.That(provider.Opened, Has.Count.EqualTo(3));
            Assert.That(installed.Value.IsDisposed, Is.False);
        }

        installed.Release();
    }

    [Test]
    public void The_frames_kept_stay_within_the_budget_and_a_held_frame_outlives_its_place_in_it()
    {
        var provider = new FakeHtmlPageProvider { Duration = 10 };
        HtmlFrameService service = HtmlFrameService.For(provider);
        service.FrameBudgetBytes = 8 * 8 * 4 * 2;

        Counter<HtmlFrame> held = Frame(service, 0);
        Frame(service, 1).Release();
        Frame(service, 2).Release();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(service.CachedFrameCount, Is.EqualTo(2));
            Assert.That(held.Value.IsDisposed, Is.False, "Somebody still draws the frame.");
        }

        // The oldest frame left the cache, so it is drawn again.
        Frame(service, 0).Release();
        Assert.That(provider.RenderCount, Is.EqualTo(4));

        // The cache let go of it when it left, so the last holder lets the picture go.
        Bitmap bitmap = held.Value.Bitmap!;
        held.Release();
        Assert.That(bitmap.IsDisposed, Is.True);
    }

    [Test]
    public void The_page_used_longest_ago_closes_when_there_are_too_many()
    {
        var provider = new FakeHtmlPageProvider();
        HtmlFrameService service = HtmlFrameService.For(provider);
        service.MaxOpenPages = 2;

        Frame(service, 0, request: Request(width: 8)).Release();
        Frame(service, 0, request: Request(width: 9)).Release();
        Frame(service, 0, request: Request(width: 10)).Release();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(service.OpenPageCount, Is.EqualTo(2));
            Assert.That(provider.DisposedPages, Is.EqualTo(1));
        }
    }

    [Test]
    public void Clips_that_ask_for_one_page_together_open_it_once()
    {
        var provider = new FakeHtmlPageProvider { Duration = 10 };
        HtmlFrameService service = HtmlFrameService.For(provider);

        Parallel.For(0, 16, i => Frame(service, i % 4).Release());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.Opened, Has.Count.EqualTo(1));
            Assert.That(provider.RenderCount, Is.EqualTo(4));
        }
    }

    [Test]
    public void A_frame_that_waits_for_a_page_that_is_closed_meanwhile_opens_it_again_instead_of_failing()
    {
        var provider = new FakeHtmlPageProvider
        {
            Duration = 100,
            Draw = (request, seconds, _) =>
            {
                Thread.Sleep(2);
                return new Bitmap(
                    request.Width,
                    request.Height,
                    BitmapColorType.Bgra8888,
                    BitmapAlphaType.Premul,
                    BitmapColorSpace.Srgb
                );
            },
        };
        HtmlFrameService service = HtmlFrameService.For(provider);
        using var stop = new CancellationTokenSource();
        Task closer = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                service.Clear();
                Thread.Sleep(1);
            }
        });

        try
        {
            Parallel.For(0, 120, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i =>
                Frame(service, 1 + (i % 40)).Release()
            );
        }
        finally
        {
            stop.Cancel();
            closer.Wait();
        }

        Assert.That(provider.RenderCount, Is.GreaterThan(0));
    }

    [Test]
    public void Closing_the_service_closes_the_pages_and_lets_go_of_the_frames()
    {
        var provider = new FakeHtmlPageProvider();
        HtmlFrameService service = HtmlFrameService.For(provider);
        Counter<HtmlFrame> held = Frame(service, 0);

        service.Clear();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(service.OpenPageCount, Is.Zero);
            Assert.That(service.CachedFrameCount, Is.Zero);
            Assert.That(provider.DisposedPages, Is.EqualTo(1));
            Assert.That(held.Value.IsDisposed, Is.False);
        }

        held.Release();
    }

    private static IReadOnlyDictionary<string, HtmlClipPaintInfo>? Clips(
        HtmlFrameService service,
        HtmlPageRequest request,
        long revision,
        double seconds,
        string variablesJson,
        bool includeStyles = false
    ) => service.GetClips(request, revision, seconds, 30, variablesJson, includeStyles, CancellationToken.None);

    // The ranks of the clips, as the planner reads them, from what the page says of them.
    private static IReadOnlyDictionary<string, int>? PaintOrder(
        HtmlFrameService service,
        HtmlPageRequest request,
        long revision,
        double seconds,
        double frameRate,
        string variablesJson,
        CancellationToken cancellationToken
    )
    {
        IReadOnlyDictionary<string, HtmlClipPaintInfo>? clips = service.GetClips(
            request,
            revision,
            seconds,
            frameRate,
            variablesJson,
            includeStyles: false,
            cancellationToken
        );
        return clips?.ToDictionary(
            static pair => pair.Key,
            static pair => pair.Value.PaintOrder,
            StringComparer.Ordinal
        );
    }
}
