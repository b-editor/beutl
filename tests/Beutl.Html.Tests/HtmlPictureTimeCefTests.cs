using System.Text;
using Beutl.Media.Html;

namespace Beutl.Html.Tests;

/// <summary>
/// An animated GIF, WebP or APNG in an <c>&lt;img&gt;</c> shows the picture of the time of the frame, counted from the start of the clip that
/// holds the image and not by the browser's clock (#5982). The page says what its pictures hold; a frame is read back as the letters of the
/// colors that its pictures show, from left to right.
/// </summary>
[TestFixture]
[NonParallelizable]
public class HtmlPictureTimeCefTests
{
    private static readonly (char Letter, byte B, byte G, byte R)[] s_colors =
    [
        ('R', 0, 0, 255), ('G', 0, 255, 0), ('B', 255, 0, 0), ('Y', 0, 255, 255), ('M', 255, 0, 255), ('C', 255, 255, 0),
        ('W', 255, 255, 255), ('A', 128, 128, 128),
    ];

    private HtmlWorkerProcess? _process;

    [SetUp]
    public void SetUp()
    {
        CefTestEnvironment.RequireRenderer();
        _process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
    }

    [TearDown]
    public void TearDown() => _process?.Dispose();

    [Test]
    public async Task Each_picture_is_the_one_of_its_time_whatever_was_drawn_before()
    {
        await using HtmlPage page = await OpenAsync(variablesJson: null);

        // The pictures: a GIF, the same GIF in a clip that starts at 1 s, a WebP in a clip that starts at 0.5 s, an APNG that is itself a
        // clip that starts at 0.2 s, a data: GIF, a still PNG and a GIF whose pictures ask for no time. The times go on and go back, onto
        // the edges of pictures and past the last round of a file.
        foreach ((double time, string shown) in new[]
                 {
                     (0.05, "RRRGWAR"), (1.25, "YGGBWAR"), (0.15, "GRRGCAG"), (0.85, "RRRBWAB"), (3.0, "MMBGWAR"), (0.0, "RRRGWAR"),
                     (0.45, "YRRBWAG"), (2.0, "MGBGWAB"), (1.65, "MYBGWAG"), (0.35, "BRRBCAR"), (100.0, "MMBRWAG"),
                 })
        {
            using HtmlPageFrame frame = await page.RenderAsync(time);
            Assert.That(Shown(frame, shown.Length), Is.EqualTo(shown), $"at {time} s: {string.Join("; ", frame.Warnings)}");
        }
    }

    [Test]
    public async Task A_picture_whose_src_the_page_changes_is_the_new_file_at_its_time()
    {
        await using HtmlPage page = await OpenAsync("""{"mode":"change"}""");

        // The first picture is clip.gif before 1 s, other.gif before 2 s and then a still one, and the seek sets its src every time.
        foreach ((double time, string shown) in new[]
                 {
                     (0.15, "G"), (1.15, "W"), (2.2, "A"), (0.45, "Y"), (1.05, "C"), (0.05, "R"),
                 })
        {
            using HtmlPageFrame frame = await page.RenderAsync(time);
            Assert.That(Shown(frame, shown.Length), Is.EqualTo(shown), $"at {time} s: {string.Join("; ", frame.Warnings)}");
        }
    }

    [Test]
    public async Task A_src_that_the_page_sets_while_the_old_file_is_read_is_not_written_over()
    {
        await using HtmlPage page = await OpenAsync("""{"mode":"late"}""");
        // The first seek leaves a timer that gives the first picture other.gif, which runs while clip.gif is still being read.
        using (await page.RenderAsync(0.05))
        {
        }

        using HtmlPageFrame frame = await page.RenderAsync(0.15);
        Assert.That(Shown(frame, 1), Is.EqualTo("W"), string.Join("; ", frame.Warnings));
    }

    [Test]
    public async Task A_still_picture_is_asked_about_and_not_read_again_and_a_file_that_moves_is_read_once()
    {
        await using HtmlPage page = await OpenAsync(variablesJson: null);
        using (await page.RenderAsync(0.15))
        {
        }

        using (await page.RenderAsync(1.25))
        {
        }

        // A seek reports what has been asked before it, so the third frame says what the two before it asked for.
        using HtmlPageFrame frame = await page.RenderAsync(2.0);
        string report = frame.Warnings.Single(x => x.Contains("asked: ", StringComparison.Ordinal));
        string[] asked = report[(report.IndexOf("asked: ", StringComparison.Ordinal) + "asked: ".Length)..].Split(", ");

        // Two of the pictures are clip.gif, which is read once; the still one is asked about and not read.
        Assert.That(asked, Is.EquivalentTo(new[]
        {
            "HEAD clip.gif", "GET clip.gif", "HEAD clip.webp", "GET clip.webp", "HEAD clip.png", "GET clip.png", "HEAD zero.gif", "GET zero.gif",
            "HEAD still.png", "GET data:image/gif",
        }), report);
    }

    // The colors of the pictures from left to right, each 20 pixels wide; "?" for one that is none of them and "." where nothing is drawn.
    private static string Shown(HtmlPageFrame frame, int count)
    {
        var text = new StringBuilder();
        for (int i = 0; i < count; i++)
        {
            (byte b, byte g, byte r, byte a) = FrameAssert.Pixel(frame, (i * 20) + 10, 10);
            char letter = a != 255 ? '.' : '?';
            foreach ((char name, byte cb, byte cg, byte cr) in s_colors)
            {
                if (a == 255 && Math.Abs(b - cb) <= 2 && Math.Abs(g - cg) <= 2 && Math.Abs(r - cr) <= 2)
                {
                    letter = name;
                }
            }

            text.Append(letter);
        }

        return text.ToString();
    }

    private Task<HtmlPage> OpenAsync(string? variablesJson)
        => new HtmlWorkerClient(_process!).OpenPageAsync(new HtmlPageOptions
        {
            RootDirectory = CefTestEnvironment.PageFolder("picture-time"),
            Width = 200,
            Height = 100,
            VariablesJson = variablesJson,
            ReadyTimeout = TimeSpan.FromSeconds(20),
            FrameTimeout = TimeSpan.FromSeconds(10),
        });
}
