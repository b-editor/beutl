using Beutl.Media;
using Beutl.Media.Html;
using Beutl.Media.Source;

namespace Beutl.UnitTests.Engine.Html;

[TestFixture]
public sealed class HtmlFrameServiceTests
{
    private static HtmlPageRequest Request(int width = 8, int height = 8, float scale = 1f)
        => new("folder", "index.html", width, height, scale);

    private static Counter<HtmlFrame> Frame(
        HtmlFrameService service, double seconds, string variables = "{}", HtmlPageRequest? request = null, long revision = 1)
        => service.GetFrame(request ?? Request(), revision, seconds, 30, variables, CancellationToken.None);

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
        Counter<HtmlFrame> a = service.GetFrame(Request(), 1, 1, 30, "{}", HtmlClipSet.ForClip("a"), CancellationToken.None);
        Counter<HtmlFrame> together = service.GetFrame(Request(), 1, 1, 30, "{}", both, CancellationToken.None);
        // The same parts, made another way, are the same frame.
        Counter<HtmlFrame> togetherAgain = service.GetFrame(Request(), 1, 1, 30, "{}", HtmlClipSet.Create(false, ["b", "a"]), CancellationToken.None);
        // A clip id of one part is a set of one part.
        Counter<HtmlFrame> byIdentifier = service.GetFrame(Request(), 1, 1, 30, "{}", "a", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.Opened, Has.Count.EqualTo(1));
            Assert.That(provider.RenderedParts.Select(r => r.Parts?.ToString()), Is.EqualTo(new[] { null, "a", "a+b" }));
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
    public void The_order_of_a_page_is_asked_once_and_kept_for_every_scale_it_is_drawn_at()
    {
        var provider = new FakeHtmlPageProvider
        {
            Duration = 10,
            SupportsClipSets = true,
            PaintOrder = new Dictionary<string, int> { ["a"] = 1, ["b"] = 2 },
        };
        HtmlFrameService service = HtmlFrameService.For(provider);
        string[] ids = ["a", "b"];

        IReadOnlyDictionary<string, int>? first = service.GetPaintOrder(Request(), 1, 0.5, 30, "{}", ids, CancellationToken.None);
        // Another time, and another scale: the page that answers is the one that is open, and what it said is kept.
        IReadOnlyDictionary<string, int>? later = service.GetPaintOrder(Request(scale: 2f), 1, 3, 30, "{}", ids, CancellationToken.None);
        // The order is of the page as the variables make it, and the next set of them is another question.
        IReadOnlyDictionary<string, int>? other = service.GetPaintOrder(Request(), 1, 3, 30, "{\"n\":2}", ids, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Is.EqualTo(new Dictionary<string, int> { ["a"] = 1, ["b"] = 2 }));
            Assert.That(later, Is.SameAs(first));
            Assert.That(other, Is.Not.Null);
            Assert.That(provider.PaintOrderQueries, Is.EqualTo(2));
            Assert.That(provider.Opened, Has.Count.EqualTo(1), "a page of the file was open already, whatever its scale");
        }
    }

    [Test]
    public void A_clip_the_answer_lacks_is_asked_for_again_at_another_time_and_not_at_the_same_one()
    {
        var provider = new FakeHtmlPageProvider { Duration = 10, SupportsClipSets = true, PaintOrder = new Dictionary<string, int> { ["a"] = 1 } };
        HtmlFrameService service = HtmlFrameService.For(provider);

        service.GetPaintOrder(Request(), 1, 1, 30, "{}", ["a", "b"], CancellationToken.None);
        // The page did not paint b at that time, so asking again at the same time says the same.
        service.GetPaintOrder(Request(), 1, 1, 30, "{}", ["a", "b"], CancellationToken.None);
        // At another time it may.
        provider.PaintOrder = new Dictionary<string, int> { ["a"] = 1, ["b"] = 2 };
        IReadOnlyDictionary<string, int>? later = service.GetPaintOrder(Request(), 1, 2, 30, "{}", ["a", "b"], CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.PaintOrderQueries, Is.EqualTo(2));
            Assert.That(later!.ContainsKey("b"), Is.True);
        }
    }

    [Test]
    public void A_page_that_cannot_say_how_it_paints_is_not_asked_again()
    {
        var provider = new FakeHtmlPageProvider { Duration = 10, SupportsClipSets = true, PaintOrder = null };
        HtmlFrameService service = HtmlFrameService.For(provider);

        IReadOnlyDictionary<string, int>? first = service.GetPaintOrder(Request(), 1, 1, 30, "{}", ["a"], CancellationToken.None);
        IReadOnlyDictionary<string, int>? second = service.GetPaintOrder(Request(), 1, 2, 30, "{}", ["a", "b"], CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Is.Null);
            Assert.That(second, Is.Null);
            Assert.That(provider.PaintOrderQueries, Is.EqualTo(1));
        }
    }

    [Test]
    public void The_order_of_another_state_of_the_file_is_asked_again()
    {
        var provider = new FakeHtmlPageProvider { Duration = 10, SupportsClipSets = true, PaintOrder = new Dictionary<string, int> { ["a"] = 1 } };
        HtmlFrameService service = HtmlFrameService.For(provider);

        service.GetPaintOrder(Request(), 1, 1, 30, "{}", ["a"], CancellationToken.None);
        service.GetPaintOrder(Request(), 2, 1, 30, "{}", ["a"], CancellationToken.None);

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

    [Test]
    public void A_browser_that_is_not_installed_is_asked_again_by_the_next_frame()
    {
        var provider = new FakeHtmlPageProvider
        {
            OpenFailure = _ => new HtmlPageException("No browser.", HtmlPageFailure.RendererMissing),
        };
        HtmlFrameService service = HtmlFrameService.For(provider);

        HtmlPageException? first = Assert.Throws<HtmlPageException>(() => Frame(service, 0));
        HtmlPageException? second = Assert.Throws<HtmlPageException>(() => Frame(service, 1));
        // The person installs it between two frames.
        provider.OpenFailure = null;
        Counter<HtmlFrame> installed = Frame(service, 2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first!.Failure, Is.EqualTo(HtmlPageFailure.RendererMissing));
            Assert.That(second!.Failure, Is.EqualTo(HtmlPageFailure.RendererMissing));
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
                return new Bitmap(request.Width, request.Height, BitmapColorType.Bgra8888, BitmapAlphaType.Premul, BitmapColorSpace.Srgb);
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
            Parallel.For(0, 120, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i => Frame(service, 1 + (i % 40)).Release());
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
}
