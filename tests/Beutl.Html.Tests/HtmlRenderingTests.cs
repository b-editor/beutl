using Beutl.FFmpegIpc.SharedMemory;

namespace Beutl.Html.Tests;

/// <summary>Draws real pages with CEF. They skip, saying so, on a machine where CEF is not installed.</summary>
[TestFixture]
[NonParallelizable]
public class HtmlRenderingTests
{
    private HtmlWorkerProcess _process = null!;
    private HtmlWorkerClient _client = null!;

    [OneTimeSetUp]
    public void StartWorker()
    {
        CefTestEnvironment.RequireRenderer();
        _process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
        _client = new HtmlWorkerClient(_process);
    }

    [OneTimeTearDown]
    public void StopWorker() => _process?.Dispose();

    private Task<HtmlPage> Open(string page, int width = 640, int height = 360, float scale = 1f, string? variables = null)
        => _client.OpenPageAsync(new HtmlPageOptions
        {
            RootDirectory = CefTestEnvironment.PageFolder(page),
            Width = width,
            Height = height,
            DeviceScaleFactor = scale,
            VariablesJson = variables,
            ReadyTimeout = TimeSpan.FromSeconds(20),
            FrameTimeout = TimeSpan.FromSeconds(20),
        });

    [Test]
    public async Task Frames_at_different_times_show_what_the_pages_seek_dictates_and_stay_transparent_elsewhere()
    {
        await using HtmlPage page = await Open("seek-box");

        Assert.That(page.HasFrameContract, Is.True);
        Assert.That(page.Duration, Is.EqualTo(2));
        Assert.That(page.PixelWidth, Is.EqualTo(640));
        Assert.That(page.PixelHeight, Is.EqualTo(360));

        using HtmlPageFrame at0 = await page.RenderAsync(0);
        using HtmlPageFrame atHalf = await page.RenderAsync(0.5);
        using HtmlPageFrame atOne = await page.RenderAsync(1);

        // The red box, 100 by 100, is at 200 pixels per second.
        foreach ((HtmlPageFrame frame, int left) in new[] { (at0, 0), (atHalf, 100), (atOne, 200) })
        {
            FrameAssert.AssertPixel(frame, left + 50, 100, 0, 0, 255, 255);
            Assert.That(FrameAssert.CountOpaque(frame), Is.EqualTo(100 * 100), $"the box at {left}");
            // Where the page draws nothing the frame is transparent, not white.
            Assert.That(FrameAssert.CountTransparent(frame), Is.EqualTo(640 * 360 - 100 * 100), $"the rest at {left}");
        }

        // The box has left where it was, so the frames differ in exactly the pixels the box covered or covers.
        FrameAssert.AssertPixel(at0, 150, 100, 0, 0, 0, 0);
        FrameAssert.AssertPixel(atHalf, 50, 100, 0, 0, 0, 0);
        FrameAssert.AssertPixel(atOne, 150, 100, 0, 0, 0, 0);
        Assert.That(at0.Pixels.Span.SequenceEqual(atHalf.Pixels.Span), Is.False);
        Assert.That(atHalf.Pixels.Span.SequenceEqual(atOne.Pixels.Span), Is.False);
    }

    // An earlier text of a file is drawn in its place, with the pictures beside the file (#6846). The file is not read, and need not be there, and
    // the page need not say how its text is encoded.
    [Test]
    public async Task A_text_is_drawn_in_place_of_the_html_file()
    {
        string folder = CefTestEnvironment.PageFolder("image-seek");
        string text = File.ReadAllText(Path.Combine(folder, "index.html")).Replace("top: 20px", "top: 200px")
            .Replace("<meta charset=\"utf-8\">", "").Replace("window.__hf = {", "document.getElementById('pic').style.left = '\u3042'.length === 1 ? '220px' : '20px';\n  window.__hf = {");
        await using HtmlPage page = await _client.OpenPageAsync(new HtmlPageOptions
        {
            RootDirectory = folder,
            EntryFile = "gone.html",
            EntryText = text,
            Width = 640,
            Height = 360,
            ReadyTimeout = TimeSpan.FromSeconds(20),
            FrameTimeout = TimeSpan.FromSeconds(20),
        });

        using HtmlPageFrame frame = await page.RenderAsync(1);

        FrameAssert.AssertPixel(frame, 260, 240, 255, 0, 0, 255);
        FrameAssert.AssertPixel(frame, 60, 60, 0, 0, 0, 0);
    }

