extern alias CefWorker;

using System.Runtime.InteropServices;
using Beutl.Configuration;
using Beutl.FFmpegIpc.Protocol;
using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Html;
using Beutl.Media.Pixel;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using CefWorker::Beutl.CefWorker.Hosting;

namespace Beutl.Html.Tests;

/// <summary>
/// The frames of a page as textures of the GPU: they reach the renderer without being read into memory, they draw the pixels that the
/// same frames draw from memory, and a page whose texture fails goes on with pixels.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class HtmlSharedTextureTests
{
    private const int SceneWidth = 400;
    private const int SceneHeight = 200;
    private const double ElementStart = 2;

    private readonly List<HtmlWorkerProcess> _processes = [];
    private string? _failureBefore;
    private string? _logBefore;

    [SetUp]
    public void SetUp()
    {
        CefTestEnvironment.RequireRenderer();
        // The worker is started by the first page, so a variable set by a test is the worker's.
        _failureBefore = Environment.GetEnvironmentVariable(SharedTextureExporters.TestFailureVariable);
        _logBefore = Environment.GetEnvironmentVariable(SharedTextureExporters.TestExportLogVariable);
    }

    [TearDown]
    public void TearDown()
    {
        foreach (HtmlWorkerProcess process in _processes)
        {
            process.Dispose();
        }

        _processes.Clear();
        Environment.SetEnvironmentVariable(SharedTextureExporters.TestFailureVariable, _failureBefore);
        Environment.SetEnvironmentVariable(SharedTextureExporters.TestExportLogVariable, _logBefore);
    }

    // A worker of its own: the failure a test asks for is the environment of the worker that starts after it is set.
    private CefHtmlPageProvider CreateProvider(bool textures)
    {
        var process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
        _processes.Add(process);
        return new CefHtmlPageProvider(client: new HtmlWorkerClient(process)) { UseSharedTextures = textures };
    }

    private static HtmlPageRequest Request(string page, int width = SceneWidth, int height = SceneHeight) =>
        new(CefTestEnvironment.PageFolder(page), "index.html", width, height);

    // The renderer opens the textures of some systems (Windows: as images of its Vulkan device) on the render thread only, so a test that
    // asks a page for frames as the renderer does asks from there.
    private static void OnRenderThread(Action action) =>
        RenderThread.Dispatcher.InvokeAsync(action).GetAwaiter().GetResult();

    /// <summary>
    /// Skips where this system does not hand over textures, or has no GPU to open them on, and says so; it is what the other systems keep
    /// the memory path for. Where it does, a page that comes back with pixels is a failure of the texture path, which the tests that
    /// follow report: it is not a reason to skip.
    /// </summary>
    private static void RequireTextures()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsWindows())
        {
            Assert.Ignore(
                "This system hands the browser's frames over in memory: the worker shares textures on macOS and Windows only."
            );
        }

        TestGpu.RequireAnyDevice();
    }

    [Test]
    public void A_page_opened_for_textures_hands_over_its_frames_as_textures()
    {
        RequireTextures();
        CefHtmlPageProvider provider = CreateProvider(textures: true);

        OnRenderThread(() =>
        {
            using IHtmlPage page = provider.Open(Request("seek-box"), CancellationToken.None);
            using HtmlFrame frame = page.RenderFrame(0.5, "{}", CancellationToken.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(frame.IsTexture, Is.True);
                Assert.That(frame.Bitmap, Is.Null, "A texture has no pixels in memory.");
                Assert.That(frame.PixelWidth, Is.EqualTo(SceneWidth));
                Assert.That(frame.PixelHeight, Is.EqualTo(SceneHeight));
                Assert.That(frame.ByteCount, Is.GreaterThanOrEqualTo(SceneWidth * SceneHeight * 4L));
            }
        });
    }

    [Test]
    public void The_negative_control_a_page_opened_without_textures_gives_pixels_in_memory()
    {
        CefHtmlPageProvider provider = CreateProvider(textures: false);

        using IHtmlPage page = provider.Open(Request("seek-box"), CancellationToken.None);
        using HtmlFrame frame = page.RenderFrame(0.5, "{}", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(frame.IsTexture, Is.False);
            Assert.That(frame.Bitmap, Is.Not.Null);
            Assert.That(frame.Bitmap!.Width, Is.EqualTo(SceneWidth));
        }
    }

    [Test]
    public void A_thread_that_cannot_open_the_textures_of_the_system_gets_pixels_and_the_page_keeps_asking_for_textures()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Ignore("Only Windows opens its textures on the render thread alone.");
        }

        RequireTextures();
        CefHtmlPageProvider provider = CreateProvider(textures: true);

        using IHtmlPage page = provider.Open(Request("seek-box"), CancellationToken.None);
        // This is not the render thread, so the frame is pixels; it is no failure of the textures, and the page asks for them again where it can.
        using (HtmlFrame here = page.RenderFrame(0.5, "{}", CancellationToken.None))
        {
            Assert.That(here.IsTexture, Is.False);
        }

        OnRenderThread(() =>
        {
            using HtmlFrame there = page.RenderFrame(0.75, "{}", CancellationToken.None);
            Assert.That(there.IsTexture, Is.True);
        });
    }

    [Test]
    public void A_texture_frame_draws_the_pixels_that_the_same_frame_draws_from_memory()
    {
        RequireTextures();
        var textured = new RecordingProvider(CreateProvider(textures: true));
        var inMemory = new RecordingProvider(CreateProvider(textures: false));

        // A time that comes again is the frame the service still has: the texture is drawn a second time, and the one that follows it
        // has been drawn after other frames in between.
        double[] times = [0, 0.25, 0.5, 0.5, 1, 1.5, 0.5, 0];
        Bitmap[] fromTextures = RenderAll(textured, times);
        Bitmap[] fromMemory = RenderAll(inMemory, times);
        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(textured.Frames, Is.Not.Empty);
                Assert.That(textured.Frames, Has.All.True, "Every frame the renderer drew was a texture.");
                Assert.That(inMemory.Frames, Is.Not.Empty);
                Assert.That(inMemory.Frames, Has.None.True, "The control draws from memory.");
                Assert.That(
                    textured.Frames,
                    Has.Count.LessThan(times.Length),
                    "A frame that comes again is drawn from the one the service kept."
                );
            }

            for (int i = 0; i < times.Length; i++)
            {
                (int largest, int position) = LargestDifference(fromTextures[i], fromMemory[i]);
                TestContext.Out.WriteLine($"{times[i]} s: the texture and memory frames differ by at most {largest}");
                Assert.That(
                    largest,
                    Is.LessThanOrEqualTo(2),
                    $"The frames at {times[i]} s differ by {largest} at pixel {position}."
                );
                // A frame that is empty on both sides would agree as well: the box is where the page puts it.
                Assert.That(
                    Opaque(fromTextures[i]),
                    Is.GreaterThan(0),
                    $"The texture frame at {times[i]} s draws something."
                );
            }
        }
        finally
        {
            foreach (Bitmap bitmap in fromTextures.Concat(fromMemory))
            {
                bitmap.Dispose();
            }
        }
    }

    [Test]
    public void A_texture_that_cannot_be_made_is_replaced_by_the_pixels_of_the_frame_and_the_page_goes_on()
    {
        RequireTextures();
        Environment.SetEnvironmentVariable(SharedTextureExporters.TestFailureVariable, "export");
        CefHtmlPageProvider provider = CreateProvider(textures: true);
        CefHtmlPageProvider control = CreateProvider(textures: false);

        using IHtmlPage page = provider.Open(Request("seek-box"), CancellationToken.None);
        using IHtmlPage reference = control.Open(Request("seek-box"), CancellationToken.None);
        OnRenderThread(() =>
        {
            foreach (double time in new[] { 0.25, 0.5, 1 })
            {
                using HtmlFrame frame = page.RenderFrame(time, "{}", CancellationToken.None);
                using Bitmap expected = reference.Render(time, "{}", CancellationToken.None);

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(frame.IsTexture, Is.False, $"The texture of the frame at {time} s could not be made.");
                    Assert.That(frame.Bitmap, Is.Not.Null);
                    Assert.That(
                        LargestDifference(frame.Bitmap!, expected).Largest,
                        Is.Zero,
                        $"The pixels of the frame at {time} s are those of the memory path."
                    );
                    Assert.That(Opaque(frame.Bitmap!), Is.GreaterThan(0));
                }
            }
        });
    }

    [Test]
    public void A_texture_that_the_renderer_cannot_open_is_replaced_by_the_pixels_of_the_frame_and_the_page_goes_on()
    {
        RequireTextures();
        Environment.SetEnvironmentVariable(SharedTextureExporters.TestFailureVariable, "unopenable");
        CefHtmlPageProvider provider = CreateProvider(textures: true);
        CefHtmlPageProvider control = CreateProvider(textures: false);

        using IHtmlPage page = provider.Open(Request("seek-box"), CancellationToken.None);
        using IHtmlPage reference = control.Open(Request("seek-box"), CancellationToken.None);
        OnRenderThread(() =>
        {
            foreach (double time in new[] { 0.25, 0.5, 1 })
            {
                using HtmlFrame frame = page.RenderFrame(time, "{}", CancellationToken.None);
                using Bitmap expected = reference.Render(time, "{}", CancellationToken.None);

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(frame.IsTexture, Is.False, $"The texture of the frame at {time} s cannot be opened.");
                    Assert.That(frame.Bitmap, Is.Not.Null);
                    Assert.That(
                        LargestDifference(frame.Bitmap!, expected).Largest,
                        Is.Zero,
                        $"The pixels of the frame at {time} s are those of the memory path."
                    );
                }
            }
        });
    }

    // The page throws the first time it is put at a time and not the second. The draw that made the texture saw it, and the draw that reads the
    // pixels instead, because the texture could not be opened, is the second: the frame says what the first saw.
    [Test]
    public void A_texture_that_the_renderer_cannot_open_does_not_cost_the_frame_what_the_page_reported_while_it_was_drawn()
    {
        RequireTextures();
        Environment.SetEnvironmentVariable(SharedTextureExporters.TestFailureVariable, "unopenable");
        CefHtmlPageProvider provider = CreateProvider(textures: true);

        using IHtmlPage page = provider.Open(Request("throws-once"), CancellationToken.None);
        OnRenderThread(() =>
        {
            using HtmlFrame frame = page.RenderFrame(0.75, "{}", CancellationToken.None);
            using HtmlFrame again = page.RenderFrame(0.75, "{}", CancellationToken.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(frame.IsTexture, Is.False, "The texture of the frame cannot be opened.");
                Assert.That(frame.Warnings, Has.Some.Contain("seek went wrong"));
                Assert.That(
                    again.Warnings,
                    Is.Empty,
                    "The page reports once at a time, and the frame above is the only one that says it."
                );
            }
        });
    }

    [Test]
    public void A_frame_is_copied_once_for_each_time_the_page_is_asked_for_and_the_frames_before_it_are_not_kept()
    {
        RequireTextures();
        string log = Path.Combine(Path.GetTempPath(), $"beutl-shared-textures-{Guid.NewGuid():N}.log");
        try
        {
            // The worker starts with the first page, so it is the one that notes what it is asked for.
            Environment.SetEnvironmentVariable(SharedTextureExporters.TestExportLogVariable, log);
            CefHtmlPageProvider provider = CreateProvider(textures: true);
            double[] times = [0.25, 0.5, 0.75, 1, 1.25, 1.5];
            OnRenderThread(() =>
            {
                // This page draws on every begin frame, so the begin frames that run before the frame that is waited for deliver frames too.
                using IHtmlPage page = provider.Open(Request("animating"), CancellationToken.None);
                foreach (double time in times)
                {
                    using HtmlFrame frame = page.RenderFrame(time, "{}", CancellationToken.None);
                    Assert.That(frame.IsTexture, Is.True, $"The frame at {time} s is a texture.");
                }
            });

            string[] noted = File.Exists(log) ? File.ReadAllLines(log) : [];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    noted.Count(line => line == "export"),
                    Is.EqualTo(times.Length),
                    "A copy, on the GPU, for each frame that was asked for. The begin frames that run before it are lent and gone: copying them makes a texture for nothing."
                );
                Assert.That(noted.Count(line => line == "read"), Is.Zero, "No frame had to be read into memory.");
            }
        }
        finally
        {
            File.Delete(log);
        }
    }

    [Test]
    public void A_texture_that_is_not_there_is_not_opened()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                HtmlFrame.FromSharedTexture(
                    new HtmlSharedTexture(HtmlSharedTextureKind.IOSurface, uint.MaxValue, 16, 16, 64)
                ),
                Is.Null
            );
            Assert.That(
                HtmlFrame.FromSharedTexture(new HtmlSharedTexture(HtmlSharedTextureKind.Win32Handle, 0, 16, 16, 64)),
                Is.Null
            );
        }
    }

    [Test]
    public void The_texture_handle_in_the_answer_to_a_frame_that_nobody_waits_for_any_more_is_closed()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Ignore(
                "Only Windows gives the host a handle of its own for a texture; a macOS surface is looked up by its id."
            );
        }

        // A handle of this process, as the worker gives one for a frame, here of a frame whose render was cancelled (a pause stops the
        // frames in flight) so that its answer reaches nobody.
        using var stand = new EventWaitHandle(false, EventResetMode.ManualReset);
        nint current = GetCurrentProcess();
        Assert.That(
            DuplicateHandle(
                current,
                stand.SafeWaitHandle.DangerousGetHandle(),
                current,
                out nint handle,
                0,
                0,
                DuplicateSameAccess
            ),
            Is.Not.Zero
        );
        using var process = new HtmlWorkerProcess(() => null, AppContext.BaseDirectory);
        var answer = new HtmlRenderFrameResponse
        {
            PageId = 1,
            SharedTexture = new HtmlSharedTextureDescription
            {
                Handle = (ulong)handle,
                Width = 16,
                Height = 16,
                RowBytes = 64,
            },
        };

        process.OnDroppedResponse(null!, IpcMessage.Create(1, MessageType.RenderHtmlFrameResult, answer));

        Assert.That(
            GetHandleInformation(handle, out _),
            Is.Zero,
            "The handle that no frame took over is closed, and its texture goes."
        );
    }

    private const uint DuplicateSameAccess = 2;

    [DllImport("kernel32", ExactSpelling = true)]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32", ExactSpelling = true)]
    private static extern int DuplicateHandle(
        nint sourceProcess,
        nint source,
        nint targetProcess,
        out nint target,
        uint access,
        int inherit,
        uint options
    );

    [DllImport("kernel32", ExactSpelling = true)]
    private static extern int GetHandleInformation(nint handle, out uint flags);

    // ---- the renderer ----

    private static Bitmap[] RenderAll(IHtmlPageProvider provider, double[] times)
    {
        var frames = new Bitmap[times.Length];
        RenderThread
            .Dispatcher.InvokeAsync(() =>
            {
                var project = new Project();
                _ = new BeutlApplication { Projects = { project } };
                var scene = new Scene(SceneWidth, SceneHeight, "HTML");
                project.Items.Add(scene);
                var clip = new HtmlClip
                {
                    Source = { Value = HtmlSource.Open(CefTestEnvironment.PageFolder("seek-box")) },
                };
                var element = new Element
                {
                    Start = { Value = MediaTime.FromSeconds(ElementStart) },
                    Length = { Value = MediaTime.FromSeconds(4) },
                };
                element.AddObject(clip);
                scene.Children.Add(element);
                var fonts = new FontConfig();
                fonts.FontDirectories.Clear();
                var decoders = new DecoderRegistry(new ExtensionConfig()) { HtmlPages = provider };
                using var renderer = new SceneRenderer(
                    scene,
                    new SceneRenderServices(new FontManager(fonts), decoders),
                    RenderIntent.Preview,
                    1f
                );
                for (int i = 0; i < times.Length; i++)
                {
                    renderer.Render(
                        renderer.Compositor.EvaluateGraphics(MediaTime.FromSeconds(ElementStart + times[i]))
                    );
                    using Bitmap snapshot = renderer.Snapshot();
                    frames[i] = snapshot.Convert(
                        BitmapColorType.Bgra8888,
                        BitmapAlphaType.Premul,
                        BitmapColorSpace.Srgb
                    );
                }
            })
            .GetAwaiter()
            .GetResult();
        return frames;
    }

    private static (int Largest, int Position) LargestDifference(Bitmap a, Bitmap b)
    {
        Assert.That((a.Width, a.Height), Is.EqualTo((b.Width, b.Height)));
        int largest = 0;
        int position = -1;
        for (int y = 0; y < a.Height; y++)
        {
            ReadOnlySpan<byte> rowA = a.GetRow(y);
            ReadOnlySpan<byte> rowB = b.GetRow(y);
            for (int i = 0; i < rowA.Length; i++)
            {
                int difference = Math.Abs(rowA[i] - rowB[i]);
                if (difference > largest)
                {
                    largest = difference;
                    position = (y * a.Width) + (i / 4);
                }
            }
        }

        return (largest, position);
    }

    private static int Opaque(Bitmap bitmap)
    {
        int count = 0;
        for (int y = 0; y < bitmap.Height; y++)
        {
            foreach (Bgra8888 pixel in bitmap.GetRow<Bgra8888>(y))
            {
                if (pixel.A > 0)
                {
                    count++;
                }
            }
        }

        return count;
    }

    /// <summary>Hands pages over as the provider gives them, and notes whether each frame was a texture.</summary>
    private sealed class RecordingProvider(IHtmlPageProvider inner) : IHtmlPageProvider
    {
        private readonly List<bool> _frames = [];

        public IReadOnlyList<bool> Frames
        {
            get
            {
                lock (_frames)
                {
                    return [.. _frames];
                }
            }
        }

        public IHtmlPage Open(HtmlPageRequest request, CancellationToken cancellationToken) =>
            new Page(this, inner.Open(request, cancellationToken));

        private sealed class Page(RecordingProvider owner, IHtmlPage page) : IHtmlPage
        {
            public bool HasFrameContract => page.HasFrameContract;

            public double? Duration => page.Duration;

            public Bitmap Render(double seconds, string? variablesJson, CancellationToken cancellationToken) =>
                page.Render(seconds, variablesJson, cancellationToken);

            public HtmlFrame RenderFrame(double seconds, string? variablesJson, CancellationToken cancellationToken)
            {
                HtmlFrame frame = page.RenderFrame(seconds, variablesJson, cancellationToken);
                lock (owner._frames)
                {
                    owner._frames.Add(frame.IsTexture);
                }

                return frame;
            }

            public void Dispose() => page.Dispose();
        }
    }
}
