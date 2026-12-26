using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Editor;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Html;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Html;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.RuntimeComponents;
using SkiaSharp;

namespace Beutl.AgentToolkit.Tests.Rendering;

/// <summary>What a render tells an agent about an HTML clip: that the host has a browser for it, and why a page was not drawn.</summary>
public sealed class HtmlClipStillTests
{
    [Test]
    public void The_headless_host_registers_the_browser_that_draws_html_clips()
    {
        var decoders = new DecoderRegistry(new());
        using var components = new RuntimeComponentManager();

        DecoderRegistration.EnsureRegistered(decoders, components);
        IHtmlPageProvider? first = decoders.HtmlPages;
        DecoderRegistration.EnsureRegistered(decoders, components);

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.TypeOf<CefHtmlPageProvider>());
            Assert.That(decoders.HtmlPages, Is.SameAs(first), "Registering twice keeps the browser that is there.");
        });
    }

    [Test]
    public async Task A_page_that_could_not_be_drawn_is_a_warning_of_the_render_and_the_frame_is_empty()
    {
        string dir = TestWorkspace.CreateDirectory();
        var decoders = new DecoderRegistry(new())
        {
            HtmlPages = new FakeBrowser(failure: new HtmlPageException("The renderer stopped.")),
        };
        HtmlClip clip = CreateClip(dir);
        Scene scene = CreateScene(dir, clip);

        RenderStillResponse response = await new StillRenderer(decoders).RenderAsync(
            scene,
            MediaTime.Zero,
            Path.Combine(dir, "still.png"),
            1,
            CancellationToken.None,
            TestFonts.Manager
        );

        Assert.Multiple(() =>
        {
            Assert.That(
                response.Warnings,
                Has.Some.Contain($"HTML clip {clip.Id.Value} could not draw its page: The renderer stopped.")
            );
            Assert.That(clip.RenderError, Is.EqualTo("The renderer stopped."));
            Assert.That(response.VisibilityAnalysis!.VisiblePixels, Is.Zero);
        });
    }

    // A clip reports why it failed when it is drawn and says nothing when it is not, so what it reported last is not this render's.
    [TestCase(false, TestName = "A_disabled_clip_does_not_report_the_failure_of_an_earlier_still")]
    [TestCase(true, TestName = "A_clip_outside_the_rendered_time_does_not_report_the_failure_of_an_earlier_still")]
    public async Task A_clip_the_render_does_not_draw_does_not_report_the_failure_of_an_earlier_render(
        bool outsideItsElement
    )
    {
        string dir = TestWorkspace.CreateDirectory();
        var decoders = new DecoderRegistry(new())
        {
            HtmlPages = new FakeBrowser(failure: new HtmlPageException("The renderer stopped.")),
        };
        HtmlClip clip = CreateClip(dir);
        Scene scene = CreateScene(dir, clip, elementSeconds: 0.5);
        var renderer = new StillRenderer(decoders);

        RenderStillResponse drawn = await renderer.RenderAsync(
            scene,
            MediaTime.Zero,
            Path.Combine(dir, "first.png"),
            1,
            CancellationToken.None,
            TestFonts.Manager
        );
        MediaTime later = MediaTime.Zero;
        if (outsideItsElement)
        {
            later = MediaTime.FromSeconds(0.75);
        }
        else
        {
            clip.IsEnabled.Value = false;
        }

        RenderStillResponse skipped = await renderer.RenderAsync(
            scene,
            later,
            Path.Combine(dir, "second.png"),
            1,
            CancellationToken.None,
            TestFonts.Manager
        );

        Assert.Multiple(() =>
        {
            Assert.That(drawn.Warnings, Has.Some.Contain("could not draw its page: The renderer stopped."));
            Assert.That(skipped.Warnings.Where(w => w.StartsWith("HTML clip")), Is.Empty);
            Assert.That(clip.RenderError, Is.Null);
        });
    }

    [Test]
    public async Task A_frame_of_a_storyboard_reports_only_the_clips_it_drew()
    {
        string dir = TestWorkspace.CreateDirectory();
        var decoders = new DecoderRegistry(new())
        {
            HtmlPages = new FakeBrowser(failure: new HtmlPageException("The renderer stopped.")),
        };
        HtmlClip clip = CreateClip(dir);
        Scene scene = CreateScene(dir, clip, elementSeconds: 0.5);
        var renderer = new StillRenderer(decoders);

        using RenderedFrameAnalysis inside = await renderer.RenderFrameAnalysisAsync(
            scene,
            MediaTime.Zero,
            1f,
            CancellationToken.None,
            TestFonts.Manager
        );
        using RenderedFrameAnalysis outside = await renderer.RenderFrameAnalysisAsync(
            scene,
            MediaTime.FromSeconds(0.75),
            1f,
            CancellationToken.None,
            TestFonts.Manager
        );

        Assert.Multiple(() =>
        {
            Assert.That(inside.Warnings, Has.Some.Contain("could not draw its page: The renderer stopped."));
            Assert.That(outside.Warnings.Where(w => w.StartsWith("HTML clip")), Is.Empty);
        });
    }

    [Test]
    public async Task An_export_reports_the_page_it_could_not_draw_once_and_not_a_clip_it_did_not_draw()
    {
        string dir = TestWorkspace.CreateDirectory();
        var decoders = new DecoderRegistry(new())
        {
            HtmlPages = new FakeBrowser(failure: new HtmlPageException("The renderer stopped.")),
        };
        HtmlClip clip = CreateClip(dir);
        Scene scene = CreateScene(dir, clip);
        scene.Duration.Value = MediaTime.FromSeconds(0.1);
        // Reads every frame, as an encoder does, and writes a file for the export to publish.
        var encoder = new DelegateEncoder(
            ".html-warnings",
            async (controller, frames, _, token) =>
            {
                for (long frame = 0; frame < frames.FrameCount; frame++)
                {
                    using Bitmap? bitmap = await frames.ReadNextFrame();
                }

                await File.WriteAllTextAsync(controller.OutputFile, "encoded", token);
            },
            audioEnabled: false
        );
        var exporter = new VideoExporter(new EncoderRegistration(encoder), decoders);

        ExportVideoResponse drawn = await exporter.ExportAsync(
            scene,
            Path.Combine(dir, "first.html-warnings"),
            new Rational(30, 1),
            44100,
            1,
            CancellationToken.None,
            TestFonts.Manager
        );
        clip.IsEnabled.Value = false;
        ExportVideoResponse skipped = await exporter.ExportAsync(
            scene,
            Path.Combine(dir, "second.html-warnings"),
            new Rational(30, 1),
            44100,
            1,
            CancellationToken.None,
            TestFonts.Manager
        );

        Assert.Multiple(() =>
        {
            Assert.That(drawn.Frames, Is.EqualTo(3));
            Assert.That(
                drawn.Warnings.Count(w => w.Contains("could not draw its page: The renderer stopped.")),
                Is.EqualTo(1)
            );
            Assert.That(skipped.Warnings.Where(w => w.StartsWith("HTML clip")), Is.Empty);
        });
    }

    private const string SeekFailure = "seek threw: Error: boom";
    private const string ConsoleError = "console: the page complains";

    private static string PageReport(string dir, string warning) =>
        $"HTML page '{Path.Combine(dir, "page", "index.html")}' reported: {warning}";

    // What a page reports while the browser draws it is the page's and not a failure: the clips that show it still draw, and each result
    // that draws says it once, whatever clips and frames and renders show the page.
    [Test]
    public async Task A_still_says_what_the_page_reported_once_though_two_clips_show_the_page()
    {
        string dir = TestWorkspace.CreateDirectory();
        var decoders = new DecoderRegistry(new())
        {
            HtmlPages = new FakeBrowser(warnings: _ => [SeekFailure, ConsoleError]),
        };
        Scene scene = CreateScene(dir, CreateClip(dir));
        AddClip(scene, dir, CreateClip(dir));
        using var session = new AgentToolkitTestSession(scene);

        ToolResult<RenderStillResponse> still = ToolResultReader.Read<RenderStillResponse>(
            await TestRenderTools
                .Create(session.CreateManager(), decoders: decoders)
                .RenderStill(Path.Combine(dir, "still.png"), timeSeconds: 0.5)
        );

        Assert.That(still.IsSuccess, Is.True, still.Error?.Message);
        Assert.Multiple(() =>
        {
            Assert.That(still.Value!.Warnings, Has.Exactly(1).EqualTo(PageReport(dir, SeekFailure)));
            Assert.That(still.Value.Warnings, Has.Exactly(1).EqualTo(PageReport(dir, ConsoleError)));
            Assert.That(still.Value.Warnings.Where(w => w.Contains("could not draw")), Is.Empty, "The page was drawn.");
        });
    }

    [Test]
    public async Task A_storyboard_says_what_the_page_reported_once_across_its_shots_and_again_when_its_frames_are_kept()
    {
        string dir = TestWorkspace.CreateDirectory();
        var browser = new FakeBrowser(warnings: _ => [SeekFailure, ConsoleError]);
        var decoders = new DecoderRegistry(new()) { HtmlPages = browser };
        Scene scene = CreateScene(dir, CreateClip(dir));
        using var session = new AgentToolkitTestSession(scene);
        using var jobs = new RenderJobManager();
        RenderTools tools = TestRenderTools.Create(session.CreateManager(), renderJobs: jobs, decoders: decoders);

        RenderStoryboardResponse first = await RenderStoryboard(tools, Path.Combine(dir, "first"));
        int drawnForTheFirst = browser.Events.Count(e => e == "drawn");
        RenderStoryboardResponse second = await RenderStoryboard(tools, Path.Combine(dir, "second"));

        Assert.Multiple(() =>
        {
            Assert.That(first.Shots, Has.Count.EqualTo(3));
            Assert.That(drawnForTheFirst, Is.EqualTo(3), "Each shot is another time of the page.");
            Assert.That(first.Warnings, Has.Exactly(1).EqualTo(PageReport(dir, SeekFailure)));
            Assert.That(first.Warnings, Has.Exactly(1).EqualTo(PageReport(dir, ConsoleError)));
            Assert.That(
                browser.Events.Count(e => e == "drawn"),
                Is.EqualTo(drawnForTheFirst),
                "The second storyboard is made of frames that are kept."
            );
            Assert.That(
                second.Warnings,
                Has.Exactly(1).EqualTo(PageReport(dir, SeekFailure)),
                "A frame that is kept keeps what the page reported."
            );
            Assert.That(second.Warnings, Has.Exactly(1).EqualTo(PageReport(dir, ConsoleError)));
        });
    }

    private static async Task<RenderStoryboardResponse> RenderStoryboard(RenderTools tools, string directory)
    {
        ToolResult<RenderStoryboardResult> result = ToolResultReader.Read<RenderStoryboardResult>(
            await tools.RenderStoryboard(directory, timeSeconds: [0, 0.4, 0.8])
        );
        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        return result.Value!.Result!;
    }

    [Test]
    public async Task An_export_says_what_the_page_reported_once_across_its_frames()
    {
        string dir = TestWorkspace.CreateDirectory();
        var decoders = new DecoderRegistry(new())
        {
            HtmlPages = new FakeBrowser(warnings: _ => [SeekFailure, ConsoleError]),
        };
        Scene scene = CreateScene(dir, CreateClip(dir));
        using var session = new AgentToolkitTestSession(scene);
        var encoder = new DelegateEncoder(
            ".html-warnings",
            async (controller, frames, _, token) =>
            {
                for (long frame = 0; frame < frames.FrameCount; frame++)
                {
                    using Bitmap? bitmap = await frames.ReadNextFrame();
                }

                await File.WriteAllTextAsync(controller.OutputFile, "encoded", token);
            },
            audioEnabled: false
        );
        using var jobs = new RenderJobManager();
        RenderTools tools = TestRenderTools.Create(
            session.CreateManager(),
            new EncoderRegistration(encoder),
            jobs,
            decoders: decoders
        );

        ToolResult<ExportVideoResult> result = await tools.ExportVideo(
            Path.Combine(dir, "page.html-warnings"),
            frameRateNumerator: 4
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        ExportVideoResponse response = result.Value!.Result!;
        Assert.Multiple(() =>
        {
            Assert.That(response.Frames, Is.EqualTo(4));
            Assert.That(response.Warnings, Has.Exactly(1).EqualTo(PageReport(dir, SeekFailure)));
            Assert.That(response.Warnings, Has.Exactly(1).EqualTo(PageReport(dir, ConsoleError)));
        });
    }

    // A page writes what it likes and as much of it as it likes, and a result is read by someone: a report is a line, and a render does
    // not have more of them than a result can carry, however many different things the page says.
    [Test]
    public async Task What_a_page_reported_is_a_line_of_the_result_and_not_a_longer_one_than_a_line_may_be()
    {
        string dir = TestWorkspace.CreateDirectory();
        string stack = "seek threw: Error: boom\n    at seek (index.html:1:2)\r\n    at <anonymous>:3:4";
        string flood = new('x', 5000);
        var decoders = new DecoderRegistry(new()) { HtmlPages = new FakeBrowser(warnings: _ => [stack, flood]) };
        Scene scene = CreateScene(dir, CreateClip(dir));
        using var session = new AgentToolkitTestSession(scene);

        ToolResult<RenderStillResponse> still = ToolResultReader.Read<RenderStillResponse>(
            await TestRenderTools
                .Create(session.CreateManager(), decoders: decoders)
                .RenderStill(Path.Combine(dir, "still.png"), timeSeconds: 0.5)
        );

        string prefix = PageReport(dir, string.Empty);
        string[] reports = [.. still.Value!.Warnings.Where(w => w.StartsWith("HTML page"))];
        Assert.Multiple(() =>
        {
            Assert.That(reports, Has.Length.EqualTo(2));
            Assert.That(
                reports,
                Has.None.Contain('\n').And.None.Contain('\r'),
                "A report is one line, however many the page wrote."
            );
            Assert.That(
                reports[0],
                Is.EqualTo(PageReport(dir, "seek threw: Error: boom | at seek (index.html:1:2) | at <anonymous>:3:4"))
            );
            Assert.That(reports[1], Does.StartWith(prefix + new string('x', 100)).And.EndsWith("... (shortened)"));
            Assert.That(
                reports[1].Length,
                Is.EqualTo(prefix.Length + HtmlClipDiagnostics.MaxPageTextLength + "... (shortened)".Length)
            );
        });
    }

    // Three pages that each report 20 different things are 60 lines, and a render keeps 50 of them: a still keeps to that as the storyboard and the
    // export do, and says how many more there were.
    [Test]
    public async Task A_still_keeps_at_most_the_warnings_of_a_render_and_says_how_many_more_there_were()
    {
        string dir = TestWorkspace.CreateDirectory();
        string[] reports = [.. Enumerable.Range(0, 20).Select(i => $"console: complaint {i}")];
        var decoders = new DecoderRegistry(new()) { HtmlPages = new FakeBrowser(warnings: _ => reports) };
        Scene scene = CreateScene(dir, CreateClip(dir, "page-a"));
        AddClip(scene, dir, CreateClip(dir, "page-b"), zIndex: 1);
        AddClip(scene, dir, CreateClip(dir, "page-c"), zIndex: 2);
        using var session = new AgentToolkitTestSession(scene);

        ToolResult<RenderStillResponse> still = ToolResultReader.Read<RenderStillResponse>(
            await TestRenderTools
                .Create(session.CreateManager(), decoders: decoders)
                .RenderStill(Path.Combine(dir, "still.png"), timeSeconds: 0.5)
        );

        Assert.That(still.IsSuccess, Is.True, still.Error?.Message);
        string[] notes = [.. still.Value!.Warnings.Where(w => w.EndsWith("more warnings were left out."))];
        Assert.Multiple(() =>
        {
            Assert.That(
                still.Value.Warnings.Count(w => w.StartsWith("HTML page")),
                Is.EqualTo(RenderWarningSet.MaxCount)
            );
            Assert.That(
                notes,
                Is.EqualTo(new[] { $"{3 * reports.Length - RenderWarningSet.MaxCount} more warnings were left out." })
            );
        });
    }

    [Test]
    public async Task A_page_that_says_something_new_in_every_frame_does_not_fill_the_result_of_an_export()
    {
        string dir = TestWorkspace.CreateDirectory();
        const int expectedFrames = 120;
        // Every frame is another time of the page, and the page writes the time.
        var decoders = new DecoderRegistry(new())
        {
            HtmlPages = new FakeBrowser(warnings: seconds => [$"console: at {seconds:0.000}"], duration: 10),
        };
        Scene scene = CreateScene(dir, CreateClip(dir), elementSeconds: 10);
        scene.Duration.Value = MediaTime.FromSeconds(4);
        using var session = new AgentToolkitTestSession(scene);
        var encoder = new DelegateEncoder(
            ".html-warnings",
            async (controller, frames, _, token) =>
            {
                for (long frame = 0; frame < frames.FrameCount; frame++)
                {
                    using Bitmap? bitmap = await frames.ReadNextFrame();
                }

                await File.WriteAllTextAsync(controller.OutputFile, "encoded", token);
            },
            audioEnabled: false
        );
        using var jobs = new RenderJobManager();
        RenderTools tools = TestRenderTools.Create(
            session.CreateManager(),
            new EncoderRegistration(encoder),
            jobs,
            decoders: decoders
        );

        ToolResult<ExportVideoResult> result = await tools.ExportVideo(
            Path.Combine(dir, "page.html-warnings"),
            frameRateNumerator: 30
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        ExportVideoResponse response = result.Value!.Result!;
        string[] notes = [.. response.Warnings.Where(w => w.EndsWith("more warnings were left out."))];
        Assert.Multiple(() =>
        {
            Assert.That(response.Frames, Is.EqualTo(expectedFrames));
            Assert.That(response.Warnings.Count(w => w.StartsWith("HTML page")), Is.EqualTo(RenderWarningSet.MaxCount));
            Assert.That(notes, Has.Length.EqualTo(1), "What was left out is said, once.");
        });
    }

    // A clip reports when it is drawn and says nothing when it is not, so what it reported last is not this render's.
    [Test]
    public async Task A_clip_the_render_does_not_draw_does_not_report_what_the_page_said_in_an_earlier_still()
    {
        string dir = TestWorkspace.CreateDirectory();
        var decoders = new DecoderRegistry(new()) { HtmlPages = new FakeBrowser(warnings: _ => [SeekFailure]) };
        HtmlClip clip = CreateClip(dir);
        Scene scene = CreateScene(dir, clip, elementSeconds: 0.5);
        var renderer = new StillRenderer(decoders);

        RenderStillResponse drawn = await renderer.RenderAsync(
            scene,
            MediaTime.Zero,
            Path.Combine(dir, "first.png"),
            1,
            CancellationToken.None,
            TestFonts.Manager
        );
        RenderStillResponse skipped = await renderer.RenderAsync(
            scene,
            MediaTime.FromSeconds(0.75),
            Path.Combine(dir, "second.png"),
            1,
            CancellationToken.None,
            TestFonts.Manager
        );

        Assert.Multiple(() =>
        {
            Assert.That(drawn.Warnings, Has.Exactly(1).EqualTo(PageReport(dir, SeekFailure)));
            Assert.That(skipped.Warnings.Where(w => w.StartsWith("HTML")), Is.Empty);
            Assert.That(clip.RenderWarnings, Is.Empty);
        });
    }

    [Test]
    public async Task A_page_that_is_drawn_is_in_the_still_without_a_warning()
    {
        string dir = TestWorkspace.CreateDirectory();
        var decoders = new DecoderRegistry(new()) { HtmlPages = new FakeBrowser() };
        Scene scene = CreateScene(dir, CreateClip(dir));
        string output = Path.Combine(dir, "still.png");

        RenderStillResponse response = await new StillRenderer(decoders).RenderAsync(
            scene,
            MediaTime.Zero,
            output,
            1,
            CancellationToken.None,
            TestFonts.Manager
        );

        using SKBitmap decoded = SKBitmap.Decode(output);
        SKColor center = decoded.GetPixel(80, 45);
        Assert.Multiple(() =>
        {
            Assert.That(response.Warnings.Where(w => w.StartsWith("HTML")), Is.Empty);
            Assert.That(
                (center.Red, center.Green, center.Blue, center.Alpha),
                Is.EqualTo(((byte)255, (byte)0, (byte)0, (byte)255))
            );
        });
    }

    [Test]
    public async Task A_host_without_a_browser_says_so_in_the_render()
    {
        string dir = TestWorkspace.CreateDirectory();
        HtmlClip clip = CreateClip(dir);
        Scene scene = CreateScene(dir, clip);

        RenderStillResponse response = await new StillRenderer(new DecoderRegistry(new())).RenderAsync(
            scene,
            MediaTime.Zero,
            Path.Combine(dir, "still.png"),
            1,
            CancellationToken.None,
            TestFonts.Manager
        );

        Assert.That(response.Warnings, Has.Some.Contain("no browser"));
    }

    // The pages are not left empty for want of their browser: an output render waits for it, before it draws, and once.
    [Test]
    public async Task A_still_waits_for_the_browser_before_it_draws_a_page()
    {
        string dir = TestWorkspace.CreateDirectory();
        var browser = new FakeBrowser(preparation: TimeSpan.FromMilliseconds(150));
        var decoders = new DecoderRegistry(new()) { HtmlPages = browser };
        Scene scene = CreateScene(dir, CreateClip(dir));

        await new StillRenderer(decoders).RenderAsync(
            scene,
            MediaTime.Zero,
            Path.Combine(dir, "still.png"),
            1,
            CancellationToken.None,
            TestFonts.Manager
        );

        Assert.That(
            browser.Events.Take(3),
            Is.EqualTo(new[] { "prepare asked", "prepared", "drawn" }),
            "It is ready before the first page is drawn."
        );
        Assert.That(browser.Events.Count(e => e == "prepare asked"), Is.EqualTo(1));
    }

    [Test]
    public async Task A_frame_of_a_storyboard_waits_for_the_browser_too()
    {
        string dir = TestWorkspace.CreateDirectory();
        var browser = new FakeBrowser(preparation: TimeSpan.FromMilliseconds(100));
        var decoders = new DecoderRegistry(new()) { HtmlPages = browser };
        Scene scene = CreateScene(dir, CreateClip(dir));

        using RenderedFrameAnalysis frame = await new StillRenderer(decoders).RenderFrameAnalysisAsync(
            scene,
            MediaTime.Zero,
            1f,
            CancellationToken.None,
            TestFonts.Manager
        );

        Assert.That(browser.Events.Take(3), Is.EqualTo(new[] { "prepare asked", "prepared", "drawn" }));
    }

    // A render that has no page to draw does not ask for the browser, which would be downloaded for nothing.
    [TestCase("no clip", TestName = "A_still_of_a_scene_without_an_HTML_clip_does_not_get_the_browser_ready")]
    [TestCase("disabled clip", TestName = "A_still_of_a_disabled_HTML_clip_does_not_get_the_browser_ready")]
    [TestCase(
        "outside the element",
        TestName = "A_still_outside_the_element_of_an_HTML_clip_does_not_get_the_browser_ready"
    )]
    [TestCase(
        "missing page file",
        TestName = "A_still_of_an_HTML_clip_whose_file_is_gone_does_not_get_the_browser_ready"
    )]
    public async Task A_still_that_draws_no_page_does_not_get_the_browser_ready(string situation)
    {
        string dir = TestWorkspace.CreateDirectory();
        var browser = new FakeBrowser();
        var decoders = new DecoderRegistry(new()) { HtmlPages = browser };
        HtmlClip clip = CreateClip(dir);
        Scene scene = CreateScene(dir, clip, elementSeconds: 0.5);
        MediaTime time = MediaTime.Zero;
        switch (situation)
        {
            case "no clip":
                scene.Children.Clear();
                break;
            case "disabled clip":
                clip.IsEnabled.Value = false;
                break;
            case "outside the element":
                time = MediaTime.FromSeconds(0.75);
                break;
            case "missing page file":
                File.Delete(Path.Combine(dir, "page", "index.html"));
                break;
        }

        try
        {
            await new StillRenderer(decoders).RenderAsync(
                scene,
                time,
                Path.Combine(dir, "still.png"),
                1,
                CancellationToken.None,
                TestFonts.Manager
            );
        }
        catch (RenderingUnavailableException)
        {
            // A file that is gone stops the render, after the browser was not asked for.
        }

        Assert.That(browser.Events, Has.None.EqualTo("prepare asked"));
    }

    [Test]
    public async Task An_export_waits_for_the_browser_before_its_first_frame_and_an_audio_only_one_does_not()
    {
        string dir = TestWorkspace.CreateDirectory();
        var browser = new FakeBrowser(preparation: TimeSpan.FromMilliseconds(100));
        var decoders = new DecoderRegistry(new()) { HtmlPages = browser };
        Scene scene = CreateScene(dir, CreateClip(dir));
        scene.Duration.Value = MediaTime.FromSeconds(0.1);
        var video = new DelegateEncoder(
            ".html-prepare",
            async (controller, frames, _, token) =>
            {
                for (long frame = 0; frame < frames.FrameCount; frame++)
                {
                    using Bitmap? bitmap = await frames.ReadNextFrame();
                }

                await File.WriteAllTextAsync(controller.OutputFile, "encoded", token);
            },
            audioEnabled: false
        );

        await new VideoExporter(new EncoderRegistration(video), decoders).ExportAsync(
            scene,
            Path.Combine(dir, "video.html-prepare"),
            new Rational(30, 1),
            44100,
            1,
            CancellationToken.None,
            TestFonts.Manager
        );
        string[] events = browser.Events;

        var audioOnly = new FakeBrowser();
        var audio = new DelegateEncoder(
            ".html-audio",
            (controller, _, _, token) => File.WriteAllTextAsync(controller.OutputFile, "encoded", token),
            videoEnabled: false
        );
        await new VideoExporter(
            new EncoderRegistration(audio),
            new DecoderRegistry(new()) { HtmlPages = audioOnly }
        ).ExportAsync(
            scene,
            Path.Combine(dir, "audio.html-audio"),
            new Rational(30, 1),
            44100,
            1,
            CancellationToken.None,
            TestFonts.Manager
        );

        Assert.Multiple(() =>
        {
            Assert.That(events.Take(3), Is.EqualTo(new[] { "prepare asked", "prepared", "drawn" }));
            Assert.That(
                events.Count(e => e == "prepare asked"),
                Is.EqualTo(1),
                "Once for the export, not for each frame."
            );
            Assert.That(audioOnly.Events, Is.Empty, "A file without pictures draws no page.");
        });
    }

    [Test]
    public async Task A_render_that_waited_for_the_download_of_CEF_says_so_once()
    {
        string dir = TestWorkspace.CreateDirectory();
        var policy = new SummarizingPolicy("CEF was downloaded (298 MB) and installed in 41 s.");
        var decoders = new DecoderRegistry(new()) { HtmlPages = new CefHtmlPageProvider(policy) };
        var scene = new Scene(160, 90, "empty")
        {
            Duration = { Value = MediaTime.FromSeconds(1) },
            Uri = new Uri(Path.Combine(dir, "Scene.scene")),
        };
        var renderer = new StillRenderer(decoders);

        RenderStillResponse first = await renderer.RenderAsync(
            scene,
            MediaTime.Zero,
            Path.Combine(dir, "first.png"),
            1,
            CancellationToken.None,
            TestFonts.Manager
        );
        RenderStillResponse second = await renderer.RenderAsync(
            scene,
            MediaTime.Zero,
            Path.Combine(dir, "second.png"),
            1,
            CancellationToken.None,
            TestFonts.Manager
        );

        Assert.Multiple(() =>
        {
            Assert.That(first.Warnings, Has.Some.EqualTo("CEF was downloaded (298 MB) and installed in 41 s."));
            Assert.That(second.Warnings, Has.None.Contain("CEF was downloaded"));
        });
    }

    // render_storyboard reports the warnings of the frames it analyses, so the frame that waited for the download carries the note.
    [Test]
    public async Task A_frame_analysis_that_waited_for_the_download_of_CEF_says_so_once()
    {
        string dir = TestWorkspace.CreateDirectory();
        var policy = new SummarizingPolicy("CEF was downloaded (298 MB) and installed in 41 s.");
        var decoders = new DecoderRegistry(new()) { HtmlPages = new CefHtmlPageProvider(policy) };
        var scene = new Scene(160, 90, "empty")
        {
            Duration = { Value = MediaTime.FromSeconds(1) },
            Uri = new Uri(Path.Combine(dir, "Scene.scene")),
        };
        var renderer = new StillRenderer(decoders);

        using RenderedFrameAnalysis first = await renderer.RenderFrameAnalysisAsync(
            scene,
            MediaTime.Zero,
            1f,
            CancellationToken.None,
            TestFonts.Manager
        );
        using RenderedFrameAnalysis second = await renderer.RenderFrameAnalysisAsync(
            scene,
            MediaTime.Zero,
            1f,
            CancellationToken.None,
            TestFonts.Manager
        );

        Assert.Multiple(() =>
        {
            Assert.That(first.Warnings, Has.Some.EqualTo("CEF was downloaded (298 MB) and installed in 41 s."));
            Assert.That(second.Warnings, Has.None.Contain("CEF was downloaded"));
        });
    }

    private sealed class SummarizingPolicy(string summary) : ICefInstallPolicy
    {
        private string? _summary = summary;

        public bool TryEnsureInstalled(CancellationToken cancellationToken, out string? failure)
        {
            failure = "not used";
            return false;
        }

        public string? TakeInstallSummary() => Interlocked.Exchange(ref _summary, null);
    }

    private static HtmlClip CreateClip(string dir) => CreateClip(dir, "page");

    private static HtmlClip CreateClip(string dir, string folder)
    {
        string page = Path.Combine(dir, folder);
        Directory.CreateDirectory(page);
        File.WriteAllText(Path.Combine(page, "index.html"), "<html></html>");
        return new HtmlClip { Source = { Value = HtmlSource.Open(page) } };
    }

    private static Scene CreateScene(string dir, HtmlClip clip, double elementSeconds = 1)
    {
        var scene = new Scene(160, 90, "still")
        {
            Duration = { Value = MediaTime.FromSeconds(1) },
            Uri = new Uri(Path.Combine(dir, "Scene.scene")),
        };
        var element = new Element
        {
            Length = { Value = MediaTime.FromSeconds(elementSeconds) },
            Uri = new Uri(Path.Combine(dir, "element.belm")),
        };
        element.AddObject(clip);
        scene.Children.Add(element);
        return scene;
    }

    // Another element of the scene, over the first, that shows the same page.
    private static void AddClip(Scene scene, string dir, HtmlClip clip, int zIndex = 1)
    {
        var element = new Element
        {
            Length = { Value = MediaTime.FromSeconds(1) },
            ZIndex = { Value = zIndex },
            Uri = new Uri(Path.Combine(dir, "element-" + Guid.NewGuid().ToString("N") + ".belm")),
        };
        element.AddObject(clip);
        scene.Children.Add(element);
    }

    // A browser that is there has nothing to get ready: the render does not ask it to, and does not even look at its scene for that.
    [Test]
    public async Task A_still_does_not_ask_a_browser_that_is_ready_to_get_ready()
    {
        string dir = TestWorkspace.CreateDirectory();
        var browser = new FakeBrowser(needsPreparation: false);
        var decoders = new DecoderRegistry(new()) { HtmlPages = browser };
        Scene scene = CreateScene(dir, CreateClip(dir));

        await new StillRenderer(decoders).RenderAsync(
            scene,
            MediaTime.Zero,
            Path.Combine(dir, "still.png"),
            1,
            CancellationToken.None,
            TestFonts.Manager
        );

        Assert.Multiple(() =>
        {
            Assert.That(browser.Events, Has.None.EqualTo("prepare asked"));
            Assert.That(browser.Events, Has.Some.EqualTo("drawn"), "The page is drawn all the same.");
        });
    }

    [Test]
    public async Task A_render_does_not_wait_for_the_render_thread_to_find_that_the_browser_is_ready()
    {
        string dir = TestWorkspace.CreateDirectory();
        var decoders = new DecoderRegistry(new()) { HtmlPages = new FakeBrowser(needsPreparation: false) };
        Scene scene = CreateScene(dir, CreateClip(dir));
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();

        // The preview draws on the render thread, which is busy for as long as it draws; the scene is walked on that thread.
        Task busy = RenderThread.Dispatcher.InvokeAsync(() =>
        {
            started.Set();
            release.Wait(TimeSpan.FromSeconds(30));
        });
        try
        {
            Assert.That(
                started.Wait(TimeSpan.FromSeconds(10)),
                Is.True,
                "The render thread did not start the work that keeps it busy."
            );

            ValueTask preparing = HtmlOutputPreparation.PrepareAsync(
                scene,
                new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)),
                frameRate: null,
                decoders,
                CancellationToken.None
            );

            Assert.That(
                preparing.IsCompleted,
                Is.True,
                "The scene is walked, which waits for the render thread, though there is nothing to prepare."
            );
            await preparing;
        }
        finally
        {
            release.Set();
            await busy;
        }
    }

    // A browser that draws every page as a red frame, or fails, and says in what order it was asked to get ready and to draw.
    private sealed class FakeBrowser(
        HtmlPageException? failure = null,
        TimeSpan preparation = default,
        bool needsPreparation = true,
        Func<double, string[]>? warnings = null,
        double duration = 1
    ) : IHtmlPageProvider
    {
        private readonly List<string> _events = [];

        /// <summary>"prepared" when it was asked to get ready for an output render and was, and "drawn" for each page drawn.</summary>
        public string[] Events
        {
            get
            {
                lock (_events)
                {
                    return [.. _events];
                }
            }
        }

        public bool NeedsPreparationForOutput => needsPreparation;

        public async ValueTask PrepareForOutputAsync(CancellationToken cancellationToken)
        {
            Record("prepare asked");
            await Task.Delay(preparation, cancellationToken);
            Record("prepared");
        }

        public IHtmlPage Open(HtmlPageRequest request, CancellationToken cancellationToken) =>
            new Page(request, failure, warnings, duration, Record);

        private void Record(string name)
        {
            lock (_events)
            {
                _events.Add(name);
            }
        }

        private sealed class Page(
            HtmlPageRequest request,
            HtmlPageException? failure,
            Func<double, string[]>? warnings,
            double length,
            Action<string> record
        ) : IHtmlPage
        {
            public bool HasFrameContract => true;

            public double? Duration => length;

            // The frame comes with what the page reports at its time, as the browser's does.
            public HtmlFrame RenderFrame(double seconds, string? variablesJson, CancellationToken cancellationToken) =>
                HtmlFrame.FromBitmap(
                    Render(seconds, variablesJson, cancellationToken),
                    warnings?.Invoke(seconds) ?? []
                );

            public Bitmap Render(double seconds, string? variablesJson, CancellationToken cancellationToken)
            {
                if (failure is not null)
                {
                    throw failure;
                }

                record("drawn");
                int width = (int)(request.Width * request.DeviceScaleFactor);
                int height = (int)(request.Height * request.DeviceScaleFactor);
                var bitmap = new Bitmap(
                    width,
                    height,
                    BitmapColorType.Bgra8888,
                    BitmapAlphaType.Premul,
                    BitmapColorSpace.Srgb
                );
                bitmap.GetPixelSpan<uint>().Fill(0xFFFF0000u);
                return bitmap;
            }

            public void Dispose() { }
        }
    }
}