    // The editor owns the page's buffer and the worker opens it. Once the worker has, nothing needs the name, and an editor that
    // crashes with pages open must not leave the buffers behind (#5806).
    [Test]
    [Platform(Exclude = "Win", Reason = "A Windows section has no name to remove: it vanishes with its last handle.")]
    public async Task An_open_page_has_no_name_left_for_its_shared_buffer()
    {
        await using HtmlPage page = await Open("seek-box");

        Assert.That(CanOpenBuffer(page.BufferName), Is.False, "the buffer can still be opened by its name");
        // The two ends go on sharing the pages.
        using HtmlPageFrame frame = await page.RenderAsync(0.5);
        FrameAssert.AssertPixel(frame, 150, 100, 0, 0, 255, 255);
    }

    private static bool CanOpenBuffer(string name)
    {
        try
        {
            SharedMemoryBuffer.Open(name, 1).Dispose();
            return true;
        }
        catch (FileNotFoundException)
        {
            // Neither a POSIX shared memory object nor a backing file has the name.
            return false;
        }
    }

    [Test]
    public async Task Every_frame_of_many_shows_its_own_time_whatever_the_order()
    {
        await using HtmlPage page = await Open("seek-box");
        var random = new Random(5772);

        for (int i = 0; i < 150; i++)
        {
            int step = random.Next(0, 40);
            double seconds = step / 20.0;
            int left = step * 10;
            using HtmlPageFrame frame = await page.RenderAsync(seconds);

            FrameAssert.AssertPixel(frame, left + 50, 100, 0, 0, 255, 255);
            Assert.That(FrameAssert.CountOpaque(frame), Is.EqualTo(100 * 100), $"frame {i} at {seconds}");
            if (left >= 10)
            {
                FrameAssert.AssertPixel(frame, left - 5, 100, 0, 0, 0, 0);
            }
        }
    }

    [Test]
    public async Task Frames_of_two_pages_asked_for_at_once_do_not_get_mixed_up()
    {
        await using HtmlPage first = await Open("seek-box", width: 640, height: 360);
        await using HtmlPage second = await Open("async-seek", width: 640, height: 360);
        var random = new Random(77);

        for (int round = 0; round < 40; round++)
        {
            int a = random.Next(0, 40);
            int b = random.Next(0, 40);
            Task<HtmlPageFrame> redTask = first.RenderAsync(a / 20.0);
            Task<HtmlPageFrame> blueTask = second.RenderAsync(b / 20.0);
            using HtmlPageFrame red = await redTask;
            using HtmlPageFrame blue = await blueTask;

            FrameAssert.AssertPixel(red, a * 10 + 50, 100, 0, 0, 255, 255);
            FrameAssert.AssertPixel(blue, b * 10 + 50, 100, 255, 0, 0, 255);
        }
    }

    [Test]
    public async Task A_time_that_is_asked_for_again_gives_the_same_frame()
    {
        await using HtmlPage page = await Open("seek-box");

        using HtmlPageFrame first = await page.RenderAsync(1);
        using HtmlPageFrame other = await page.RenderAsync(0.25);
        using HtmlPageFrame again = await page.RenderAsync(1);

        Assert.That(first.Pixels.Span.SequenceEqual(again.Pixels.Span), Is.True);
        Assert.That(first.Pixels.Span.SequenceEqual(other.Pixels.Span), Is.False);
    }

