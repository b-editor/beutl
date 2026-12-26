using Beutl.Media;
using Beutl.Media.Html;
using Beutl.Media.Pixel;

namespace Beutl.Html.Tests;

/// <summary>The engine's browser, backed by the worker: what it opens, what it draws, and what it does without CEF.</summary>
[TestFixture]
[NonParallelizable]
public sealed class CefHtmlPageProviderTests
{
    private HtmlWorkerProcess? _process;
    private string? _scratch;

    [TearDown]
    public void StopWorker()
    {
        _process?.Dispose();
        if (_scratch is not null && Directory.Exists(_scratch))
        {
            Directory.Delete(_scratch, recursive: true);
        }

        _scratch = null;
    }

    private string WritePage(string html)
    {
        _scratch ??= Path.Combine(Path.GetTempPath(), "beutl-html-provider-" + Guid.NewGuid().ToString("N"));
        string folder = Path.Combine(_scratch, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "index.html"), html);
        return folder;
    }

    private CefHtmlPageProvider CreateProvider(Func<string?> root, ICefInstallPolicy? policy = null)
    {
        _process = new HtmlWorkerProcess(root, AppContext.BaseDirectory);
        return new CefHtmlPageProvider(policy, new HtmlWorkerClient(_process));
    }

    private static HtmlPageRequest Request(string page, int width = 400, int height = 200, float scale = 1f) =>
        new(CefTestEnvironment.PageFolder(page), "index.html", width, height, scale);

    [Test]
    public void A_page_file_that_is_not_there_is_reported_without_starting_a_worker()
    {
        CefHtmlPageProvider provider = CreateProvider(() => null);

        HtmlPageException? failure = Assert.Throws<HtmlPageException>(() =>
            provider.Open(
                new HtmlPageRequest(
                    Path.GetTempPath(),
                    "beutl-missing-" + Guid.NewGuid().ToString("N") + ".html",
                    8,
                    8
                ),
                CancellationToken.None
            )
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure!.Failure, Is.EqualTo(HtmlPageFailure.PageMissing));
            Assert.That(_process!.IsRunning, Is.False);
        }
    }

    [Test]
    public void Without_CEF_the_browser_is_reported_as_missing_and_the_policy_is_asked_once()
    {
        int asked = 0;
        CefHtmlPageProvider provider = CreateProvider(
            () => null,
            new DelegatePolicy(
                (CancellationToken _, out string? failure) =>
                {
                    asked++;
                    failure = "Not installed, and the person said no.";
                    return false;
                }
            )
        );

        HtmlPageException? failure = Assert.Throws<HtmlPageException>(() =>
            provider.Open(Request("seek-box"), CancellationToken.None)
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure!.Failure, Is.EqualTo(HtmlPageFailure.RendererMissing));
            Assert.That(failure.Message, Is.EqualTo("Not installed, and the person said no."));
            Assert.That(asked, Is.EqualTo(1));
        }
    }

    // A browser that is being downloaded is not one that cannot be had: the engine reports the first as waiting and the second as a failure.
    [TestCase(
        true,
        HtmlPageFailure.RendererInstalling,
        TestName = "A_policy_that_is_downloading_CEF_makes_the_page_fail_as_installing"
    )]
    [TestCase(
        false,
        HtmlPageFailure.RendererMissing,
        TestName = "A_policy_that_cannot_install_CEF_makes_the_page_fail_as_missing"
    )]
    public void A_page_fails_as_installing_only_when_the_policy_says_that_CEF_is_being_downloaded(
        bool installing,
        HtmlPageFailure expected
    )
    {
        var policy = new ResultPolicy(new CefInstallResult(false, "The reason.", installing));
        CefHtmlPageProvider provider = CreateProvider(() => null, policy);

        HtmlPageException? failure = Assert.Throws<HtmlPageException>(() =>
            provider.Open(Request("seek-box"), CancellationToken.None)
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure!.Failure, Is.EqualTo(expected));
            Assert.That(failure.Message, Is.EqualTo("The reason."));
            Assert.That(policy.Asked, Is.EqualTo(1));
        }
    }

    [Test]
    public void A_worker_that_did_not_start_in_time_is_a_failed_open_and_not_a_cancellation()
    {
        CefHtmlPageProvider provider = CreateProvider(() => null);
        // The same OperationCanceledException as a start-up deadline throws, from the same place and with the caller's token
        // still live, which a worker that was shut down while the page waited for it throws at once.
        _process!.Dispose();

        HtmlPageException? failure = Assert.Throws<HtmlPageException>(() =>
            provider.Open(Request("seek-box"), CancellationToken.None)
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure!.Failure, Is.EqualTo(HtmlPageFailure.Failed));
            Assert.That(failure.InnerException, Is.InstanceOf<OperationCanceledException>());
            Assert.That(failure.Message, Does.Contain("did not start in time"));
        }
    }

    [Test]
    public void A_cancellation_by_the_caller_stays_a_cancellation()
    {
        CefHtmlPageProvider provider = CreateProvider(() => null);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.Catch<OperationCanceledException>(() => provider.Open(Request("seek-box"), cancellation.Token));
    }

    [Test]
    public void Without_a_policy_the_browser_is_reported_as_missing_too()
    {
        CefHtmlPageProvider provider = CreateProvider(() => null);

        HtmlPageException? failure = Assert.Throws<HtmlPageException>(() =>
            provider.Open(Request("seek-box"), CancellationToken.None)
        );

        Assert.That(failure!.Failure, Is.EqualTo(HtmlPageFailure.RendererMissing));
    }

    [Test]
    public void A_policy_that_cannot_install_is_not_asked_again_by_the_same_open()
    {
        int asked = 0;
        // It says it installed, but CEF is still not there: the page is not opened in a loop.
        CefHtmlPageProvider provider = CreateProvider(
            () => null,
            new DelegatePolicy(
                (CancellationToken _, out string? failure) =>
                {
                    asked++;
                    failure = null;
                    return true;
                }
            )
        );

        HtmlPageException? failure = Assert.Throws<HtmlPageException>(() =>
            provider.Open(Request("seek-box"), CancellationToken.None)
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure!.Failure, Is.EqualTo(HtmlPageFailure.RendererMissing));
            Assert.That(asked, Is.EqualTo(1));
        }
    }

    [Test]
    public void A_policy_that_installs_lets_the_same_open_go_on_and_draw_the_page()
    {
        CefTestEnvironment.RequireRenderer();
        bool installed = false;
        CefHtmlPageProvider provider = CreateProvider(
            () => installed ? CefTestEnvironment.Root : null,
            new DelegatePolicy(
                (CancellationToken _, out string? failure) =>
                {
                    installed = true;
                    failure = null;
                    return true;
                }
            )
        );

        using IHtmlPage page = provider.Open(Request("seek-box"), CancellationToken.None);
        using Bitmap frame = page.Render(0.5, null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(installed, Is.True);
            Assert.That(page.HasFrameContract, Is.True);
            Assert.That(page.Duration, Is.EqualTo(2.0));
            Assert.That(frame.Width, Is.EqualTo(400));
            Assert.That(frame.Height, Is.EqualTo(200));
        }
    }

    [Test]
    public void A_page_is_drawn_as_premultiplied_srgb_pixels_that_are_transparent_where_nothing_is_drawn()
    {
        CefTestEnvironment.RequireRenderer();
        CefHtmlPageProvider provider = CreateProvider(() => CefTestEnvironment.Root);

        using IHtmlPage page = provider.Open(Request("alpha", 400, 200), CancellationToken.None);
        using Bitmap frame = page.Render(0, null, CancellationToken.None);

        Bgra8888 half = frame.GetRow<Bgra8888>(50)[50];
        Bgra8888 solid = frame.GetRow<Bgra8888>(50)[150];
        Bgra8888 empty = frame.GetRow<Bgra8888>(150)[300];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(frame.ColorType, Is.EqualTo(BitmapColorType.Bgra8888));
            Assert.That(frame.AlphaType, Is.EqualTo(BitmapAlphaType.Premul));
            Assert.That(frame.ColorSpace.IsSrgb, Is.True);
            Assert.That((solid.B, solid.G, solid.R, solid.A), Is.EqualTo(((byte)255, (byte)0, (byte)0, (byte)255)));
            // Half red over nothing, multiplied by its alpha: red is half, and so is alpha.
            Assert.That(half.A, Is.InRange(126, 129));
            Assert.That(half.R, Is.InRange(126, 129));
            Assert.That((half.G, half.B), Is.EqualTo(((byte)0, (byte)0)));
            Assert.That((empty.B, empty.G, empty.R, empty.A), Is.EqualTo(((byte)0, (byte)0, (byte)0, (byte)0)));
        }
    }

    [Test]
    public void A_page_is_seeked_to_each_time_it_is_asked_to_draw_and_is_drawn_at_twice_the_density_when_asked()
    {
        CefTestEnvironment.RequireRenderer();
        CefHtmlPageProvider provider = CreateProvider(() => CefTestEnvironment.Root);

        using IHtmlPage page = provider.Open(Request("seek-box", 400, 200, 2f), CancellationToken.None);
        using Bitmap atStart = page.Render(0, null, CancellationToken.None);
        using Bitmap atHalf = page.Render(0.5, null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((atStart.Width, atStart.Height), Is.EqualTo((800, 400)));
            // The box is 100 CSS pixels wide, at 0 and then at 100 pixels.
            Assert.That(atStart.GetRow<Bgra8888>(200)[100].R, Is.EqualTo(255));
            Assert.That(atStart.GetRow<Bgra8888>(200)[300].A, Is.Zero);
            Assert.That(atHalf.GetRow<Bgra8888>(200)[100].A, Is.Zero);
            Assert.That(atHalf.GetRow<Bgra8888>(200)[300].R, Is.EqualTo(255));
        }
    }

    [Test]
    public void The_variables_given_to_a_page_are_the_ones_it_reads_and_a_change_loads_it_again()
    {
        CefTestEnvironment.RequireRenderer();
        CefHtmlPageProvider provider = CreateProvider(() => CefTestEnvironment.Root);

        using IHtmlPage page = provider.Open(
            Request("variables-seek", 100, 100) with
            {
                VariablesJson = """{"color":"#ff0000"}""",
            },
            CancellationToken.None
        );
        using Bitmap red = page.Render(0, """{"color":"#ff0000"}""", CancellationToken.None);
        using Bitmap blue = page.Render(0, """{"color":"#0000ff"}""", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(red.GetRow<Bgra8888>(50)[50].R, Is.EqualTo(255));
            Assert.That(blue.GetRow<Bgra8888>(50)[50].B, Is.EqualTo(255));
            Assert.That(blue.GetRow<Bgra8888>(50)[50].R, Is.Zero);
        }
    }

    // A syntax error stops the page from defining the contract, and both are said once, with the first frame that draws the page.
    [Test]
    public void A_syntax_error_while_the_page_loads_is_reported_with_the_first_frame_and_not_the_second()
    {
        CefTestEnvironment.RequireRenderer();
        CefHtmlPageProvider provider = CreateProvider(() => CefTestEnvironment.Root);
        string folder = WritePage(
            """
            <!doctype html>
            <html>
            <head><meta charset="utf-8"><style>html, body { margin: 0; background: transparent; }</style></head>
            <body>
            <div id="box" style="position:absolute;left:0;top:0;width:20px;height:20px;background:#f00"></div>
            <script>
              function broken( {
            </script>
            </body>
            </html>
            """
        );

        using IHtmlPage page = provider.Open(
            new HtmlPageRequest(folder, "index.html", 100, 100),
            CancellationToken.None
        );
        using HtmlFrame first = page.RenderFrame(0, null, CancellationToken.None);
        using HtmlFrame second = page.RenderFrame(0.5, null, CancellationToken.None);

        string[] syntax =
        [
            .. first.Warnings.Where(w => w.StartsWith("console: Uncaught SyntaxError", StringComparison.Ordinal)),
        ];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(syntax, Has.Length.EqualTo(1));
            Assert.That(syntax[0], Does.Match(@"\(index\.html:\d+\)$"));
            Assert.That(syntax[0], Does.Contain("Uncaught SyntaxError"));
            Assert.That(
                first.Warnings,
                Has.Some.Contain("window.__hf"),
                "the contract that the syntax error kept the page from defining"
            );
            Assert.That(first.Warnings, Has.None.Contain("hc-"));
            Assert.That(first.Warnings, Has.None.Contain(".invalid"));
            Assert.That(second.Warnings, Is.Empty, "the load warnings are said with the first frame only.");
        }
    }

    // What the page writes to its console, what the browser refuses, and what a frame could not load are all said with the first frame,
    // alongside what its seek reported there; the frame at another time says only its own seek.
    [Test]
    public void What_the_page_reported_while_it_loaded_is_with_the_first_frame_and_the_seek_is_with_its_own()
    {
        CefTestEnvironment.RequireRenderer();
        CefHtmlPageProvider provider = CreateProvider(() => CefTestEnvironment.Root);
        string folder = WritePage(
            """
            <!doctype html>
            <html>
            <head>
            <meta charset="utf-8">
            <style>html, body { margin: 0; background: transparent; }</style>
            <script src="https://example.com/blocked.js"></script>
            </head>
            <body>
            <iframe src="data:text/html,hi"></iframe>
            <script>
              console.error('load failed');
              window.__hf = {
                duration: 1,
                seek: function (t) { console.error('seek at ' + t); }
              };
            </script>
            </body>
            </html>
            """
        );

        using IHtmlPage page = provider.Open(
            new HtmlPageRequest(folder, "index.html", 100, 100),
            CancellationToken.None
        );
        using HtmlFrame first = page.RenderFrame(0, null, CancellationToken.None);
        using HtmlFrame second = page.RenderFrame(0.5, null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Warnings, Has.Some.EqualTo("console: load failed"));
            Assert.That(first.Warnings, Has.Some.Contain("https://example.com/blocked.js"), "the refused script");
            Assert.That(first.Warnings, Has.Some.StartsWith("blocked request: data:text/html"));
            Assert.That(first.Warnings, Has.Some.StartsWith("a frame did not load:"));
            Assert.That(first.Warnings, Has.Some.EqualTo("console: seek at 0"));
            Assert.That(second.Warnings, Has.Some.EqualTo("console: seek at 0.5"));
            Assert.That(second.Warnings, Has.None.EqualTo("console: load failed"));
            Assert.That(second.Warnings, Has.None.StartsWith("blocked request:"));
            Assert.That(second.Warnings, Has.None.StartsWith("a frame did not load:"));
            Assert.That(second.Warnings, Has.None.Contain("https://example.com/blocked.js"));
        }
    }

    // Asking the page where its clips are, without drawing it, must not take what it reported while it loaded from the first frame.
    [Test]
    public void A_query_and_a_measure_before_the_first_frame_keep_the_load_warnings_for_it()
    {
        CefTestEnvironment.RequireRenderer();
        CefHtmlPageProvider provider = CreateProvider(() => CefTestEnvironment.Root);
        string folder = WritePage(
            """
            <!doctype html>
            <html>
            <head><meta charset="utf-8"><style>html, body { margin: 0; background: transparent; }</style></head>
            <body>
            <div id="box" style="position:absolute;left:0;top:0;width:20px;height:20px;background:#f00"></div>
            <script>
              console.error('load failed');
              window.__hf = {
                duration: 2,
                seek: function (t) {
                  if (t === 0) console.error('seek at zero');
                  if (t === 0.5) console.error('seek at half');
                }
              };
            </script>
            </body>
            </html>
            """
        );

        using IHtmlPage page = provider.Open(
            new HtmlPageRequest(folder, "index.html", 100, 100),
            CancellationToken.None
        );
        page.QueryClips(0, null, includeStyles: false, CancellationToken.None);
        page.MeasureClips(0, null, ["box"], CancellationToken.None);
        using HtmlFrame first = page.RenderFrame(0, null, CancellationToken.None);
        using HtmlFrame second = page.RenderFrame(0.5, null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Warnings, Has.Some.EqualTo("console: load failed"));
            Assert.That(first.Warnings, Has.Some.EqualTo("console: seek at zero"));
            Assert.That(second.Warnings, Has.Some.EqualTo("console: seek at half"));
            Assert.That(second.Warnings, Has.None.EqualTo("console: load failed"));
        }
    }

    // A new set of variables loads the page again; what it reports then goes with the next frame only, as the first load's did.
    [Test]
    public void A_reload_for_new_variables_reports_its_load_warnings_with_the_next_frame_once()
    {
        CefTestEnvironment.RequireRenderer();
        CefHtmlPageProvider provider = CreateProvider(() => CefTestEnvironment.Root);
        string folder = WritePage(
            """
            <!doctype html>
            <html>
            <head><meta charset="utf-8"><style>html, body { margin: 0; background: transparent; }</style></head>
            <body>
            <script>
              var values = window.__hyperframes.getVariables();
              if (values.fail === true) console.error('load failed for true');
              window.__hf = {
                duration: 2,
                seek: function (t) {
                  if (t === 0.25) console.error('seek at quarter');
                  if (t === 0.75) console.error('seek at three quarters');
                }
              };
            </script>
            </body>
            </html>
            """
        );

        using IHtmlPage page = provider.Open(
            new HtmlPageRequest(folder, "index.html", 100, 100, VariablesJson: """{"fail":false}"""),
            CancellationToken.None
        );
        using HtmlFrame quiet = page.RenderFrame(0, """{"fail":false}""", CancellationToken.None);
        using HtmlFrame reloaded = page.RenderFrame(0.25, """{"fail":true}""", CancellationToken.None);
        using HtmlFrame later = page.RenderFrame(0.75, """{"fail":true}""", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(quiet.Warnings, Is.Empty);
            Assert.That(reloaded.Warnings, Has.Some.EqualTo("console: load failed for true"));
            Assert.That(reloaded.Warnings, Has.Some.EqualTo("console: seek at quarter"));
            Assert.That(later.Warnings, Has.Some.EqualTo("console: seek at three quarters"));
            Assert.That(later.Warnings, Has.None.EqualTo("console: load failed for true"));
        }
    }

    // A page that writes without end while it loads is still kept short, and says how many warnings were left out.
    [Test]
    public void A_console_flood_while_the_page_loads_stays_short_and_says_how_many_were_left_out()
    {
        CefTestEnvironment.RequireRenderer();
        CefHtmlPageProvider provider = CreateProvider(() => CefTestEnvironment.Root);
        string folder = WritePage(
            """
            <!doctype html>
            <html>
            <head><meta charset="utf-8"><style>html, body { margin: 0; background: transparent; }</style></head>
            <body>
            <script>
              var text = 'x'.repeat(5000);
              for (var i = 0; i < 200; i++) console.error('load flood ' + i + ' ' + text);
              window.__hf = { duration: 1, seek: function (t) { } };
            </script>
            </body>
            </html>
            """
        );

        using IHtmlPage page = provider.Open(
            new HtmlPageRequest(folder, "index.html", 100, 100),
            CancellationToken.None
        );
        using HtmlFrame first = page.RenderFrame(0, null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Warnings.Count, Is.LessThanOrEqualTo(22));
            Assert.That(first.Warnings.Max(w => w.Length), Is.LessThan(600));
            Assert.That(first.Warnings, Has.Some.Contain("more warnings were left out"));
            Assert.That(first.Warnings, Has.Some.StartsWith("console: load flood 0 "));
        }
    }

    // Repeated errors during load are deduplicated in the first frame rather than appearing twice.
    [Test]
    public void Repeated_load_warnings_are_reported_once()
    {
        CefTestEnvironment.RequireRenderer();
        CefHtmlPageProvider provider = CreateProvider(() => CefTestEnvironment.Root);
        string folder = WritePage(
            """
            <!doctype html>
            <html>
            <head><meta charset="utf-8"><style>html, body { margin: 0; background: transparent; }</style></head>
            <body>
            <script>
              console.error('repeated load error');
              console.error('repeated load error');
              window.__hf = { duration: 1, seek: function (t) { } };
            </script>
            </body>
            </html>
            """
        );

        using IHtmlPage page = provider.Open(
            new HtmlPageRequest(folder, "index.html", 100, 100),
            CancellationToken.None
        );
        using HtmlFrame first = page.RenderFrame(0, null, CancellationToken.None);

        Assert.That(first.Warnings.Count(w => w == "console: repeated load error"), Is.EqualTo(1));
    }

    // A long uncaught error message is shortened while keeping its script path and line number.
    [Test]
    public void A_long_uncaught_load_error_keeps_its_source_and_line_when_shortened()
    {
        CefTestEnvironment.RequireRenderer();
        CefHtmlPageProvider provider = CreateProvider(() => CefTestEnvironment.Root);
        string folder = WritePage(
            """
            <!doctype html>
            <html>
            <head><meta charset="utf-8"><style>html, body { margin: 0; background: transparent; }</style></head>
            <body>
            <script>
              window.__hf = { duration: 1, seek: function (t) { } };
              throw new Error('x'.repeat(600));
            </script>
            </body>
            </html>
            """
        );

        using IHtmlPage page = provider.Open(
            new HtmlPageRequest(folder, "index.html", 100, 100),
            CancellationToken.None
        );
        using HtmlFrame first = page.RenderFrame(0, null, CancellationToken.None);

        string[] uncaught =
        [
            .. first.Warnings.Where(w => w.StartsWith("console: Uncaught Error:", StringComparison.Ordinal)),
        ];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(uncaught, Has.Length.EqualTo(1));
            Assert.That(uncaught[0], Does.Contain("... (shortened)"));
            Assert.That(uncaught[0], Does.Match(@"\(index\.html:\d+\)$"));
            Assert.That(uncaught[0].Length, Is.LessThanOrEqualTo(500));
            Assert.That(uncaught[0], Does.Not.Contain("hc-"));
            Assert.That(uncaught[0], Does.Not.Contain(".invalid"));
        }
    }

    // The page throws in its seek after half a second and writes an error to the console in every seek, and neither stops the frame.
    [Test]
    public void A_frame_comes_with_what_the_page_reported_and_with_the_pages_own_paths()
    {
        CefTestEnvironment.RequireRenderer();
        CefHtmlPageProvider provider = CreateProvider(() => CefTestEnvironment.Root);

        using IHtmlPage page = provider.Open(Request("errors", 100, 100), CancellationToken.None);
        using HtmlFrame quiet = page.RenderFrame(0.25, null, CancellationToken.None);
        using HtmlFrame thrown = page.RenderFrame(0.75, null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(quiet.Warnings, Has.Some.EqualTo("console: the page complains"));
            Assert.That(quiet.Warnings, Has.None.Contain("seek threw"), "the seek did not throw at 0.25");
            Assert.That(thrown.Warnings, Has.Some.EqualTo("console: the page complains"));
            Assert.That(thrown.Warnings, Has.Some.StartsWith("seek threw: Error: seek went wrong"));
            // The stack of the error names the file of the page, and not the address that the worker serves it from.
            Assert.That(thrown.Warnings, Has.Some.Contain("index.html:"));
            Assert.That(thrown.Warnings, Has.None.Contain("hc-"));
            Assert.That(thrown.Warnings, Has.None.Contain(".invalid"));
        }
    }

    // The same complaint of the same page is the same text in every tab it is open in, which is what lets a result say it once.
    [Test]
    public void The_same_page_in_two_tabs_reports_the_same_text()
    {
        CefTestEnvironment.RequireRenderer();
        CefHtmlPageProvider provider = CreateProvider(() => CefTestEnvironment.Root);

        using IHtmlPage first = provider.Open(Request("errors", 100, 100), CancellationToken.None);
        using IHtmlPage second = provider.Open(Request("errors", 100, 100), CancellationToken.None);
        using HtmlFrame inFirst = first.RenderFrame(0.75, null, CancellationToken.None);
        using HtmlFrame inSecond = second.RenderFrame(0.75, null, CancellationToken.None);

        Assert.That(inSecond.Warnings, Is.EqualTo(inFirst.Warnings));
    }

    [Test]
    public void A_worker_that_is_killed_fails_the_next_frame_with_the_providers_exception_and_a_new_page_opens()
    {
        CefTestEnvironment.RequireRenderer();
        CefHtmlPageProvider provider = CreateProvider(() => CefTestEnvironment.Root);
        IHtmlPage page = provider.Open(Request("seek-box"), CancellationToken.None);
        using (page)
        {
            page.Render(0, null, CancellationToken.None).Dispose();
            _process!.Kill();

            HtmlPageException? failure = Assert.Throws<HtmlPageException>(() =>
                page.Render(0.5, null, CancellationToken.None)
            );
            Assert.That(failure!.Failure, Is.EqualTo(HtmlPageFailure.Failed));
        }

        using IHtmlPage again = provider.Open(Request("seek-box"), CancellationToken.None);
        using Bitmap frame = again.Render(0.5, null, CancellationToken.None);
        Assert.That(frame.GetRow<Bgra8888>(100)[150].R, Is.EqualTo(255));
    }

    [Test]
    public async Task A_render_that_writes_its_output_waits_for_the_policy_only_where_CEF_is_missing()
    {
        int waited = 0;
        var policy = new WaitingPolicy(() => Interlocked.Increment(ref waited));
        string installed = Directory.CreateTempSubdirectory("bt-cef-present-").FullName;
        try
        {
            CefHtmlPageProvider missing = CreateProvider(() => null, policy);
            await missing.PrepareForOutputAsync(CancellationToken.None);
            int afterMissing = waited;

            CefHtmlPageProvider present = CreateProvider(() => installed, policy);
            await present.PrepareForOutputAsync(CancellationToken.None);
            int afterPresent = waited;

            // Nobody to ask: the pages then say why they could not be drawn.
            CefHtmlPageProvider unasked = CreateProvider(() => null);
            await unasked.PrepareForOutputAsync(CancellationToken.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(afterMissing, Is.EqualTo(1), "The policy was asked to have CEF installed.");
                Assert.That(afterPresent, Is.EqualTo(1), "A CEF that is there is not asked for again.");
                // What a render asks before it looks at its scene: only a browser that is not there, and could be had, is waited for.
                Assert.That(missing.NeedsPreparationForOutput, Is.True);
                Assert.That(present.NeedsPreparationForOutput, Is.False, "A render costs nothing once CEF is there.");
                Assert.That(unasked.NeedsPreparationForOutput, Is.False);
            }
        }
        finally
        {
            Directory.Delete(installed, recursive: true);
        }
    }

    // A policy that answers with a whole result, as the editor's does while it downloads.
    private sealed class ResultPolicy(CefInstallResult result) : ICefInstallPolicy
    {
        private int _asked;

        public int Asked => Volatile.Read(ref _asked);

        public bool TryEnsureInstalled(CancellationToken cancellationToken, out string? failure)
        {
            CefInstallResult answer = Ensure(cancellationToken);
            failure = answer.Failure;
            return answer.Installed;
        }

        public CefInstallResult Ensure(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _asked);
            return result;
        }
    }

    private sealed class WaitingPolicy(Action onWait) : ICefInstallPolicy
    {
        public bool TryEnsureInstalled(CancellationToken cancellationToken, out string? failure)
        {
            failure = "not used";
            return false;
        }

        public Task WaitForInstallAsync(CancellationToken cancellationToken)
        {
            onWait();
            return Task.CompletedTask;
        }
    }

    private sealed class DelegatePolicy(DelegatePolicy.TryEnsure ensure) : ICefInstallPolicy
    {
        public delegate bool TryEnsure(CancellationToken cancellationToken, out string? failure);

        public bool TryEnsureInstalled(CancellationToken cancellationToken, out string? failure) =>
            ensure(cancellationToken, out failure);
    }
}
