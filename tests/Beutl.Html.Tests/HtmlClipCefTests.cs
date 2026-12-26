using System.Diagnostics;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Audio;
using Beutl.Configuration;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Html;
using Beutl.Media.Pixel;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.ProjectSystem;

namespace Beutl.Html.Tests;

/// <summary>
/// The HTML clip with a real browser: a page is put at the clip's own time by <c>window.__hf.seek</c>, takes the clip's
/// variables, and is composed and exported by the same code as any other picture.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class HtmlClipCefTests
{
    private const int SceneWidth = 400;
    private const int SceneHeight = 200;
    private const double ElementStart = 2;

    private HtmlWorkerProcess _process = null!;
    private CefHtmlPageProvider _provider = null!;
    private DecoderRegistry _decoders = null!;
    private string _scratch = null!;

    [SetUp]
    public void SetUp()
    {
        CefTestEnvironment.RequireRenderer();
        TestGpu.RequireAnyDevice();
        _process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
        _provider = new CefHtmlPageProvider(client: new HtmlWorkerClient(_process));
        _decoders = new DecoderRegistry(new ExtensionConfig()) { HtmlPages = _provider };
        _scratch = Path.Combine(Path.GetTempPath(), "beutl-html-clip-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_scratch);
    }

    [TearDown]
    public void TearDown()
    {
        _process?.Dispose();
        if (_scratch is not null && Directory.Exists(_scratch))
        {
            Directory.Delete(_scratch, recursive: true);
        }
    }

    [Test]
    public void A_page_is_put_at_the_time_of_its_element_and_the_rest_of_the_frame_stays_transparent()
    {
        HtmlClip clip = CreateClip("seek-box");

        Render(clip, (renderer, _) =>
        {
            using Bitmap atStart = RenderFrame(renderer, 0);
            using Bitmap half = RenderFrame(renderer, 0.5);
            using Bitmap one = RenderFrame(renderer, 1);

            // The page puts its box at 200 pixels for each second it is seeked to.
            using (Assert.EnterMultipleScope())
            {
                Assert.That(LeftEdge(atStart, 100), Is.EqualTo(0).Within(2));
                Assert.That(LeftEdge(half, 100), Is.EqualTo(100).Within(2));
                Assert.That(LeftEdge(one, 100), Is.EqualTo(200).Within(2));
                foreach (Bitmap frame in new[] { atStart, half, one })
                {
                    Assert.That(
                        Pixel(frame, 390, 10).A,
                        Is.Zero,
                        "Where the page draws nothing, the frame is transparent."
                    );
                    Assert.That(Pixel(frame, 390, 190).A, Is.Zero);
                    Assert.That(Pixel(frame, 5, 10).A, Is.Zero, "Above the box.");
                }

                Assert.That(IsRed(Pixel(atStart, 50, 100)), Is.True);
                Assert.That(IsRed(Pixel(half, 150, 100)), Is.True);
                Assert.That(IsRed(Pixel(one, 250, 100)), Is.True);
            }
        });
    }

    [Test]
    public void The_negative_control_a_page_that_ignores_the_seek_does_not_move_in_the_same_scene()
    {
        // The same page with a seek that does nothing: if the clip drew by anything but the page's own seek, this would
        // still move, and the test above could not tell the difference.
        string folder = CefTestEnvironment.CopyPage("seek-box", Path.Combine(_scratch, "no-seek"));
        string html = File.ReadAllText(Path.Combine(folder, "index.html"));
        const string body = "document.getElementById('box').style.left = (t * 200) + 'px';";
        Assert.That(html, Does.Contain(body));
        File.WriteAllText(Path.Combine(folder, "index.html"), html.Replace(body, string.Empty));
        HtmlClip clip = new() { Source = { Value = HtmlSource.Open(folder) } };

        Render(clip, (renderer, _) =>
        {
            using Bitmap atStart = RenderFrame(renderer, 0);
            using Bitmap half = RenderFrame(renderer, 0.5);
            using Bitmap one = RenderFrame(renderer, 1);

            Assert.That(
                new[] { LeftEdge(atStart, 100), LeftEdge(half, 100), LeftEdge(one, 100) },
                Is.EqualTo(new[] { 0, 0, 0 })
            );
        });
    }

    [Test]
    public void The_variables_of_each_declared_type_are_set_on_the_clip_and_reach_the_page()
    {
        HtmlClip clip = CreateClip("variables-load");
        string path = Path.Combine(CefTestEnvironment.PageFolder("variables-load"), "index.html");
        clip.SyncVariables(HtmlVariableDeclaration.ReadFile(path));

        Render(clip, (renderer, _) =>
        {
            // As declared: a green square of 100 pixels in the corner.
            using Bitmap declared = RenderFrame(renderer, 0);
            Assert.That(
                clip.Variables.Select(v => v.Name.Value),
                Is.EqualTo(new[] { "color", "size", "title", "shape", "visible" })
            );
            using (Assert.EnterMultipleScope())
            {
                AssertNear(Pixel(declared, 50, 50), Color.FromRgb(0, 255, 0));
                Assert.That(Pixel(declared, 150, 50).A, Is.Zero);
                Assert.That(Pixel(declared, 2, 2).A, Is.EqualTo(255), "A square has its corner.");
            }

            Variable<HtmlColorVariable>(clip, "color").Value.Value = Colors.Red;
            Variable<HtmlNumberVariable>(clip, "size").Value.Value = 150;
            Variable<HtmlTextVariable>(clip, "shape").Value.Value = "round";
            using Bitmap changed = RenderFrame(renderer, 0);
            using (Assert.EnterMultipleScope())
            {
                AssertNear(Pixel(changed, 75, 75), Color.FromRgb(255, 0, 0));
                Assert.That(Pixel(changed, 125, 75).A, Is.EqualTo(255), "The box is 150 pixels wide now.");
                Assert.That(Pixel(changed, 2, 2).A, Is.Zero, "A round box has no corner.");
            }

            Variable<HtmlBooleanVariable>(clip, "visible").Value.Value = false;
            using Bitmap hidden = RenderFrame(renderer, 0);
            Assert.That(Pixel(hidden, 50, 50).A, Is.Zero);
        });
    }

    [Test]
    public void A_variable_that_is_keyframed_moves_with_the_clip_time()
    {
        HtmlClip clip = CreateClip("variables-load");
        clip.SyncVariables(
            HtmlVariableDeclaration.ReadFile(
                Path.Combine(CefTestEnvironment.PageFolder("variables-load"), "index.html")
            )
        );
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(
            new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.Zero },
                Value = { Value = 50f },
                Easing = { Value = new LinearEasing() },
            },
            out _
        );
        animation.KeyFrames.Add(
            new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.FromSeconds(1) },
                Value = { Value = 150f },
                Easing = { Value = new LinearEasing() },
            },
            out _
        );
        Variable<HtmlNumberVariable>(clip, "size").Value.SetKeyFrameAnimation(animation);

        Render(clip, (renderer, _) =>
        {
            using Bitmap atStart = RenderFrame(renderer, 0);
            using Bitmap half = RenderFrame(renderer, 0.5);
            using Bitmap one = RenderFrame(renderer, 1);

            // The page reads its variables as it loads, and the clip loads it again for a frame whose values differ.
            using (Assert.EnterMultipleScope())
            {
                Assert.That(RightEdge(atStart, 10), Is.EqualTo(50).Within(2));
                Assert.That(RightEdge(half, 10), Is.EqualTo(100).Within(2));
                Assert.That(RightEdge(one, 10), Is.EqualTo(150).Within(2));
            }
        });
    }

    // The length of the page comes from a variable (#5805): a clip whose variable was changed is as long as the page says for the new
    // value, once it has been drawn with it, and the page still says its own for the value that it had.
    [Test]
    public void The_original_length_of_a_clip_follows_the_variable_that_the_length_of_its_page_comes_from()
    {
        HtmlClip clip = CreateClip("variables-duration");
        clip.SyncVariables(
            HtmlVariableDeclaration.ReadFile(
                Path.Combine(CefTestEnvironment.PageFolder("variables-duration"), "index.html")
            )
        );

        Render(clip, (renderer, _) =>
        {
            using Bitmap declared = RenderFrame(renderer, 0);
            double asDeclared = OriginalSeconds(clip);

            Variable<HtmlNumberVariable>(clip, "seconds").Value.Value = 6;
            double beforeDrawing = OriginalSeconds(clip);
            using Bitmap longer = RenderFrame(renderer, 0);
            double asChanged = OriginalSeconds(clip);

            Variable<HtmlNumberVariable>(clip, "seconds").Value.Value = 2;
            using Bitmap back = RenderFrame(renderer, 0);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(asDeclared, Is.EqualTo(2).Within(1e-6), "the default of the variable");
                Assert.That(
                    beforeDrawing,
                    Is.EqualTo(2).Within(1e-6),
                    "the clip has not been drawn with the new value yet"
                );
                Assert.That(asChanged, Is.EqualTo(6).Within(1e-6), "the value that the page was drawn with");
                Assert.That(OriginalSeconds(clip), Is.EqualTo(2).Within(1e-6), "back to the first value");
                Assert.That(clip.RenderError, Is.Null);
            }
        });
    }

    private double OriginalSeconds(HtmlClip clip) =>
        clip.TryGetOriginalDuration(out MediaTime length, _decoders) ? length.ToSeconds() : double.NaN;

    [Test]
    public void A_variable_that_is_linked_to_a_scene_input_follows_it()
    {
        HtmlClip clip = CreateClip("variables-load");
        clip.SyncVariables(
            HtmlVariableDeclaration.ReadFile(
                Path.Combine(CefTestEnvironment.PageFolder("variables-load"), "index.html")
            )
        );
        var holder = new RectShape { Width = { Value = 120 } };
        var input = new SceneInput { Name = { Value = "Size" } };
        input.PropertyNames.Add(nameof(RectShape.Width));
        input.Holder.Value = holder;
        Variable<HtmlNumberVariable>(clip, "size").Value.Expression = new ReferenceExpression<float>(
            holder.Id.Value,
            nameof(RectShape.Width)
        );

        Render(clip, (renderer, scene) =>
        {
            scene.Inputs.Add(input);
            using Bitmap first = RenderFrame(renderer, 0);
            holder.Width.Value = 80;
            using Bitmap second = RenderFrame(renderer, 0);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(RightEdge(first, 10), Is.EqualTo(120).Within(2));
                Assert.That(RightEdge(second, 10), Is.EqualTo(80).Within(2));
            }
        });
    }

    [Test]
    public void A_page_asks_for_the_density_the_output_has()
    {
        HtmlClip clip = CreateClip("seek-box");

        Render(
            clip,
            (renderer, _) =>
            {
                using Bitmap half = RenderFrame(renderer, 0.5);

                // The page is 400 by 200 pixels of CSS, drawn at twice the density: the box is twice as far, and as wide.
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(half.Width, Is.EqualTo(SceneWidth * 2));
                    Assert.That(LeftEdge(half, 200), Is.EqualTo(200).Within(3));
                    Assert.That(IsRed(Pixel(half, 300, 200)), Is.True);
                }
            },
            renderScale: 2f
        );
    }

    [Test]
    public void Killing_the_worker_during_a_render_does_not_end_the_host_and_the_next_frame_is_drawn()
    {
        HtmlClip clip = CreateClip("seek-box");

        Render(clip, (renderer, _) =>
        {
            using Bitmap before = RenderFrame(renderer, 0.5);
            Assert.That(clip.RenderError, Is.Null);
            int generation = _process.Generation;

            int pid = _process.ProcessId;
            Assert.That(pid, Is.GreaterThan(0));
            using (Process worker = Process.GetProcessById(pid))
            {
                worker.Kill(entireProcessTree: true);
                worker.WaitForExit();
            }

            // The frame that needed the worker is empty, the clip says why, and nothing else went wrong.
            using Bitmap failed = RenderFrame(renderer, 1);
            string? error = clip.RenderError;
            using Bitmap recovered = RenderFrame(renderer, 1.5);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(LeftEdge(before, 100), Is.EqualTo(100).Within(2));
                Assert.That(CountRed(failed), Is.Zero);
                Assert.That(error, Is.Not.Null.And.Not.Empty);
                Assert.That(LeftEdge(recovered, 100), Is.EqualTo(300).Within(2));
                Assert.That(clip.RenderError, Is.Null, "The clip draws again, so it no longer reports the failure.");
                Assert.That(_process.Generation, Is.GreaterThan(generation), "A new worker was started.");
            }
        });
    }

    [Test]
    public void Killing_the_worker_in_the_middle_of_a_frame_ends_that_frame_and_the_next_one_is_drawn()
    {
        // The page's seek never settles after half a second, so the frame at 1 s is in the worker when it is killed.
        HtmlClip clip = CreateClip("slow-seek");

        Render(clip, (renderer, _) =>
        {
            using Bitmap first = RenderFrame(renderer, 0.1);
            Assert.That(clip.RenderError, Is.Null);
            int pid = _process.ProcessId;
            Task killer = Task.Run(async () =>
            {
                await Task.Delay(1000);
                using Process worker = Process.GetProcessById(pid);
                worker.Kill(entireProcessTree: true);
                await worker.WaitForExitAsync();
            });

            var watch = Stopwatch.StartNew();
            using Bitmap hung = RenderFrame(renderer, 1);
            watch.Stop();
            string? error = clip.RenderError;
            killer.Wait();
            using Bitmap next = RenderFrame(renderer, 0.2);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    watch.Elapsed,
                    Is.GreaterThan(TimeSpan.FromMilliseconds(800)).And.LessThan(TimeSpan.FromSeconds(20)),
                    "The frame waited for the page until the worker was gone, and no longer."
                );
                Assert.That(error, Is.Not.Null.And.Not.Empty);
                Assert.That(Pixel(hung, 5, 5).A, Is.Zero);
                Assert.That(
                    clip.RenderError,
                    Is.Null,
                    "The frame after the kill was drawn by a worker that was started again."
                );
            }
        });
    }

    [Test]
    public async Task A_one_second_export_holds_the_frames_of_the_page()
    {
        HtmlClip clip = CreateClip("seek-box");
        var frames = new List<(int Edge, int Red, int Alpha)>();
        var watch = new Stopwatch();

        await RenderForExportAsync(clip, async scene =>
        {
            using ExportMediaProviders providers = ExportMediaProviders.Create(
                scene,
                FontManager(),
                videoEnabled: true,
                audioEnabled: false,
                renderScale: 1f,
                new Rational(30),
                44100,
                AudioChannelLayout.Stereo,
                _decoders,
                onFrameRendered: null,
                sdrOutputColorSpace: null
            );
            long count = providers.FrameProvider.FrameCount;
            watch.Start();
            for (long i = 0; i < count; i++)
            {
                using Bitmap? frame = await providers.FrameProvider.ReadNextFrame();
                Assert.That(frame, Is.Not.Null);
                using Bitmap unpremultiplied = frame!.Convert(
                    BitmapColorType.Bgra8888,
                    BitmapAlphaType.Unpremul,
                    BitmapColorSpace.Srgb
                );
                frames.Add(
                    (LeftEdge(unpremultiplied, 100), CountRed(unpremultiplied), Pixel(unpremultiplied, 390, 10).A)
                );
            }

            watch.Stop();
            TestContext.Progress.WriteLine(
                $"Exported {count} frames of an HTML clip in {watch.Elapsed.TotalMilliseconds:0} ms ({watch.Elapsed.TotalMilliseconds / count:0.0} ms a frame)"
            );
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(frames, Has.Count.EqualTo(30));
            Assert.That(frames[0].Edge, Is.EqualTo(0).Within(2));
            Assert.That(frames[15].Edge, Is.EqualTo(100).Within(2));
            Assert.That(frames[29].Edge, Is.EqualTo(193).Within(2));
            Assert.That(frames.Select(f => f.Edge), Is.Ordered, "The box moves on every frame.");
            Assert.That(frames.Select(f => f.Edge).Distinct().Count(), Is.EqualTo(30));
            Assert.That(
                frames.All(f => f.Red > 0 && f.Alpha == 0),
                Is.True,
                "Every frame has the box, and nothing else."
            );
        }
    }

    // The page throws in its seek after half a second and writes an error to the console in every seek, and neither stops the clip.
    [Test]
    public void A_clip_says_what_the_page_reported_while_the_browser_drew_the_frame_it_shows()
    {
        HtmlClip clip = CreateClip("errors");

        Render(clip, (renderer, _) =>
        {
            using Bitmap quiet = RenderFrame(renderer, 0.25);
            IReadOnlyList<string> early = clip.RenderWarnings;
            using Bitmap thrown = RenderFrame(renderer, 0.75);
            IReadOnlyList<string> late = clip.RenderWarnings;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(early, Has.Some.EqualTo("console: the page complains"));
                Assert.That(early, Has.None.Contain("seek threw"), "the seek did not throw at 0.25");
                Assert.That(late, Has.Some.EqualTo("console: the page complains"));
                Assert.That(late, Has.Some.StartsWith("seek threw: Error: seek went wrong"));
                Assert.That(clip.RenderError, Is.Null, "the page was drawn all the same");
                Assert.That(IsRed(Pixel(quiet, 50, 50)), Is.True);
                Assert.That(IsRed(Pixel(thrown, 50, 50)), Is.True);
            }
        });
    }

    // The page's script does not parse, so it never defines the contract. Both what it broke on and what it is missing are said by the
    // clip that shows the frame of the page, and not by the frame at the next time.
    [Test]
    public void A_clip_says_what_the_page_reported_while_it_loaded_with_the_first_frame_and_not_the_next()
    {
        string folder = Path.Combine(_scratch, "load-syntax-error");
        Directory.CreateDirectory(folder);
        File.WriteAllText(
            Path.Combine(folder, "index.html"),
            """
            <!doctype html>
            <html>
            <head><meta charset="utf-8"><style>html, body { margin: 0; background: transparent; }</style></head>
            <body>
            <div id="box" style="position:absolute;left:0;top:0;width:100px;height:100px;background:#f00"></div>
            <script>
              function broken( {
            </script>
            </body>
            </html>
            """
        );
        HtmlClip clip = new() { Source = { Value = HtmlSource.Open(folder) } };

        Render(clip, (renderer, _) =>
        {
            using Bitmap first = RenderFrame(renderer, 0);
            IReadOnlyList<string> drawn = clip.RenderWarnings;
            using Bitmap second = RenderFrame(renderer, 0.5);
            IReadOnlyList<string> later = clip.RenderWarnings;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(drawn, Has.Some.StartsWith("console: Uncaught SyntaxError"));
                Assert.That(drawn, Has.Some.Contain("(index.html:"));
                Assert.That(drawn, Has.Some.Contain("window.__hf"));
                Assert.That(drawn, Has.None.Contain("hc-"));
                Assert.That(drawn, Has.None.Contain(".invalid"));
                Assert.That(later, Is.Empty, "the load warnings are said with the first frame only");
                Assert.That(clip.RenderError, Is.Null);
                Assert.That(IsRed(Pixel(first, 50, 50)), Is.True);
                Assert.That(IsRed(Pixel(second, 50, 50)), Is.True);
            }
        });
    }

    // The picture of the page is the same at every time, so the browser says that it is as it was: the frame before stands for the later
    // times, except where the seek reported something, which only a frame of that time can say, and the frame after that must not say it
    // again at a time when the seek did not throw.
    [Test]
    public void A_page_that_looks_the_same_says_what_it_reported_at_the_time_it_reported_it_and_not_at_the_others()
    {
        HtmlClip clip = CreateClip("throws-late");

        Render(clip, (renderer, _) =>
        {
            RenderFrame(renderer, 0.2).Dispose();
            IReadOnlyList<string> drawn = clip.RenderWarnings;
            RenderFrame(renderer, 0.4).Dispose();
            IReadOnlyList<string> asItWas = clip.RenderWarnings;
            RenderFrame(renderer, 0.8).Dispose();
            IReadOnlyList<string> thrown = clip.RenderWarnings;
            RenderFrame(renderer, 0.3).Dispose();
            IReadOnlyList<string> back = clip.RenderWarnings;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(drawn, Is.Empty);
                Assert.That(asItWas, Is.Empty, "the seek did not throw at 0.4");
                Assert.That(
                    thrown,
                    Has.Some.StartsWith("seek threw: Error: seek went wrong"),
                    "the seek threw at 0.8, and the page looks as it did"
                );
                Assert.That(
                    back,
                    Is.Empty,
                    "the seek did not throw at 0.3, and the frame of 0.8 must not say that it did"
                );
                Assert.That(clip.RenderError, Is.Null);
            }
        });
    }

    // The first answer to the frame of 0.8 says that the page is as it was and has the report; the draw that follows it has none. The clip
    // that shows the frame says what the page reported.
    [Test]
    public void A_page_that_reports_once_at_a_time_is_said_by_the_clip_that_shows_the_frame()
    {
        HtmlClip clip = CreateClip("throws-once");

        Render(clip, (renderer, _) =>
        {
            RenderFrame(renderer, 0.2).Dispose();
            IReadOnlyList<string> drawn = clip.RenderWarnings;
            RenderFrame(renderer, 0.8).Dispose();
            IReadOnlyList<string> thrown = clip.RenderWarnings;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(drawn, Is.Empty);
                Assert.That(thrown, Has.Some.StartsWith("seek threw: Error: seek went wrong"));
                Assert.That(clip.RenderError, Is.Null);
            }
        });
    }

    private HtmlClip CreateClip(string page) =>
        new() { Source = { Value = HtmlSource.Open(CefTestEnvironment.PageFolder(page)) } };

    private static T Variable<T>(HtmlClip clip, string name)
        where T : HtmlVariable => clip.Variables.OfType<T>().Single(v => v.Name.Value == name);

    private static FontManager FontManager()
    {
        var configuration = new FontConfig();
        configuration.FontDirectories.Clear();
        return new FontManager(configuration);
    }

    private void Render(HtmlClip clip, Action<SceneRenderer, Scene> run, float renderScale = 1f)
    {
        RenderThread
            .Dispatcher.InvokeAsync(() =>
            {
                Scene scene = CreateScene(clip, ElementStart, 4);
                using var renderer = new SceneRenderer(
                    scene,
                    new SceneRenderServices(FontManager(), _decoders),
                    RenderIntent.Preview,
                    renderScale
                );
                run(renderer, scene);
            })
            .GetAwaiter()
            .GetResult();
    }

    private async Task RenderForExportAsync(HtmlClip clip, Func<Scene, Task> run)
    {
        Scene scene = CreateScene(clip, 0, 1);
        scene.Duration.Value = MediaTime.FromSeconds(1);
        await run(scene);
    }

    private static Scene CreateScene(HtmlClip clip, double start, double length)
    {
        // Under an application, as in the editor: the clip takes the element's time range once the tree is attached.
        var project = new Project();
        _ = new BeutlApplication { Projects = { project } };
        var scene = new Scene(SceneWidth, SceneHeight, "HTML");
        project.Items.Add(scene);
        var element = new Element
        {
            Start = { Value = MediaTime.FromSeconds(start) },
            Length = { Value = MediaTime.FromSeconds(length) },
        };
        element.AddObject(clip);
        scene.Children.Add(element);
        return scene;
    }

    private static Bitmap RenderFrame(SceneRenderer renderer, double localTime)
    {
        renderer.Render(renderer.Compositor.EvaluateGraphics(MediaTime.FromSeconds(ElementStart + localTime)));
        using Bitmap frame = renderer.Snapshot();
        return frame.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Unpremul, BitmapColorSpace.Srgb);
    }

    private static Color Pixel(Bitmap bitmap, int x, int y)
    {
        var pixel = bitmap.GetRow<Bgra8888>(y)[x];
        return Color.FromArgb(pixel.A, pixel.R, pixel.G, pixel.B);
    }

    private static bool IsRed(Color color) => color.A > 200 && color.R > 200 && color.G < 60 && color.B < 60;

    /// <summary>The first pixel of a row that is red, or -1.</summary>
    private static int LeftEdge(Bitmap bitmap, int y)
    {
        for (int x = 0; x < bitmap.Width; x++)
        {
            if (IsRed(Pixel(bitmap, x, y)))
            {
                return x;
            }
        }

        return -1;
    }

    /// <summary>One past the last opaque pixel of a row, counted from the left, or -1.</summary>
    private static int RightEdge(Bitmap bitmap, int y)
    {
        for (int x = bitmap.Width - 1; x >= 0; x--)
        {
            if (Pixel(bitmap, x, y).A > 128)
            {
                return x + 1;
            }
        }

        return -1;
    }

    private static int CountRed(Bitmap bitmap)
    {
        int count = 0;
        for (int y = 0; y < bitmap.Height; y += 4)
        {
            for (int x = 0; x < bitmap.Width; x += 4)
            {
                if (IsRed(Pixel(bitmap, x, y)))
                {
                    count++;
                }
            }
        }

        return count;
    }

    // The scene composes in linear light and converts back, which leaves the colors a step off.
    private static void AssertNear(Color actual, Color expected, int tolerance = 3)
    {
        Assert.That(
            Math.Abs(actual.A - expected.A) <= tolerance
                && Math.Abs(actual.R - expected.R) <= tolerance
                && Math.Abs(actual.G - expected.G) <= tolerance
                && Math.Abs(actual.B - expected.B) <= tolerance,
            $"Expected {expected} (within {tolerance}) but was {actual}"
        );
    }
}