    [Test]
    public async Task Without_the_seek_contract_the_frame_does_not_depend_on_the_time()
    {
        // The negative control of the test above: it is the call to seek that moves the box, so a page that has no seek
        // draws the same frame at every time, and the worker says that it could not seek.
        await using HtmlPage page = await Open("no-contract");

        Assert.That(page.HasFrameContract, Is.False);
        Assert.That(page.Warnings, Has.Some.Contain("__hf"));
        using HtmlPageFrame at0 = await page.RenderAsync(0);
        using HtmlPageFrame at1 = await page.RenderAsync(1);

        FrameAssert.AssertPixel(at0, 350, 100, 0, 0, 255, 255);
        Assert.That(at0.Pixels.Span.SequenceEqual(at1.Pixels.Span), Is.True);
    }

    [Test]
    public async Task A_page_with_a_seek_and_no_duration_does_not_claim_the_whole_contract()
    {
        // The contract is a seek and a duration above zero. A page that waited in vain for the second is told so, and is not
        // reported as one that has it.
        await using HtmlPage page = await _client.OpenPageAsync(new HtmlPageOptions
        {
            RootDirectory = CefTestEnvironment.PageFolder("seek-without-duration"),
            Width = 320,
            Height = 180,
            ReadyTimeout = TimeSpan.FromSeconds(2),
            FrameTimeout = TimeSpan.FromSeconds(20),
        });

        Assert.That(page.HasFrameContract, Is.False);
        Assert.That(page.Warnings, Has.Some.Contain("duration"));
        using HtmlPageFrame frame = await page.RenderAsync(0);
        Assert.That(frame.PixelWidth, Is.EqualTo(320));
    }

    [Test]
    public async Task A_page_that_writes_to_the_console_without_end_still_gets_its_frame_through_with_a_short_list()
    {
        await using HtmlPage page = await Open("console-flood");

        // Without a bound the answer carries every message: about a megabyte here, and 64 MB is the most a message can be.
        using HtmlPageFrame frame = await page.RenderAsync(0.5);

        Assert.That(frame.Warnings.Count, Is.LessThanOrEqualTo(21));
        Assert.That(frame.Warnings.Max(w => w.Length), Is.LessThan(600));
        Assert.That(frame.Warnings[^1], Does.Contain("more warnings were left out"));
        Assert.That(frame.Warnings, Has.Some.StartWith("console: flood 0 "));
    }

    // What the page reported while it loaded is with the page when it opens, and with the first frame that draws it only.
    [Test]
    public async Task What_a_page_reports_while_it_loads_is_with_the_opened_page_and_its_first_frame()
    {
        string folder = Path.Combine(Path.GetTempPath(), "bt-load-warnings-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "index.html"), """
                <!doctype html>
                <html>
                <head><meta charset="utf-8"><style>html, body { margin: 0; background: transparent; }</style></head>
                <body>
                <script>
                  console.error('load failed');
                  console.error('load failed');
                  window.__hf = {
                    duration: 1,
                    seek: function (t) { if (t > 0.5) console.error('seek failed'); }
                  };
                </script>
                </body>
                </html>
                """);
            await using HtmlPage page = await _client.OpenPageAsync(new HtmlPageOptions
            {
                RootDirectory = folder,
                Width = 320,
                Height = 180,
                ReadyTimeout = TimeSpan.FromSeconds(20),
                FrameTimeout = TimeSpan.FromSeconds(20),
            });
            using HtmlPageFrame atStart = await page.RenderAsync(0);
            using HtmlPageFrame later = await page.RenderAsync(1);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(page.Warnings.Count(w => w == "console: load failed"), Is.EqualTo(1));
                Assert.That(atStart.Warnings.Count(w => w == "console: load failed"), Is.EqualTo(1));
                Assert.That(later.Warnings, Has.Some.EqualTo("console: seek failed"));
                Assert.That(later.Warnings, Has.None.EqualTo("console: load failed"));
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public async Task A_seek_that_returns_a_promise_is_waited_for()
    {
        await using HtmlPage page = await Open("async-seek");

        using HtmlPageFrame frame = await page.RenderAsync(1);

        FrameAssert.AssertPixel(frame, 250, 100, 255, 0, 0, 255);
        FrameAssert.AssertPixel(frame, 50, 100, 0, 0, 0, 0);
    }

    [Test]
    public async Task A_picture_that_the_seek_asks_for_is_drawn_in_the_frame_of_that_seek()
    {
        await using HtmlPage page = await Open("image-seek");

        using HtmlPageFrame before = await page.RenderAsync(0);
        using HtmlPageFrame after = await page.RenderAsync(1);

        FrameAssert.AssertPixel(before, 60, 60, 0, 0, 0, 0);
        FrameAssert.AssertPixel(after, 60, 60, 255, 0, 0, 255);
    }

    // Chromium would load a lazy picture only near the viewport, while the seek waits for every picture (#6006).
    [Test]
    public async Task A_lazy_picture_far_below_the_viewport_holds_up_no_frame_and_is_there_when_the_page_scrolls_to_it()
    {
        await using HtmlPage page = await Open("lazy-image");

        using HtmlPageFrame above = await page.RenderAsync(0);
        using HtmlPageFrame there = await page.RenderAsync(1);

        FrameAssert.AssertPixel(above, 60, 60, 0, 0, 0, 0);
        FrameAssert.AssertPixel(there, 60, 60, 255, 0, 0, 255);
    }

    [Test]
    public async Task Colors_that_the_page_paints_translucent_come_out_multiplied_by_alpha()
    {
        await using HtmlPage page = await Open("alpha");

        using HtmlPageFrame frame = await page.RenderAsync(0);

        (byte b, byte g, byte r, byte a) = FrameAssert.Pixel(frame, 50, 50);
        Assert.That(a, Is.InRange(126, 129));
        Assert.That(b, Is.EqualTo(0));
        Assert.That(g, Is.EqualTo(0));
        // Premultiplied: half red at half alpha is about 128 in the red channel, not 255.
        Assert.That(r, Is.InRange(126, 129));
        FrameAssert.AssertPixel(frame, 150, 50, 255, 0, 0, 255);
    }

    [Test]
    public async Task The_frame_is_as_large_as_the_device_scale_factor_makes_it()
    {
        await using HtmlPage page = await Open("seek-box", width: 320, height: 180, scale: 2f);

        using HtmlPageFrame frame = await page.RenderAsync(1);

        Assert.That(page.PixelWidth, Is.EqualTo(640));
        Assert.That(frame.PixelWidth, Is.EqualTo(640));
        Assert.That(frame.PixelHeight, Is.EqualTo(360));
        // The box is 100 CSS pixels at 200 per second, so 200 pixels wide at twice the scale, starting at 400.
        Assert.That(FrameAssert.CountOpaque(frame), Is.EqualTo(200 * 200));
        FrameAssert.AssertPixel(frame, 500, 200, 0, 0, 255, 255);
    }

    [Test]
    public async Task Variables_reach_the_page_through_getVariables_over_the_defaults_it_declares()
    {
        // Declared default: green and 100.
        await using (HtmlPage defaults = await Open("variables-load"))
        {
            // The raw text of the attribute, which the page's own authors wrote.
            string[] declared = System.Text.Json.JsonSerializer.Deserialize<string[]>(defaults.DeclarationsJson!)!;
            Assert.That(declared, Has.Length.EqualTo(1));
            Assert.That(declared[0], Does.Contain("\"id\":\"color\"").And.Contain("\"default\":\"#00ff00\""));
            using HtmlPageFrame frame = await defaults.RenderAsync(0);
            FrameAssert.AssertPixel(frame, 50, 50, 0, 255, 0, 255);
            Assert.That(FrameAssert.CountOpaque(frame), Is.EqualTo(100 * 100));
        }

        // Set when the page opens: what is set wins, what is not set stays at its default.
        await using (HtmlPage overridden = await Open("variables-load", variables: "{\"color\":\"#ff0000\",\"size\":50,\"shape\":\"round\"}"))
        {
            using HtmlPageFrame frame = await overridden.RenderAsync(0);
            FrameAssert.AssertPixel(frame, 25, 25, 0, 0, 255, 255);
            Assert.That(FrameAssert.CountOpaque(frame), Is.InRange(1500, 2000), "a round box of 50 by 50");
            FrameAssert.AssertPixel(frame, 1, 1, 0, 0, 0, 0);
        }
    }

    [Test]
    public async Task A_page_that_reads_its_variables_when_it_starts_sees_the_values_of_each_frame()
    {
        await using HtmlPage page = await Open("variables-load");

        using HtmlPageFrame green = await page.RenderAsync(0, "{\"color\":\"#00ff00\"}");
        using HtmlPageFrame blue = await page.RenderAsync(0, "{\"color\":\"#0000ff\"}");
        using HtmlPageFrame small = await page.RenderAsync(0, "{\"color\":\"#0000ff\",\"size\":40}");
        using HtmlPageFrame hidden = await page.RenderAsync(0, "{\"visible\":false}");

        FrameAssert.AssertPixel(green, 50, 50, 0, 255, 0, 255);
        FrameAssert.AssertPixel(blue, 50, 50, 255, 0, 0, 255);
        Assert.That(FrameAssert.CountOpaque(small), Is.EqualTo(40 * 40));
        Assert.That(FrameAssert.CountOpaque(hidden), Is.EqualTo(0));
    }

    [Test]
    public async Task Variables_are_data_whatever_text_they_hold()
    {
        // Text that would end a string, run code or close the script, if it were taken for anything but text.
        const string Hostile = "\"});window.__pwned=1;({a:\"</script><b>\\'\u2028\u2029";
        string folder = Path.Combine(Path.GetTempPath(), "bt-vartext-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            CefTestEnvironment.CopyPage("variables-text", folder);
            string index = Path.Combine(folder, "index.html");
            File.WriteAllText(index, File.ReadAllText(index).Replace("__EXPECTED__", System.Net.WebUtility.HtmlEncode(Hostile), StringComparison.Ordinal));
            string variables = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string> { ["text"] = Hostile });

            await using HtmlPage page = await _client.OpenPageAsync(new HtmlPageOptions
            {
                RootDirectory = folder,
                Width = 320,
                Height = 180,
                VariablesJson = variables,
                ReadyTimeout = TimeSpan.FromSeconds(20),
                FrameTimeout = TimeSpan.FromSeconds(20),
            });
            using HtmlPageFrame frame = await page.RenderAsync(0);

            FrameAssert.AssertPixel(frame, 50, 50, 0, 255, 0, 255);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public async Task Variables_that_are_not_an_object_are_refused_and_the_page_goes_on()
    {
        await using HtmlPage page = await Open("variables-load");

        await Assert.ThrowsAsync<HtmlRenderException>(() => page.RenderAsync(0, "[1,2]"));
        await Assert.ThrowsAsync<HtmlRenderException>(() => page.RenderAsync(0, "{\"color\":"));
        using HtmlPageFrame frame = await page.RenderAsync(0, "{\"color\":\"#0000ff\"}");

        FrameAssert.AssertPixel(frame, 50, 50, 255, 0, 0, 255);
    }

    [Test]
    public async Task A_page_that_reads_its_variables_at_every_seek_sees_them_too()
    {
        await using HtmlPage page = await Open("variables-seek");

        using HtmlPageFrame first = await page.RenderAsync(0, "{\"color\":\"#ff0000\"}");
        using HtmlPageFrame second = await page.RenderAsync(0.5, "{\"color\":\"#0000ff\"}");

        FrameAssert.AssertPixel(first, 50, 50, 0, 0, 255, 255);
        FrameAssert.AssertPixel(second, 50, 50, 255, 0, 0, 255);
    }

    [Test]
    public async Task A_page_that_is_not_there_is_reported_and_the_worker_goes_on()
    {
        string missing = Path.Combine(Path.GetTempPath(), "bt-missing-" + Guid.NewGuid().ToString("N")[..8]);

        HtmlRenderException? error = await Assert.ThrowsAsync<HtmlRenderException>(
            () => _client.OpenPageAsync(new HtmlPageOptions { RootDirectory = missing, Width = 64, Height = 64 }));

        Assert.That(error!.Message, Does.Contain("does not exist"));
        await using HtmlPage page = await Open("seek-box");
        using HtmlPageFrame frame = await page.RenderAsync(0);
        Assert.That(FrameAssert.CountOpaque(frame), Is.EqualTo(100 * 100));
    }

    [Test]
    public async Task Dialogs_popups_and_throws_of_the_page_do_not_stop_a_frame()
    {
        await using HtmlPage page = await Open("errors");

        using HtmlPageFrame frame = await page.RenderAsync(0.75);

        // The box is drawn, and the page's own error is reported.
        FrameAssert.AssertPixel(frame, 50, 50, 0, 0, 255, 255);
        Assert.That(frame.Warnings, Has.Some.Contain("seek went wrong"));
    }

    [Test]
    public async Task Pages_of_different_sizes_are_drawn_side_by_side()
    {
        await using HtmlPage small = await Open("seek-box", width: 200, height: 160);
        await using HtmlPage large = await Open("seek-box", width: 800, height: 450);

        Task<HtmlPageFrame>[] frames =
        [
            small.RenderAsync(0), large.RenderAsync(1), small.RenderAsync(0.5), large.RenderAsync(0), small.RenderAsync(0), large.RenderAsync(1.5),
        ];
        HtmlPageFrame[] results = await Task.WhenAll(frames);
        try
        {
            Assert.That(results.Select(f => f.PixelWidth), Is.EqualTo(new[] { 200, 800, 200, 800, 200, 800 }));
            FrameAssert.AssertPixel(results[0], 50, 100, 0, 0, 255, 255);
            FrameAssert.AssertPixel(results[1], 250, 100, 0, 0, 255, 255);
            FrameAssert.AssertPixel(results[2], 150, 100, 0, 0, 255, 255);
            FrameAssert.AssertPixel(results[5], 350, 100, 0, 0, 255, 255);
        }
        finally
        {
            foreach (HtmlPageFrame frame in results)
            {
                frame.Dispose();
            }
        }
    }

    [Test]
    public async Task The_worker_says_which_cef_it_runs_and_whether_the_sandbox_is_on()
    {
        HtmlWorkerInfoResponseLike info = await Describe();

        Assert.That(info.CefVersion, Is.EqualTo(CefPin.Version));
        Assert.That(info.Platform, Is.EqualTo(CefPin.CurrentPlatform));
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsWindows())
        {
            Assert.That(info.SandboxEnabled, Is.True, info.SandboxNote);
        }

        // Linux is on where the system lets a program without privileges make user namespaces, which HtmlSandboxTests checks.
    }

    private async Task<HtmlWorkerInfoResponseLike> Describe()
    {
        Beutl.FFmpegIpc.Protocol.Messages.HtmlWorkerInfoResponse info = await _client.QueryAsync();
        return new HtmlWorkerInfoResponseLike(info.CefVersion, info.Platform, info.SandboxEnabled, info.SandboxNote);
    }

    private sealed record HtmlWorkerInfoResponseLike(string CefVersion, string Platform, bool SandboxEnabled, string? SandboxNote);
}
