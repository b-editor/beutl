namespace Beutl.Html.Tests;

/// <summary>What the tests that draw real pages need: an installed CEF, and the worker next to the tests.</summary>
internal static class CefTestEnvironment
{
    public static string? Root => CefInstallation.FindInstalledRoot();

    /// <summary>Skips the test, saying why, where the renderer cannot run; it never fails for that.</summary>
    public static void RequireRenderer()
    {
        if (Root is null)
        {
            // A job that installs CEF says so, and then a missing CEF is a failure of the job and not a reason to skip.
            if (Environment.GetEnvironmentVariable("BEUTL_REQUIRE_CEF") is "1" or "true")
            {
                Assert.Fail("BEUTL_REQUIRE_CEF is set, but CEF is not installed, so the pages cannot be drawn.");
            }

            Assert.Ignore(
                "The HTML renderer's CEF is not installed on this machine. Set BEUTL_CEF_DIR to a CEF folder, "
                    + "or install it from the application, to run the tests that draw real pages."
            );
        }

        if (!HtmlWorkerProcess.IsWorkerAvailable(AppContext.BaseDirectory))
        {
            Assert.Ignore("The HTML renderer's worker program is not deployed next to the tests.");
        }
    }

    public static string PageFolder(string name) => Path.Combine(AppContext.BaseDirectory, "Pages", name);

    /// <summary>Copies a fixture page to a folder of its own, for a test that changes it.</summary>
    public static string CopyPage(string name, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (string file in Directory.GetFiles(PageFolder(name)))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        }

        return destination;
    }
}

internal static class FrameAssert
{
    /// <summary>The pixel at (<paramref name="x"/>, <paramref name="y"/>): blue, green, red and alpha, as drawn.</summary>
    public static (byte B, byte G, byte R, byte A) Pixel(HtmlPageFrame frame, int x, int y)
    {
        ReadOnlySpan<byte> pixels = frame.Pixels.Span;
        int offset = (y * frame.PixelWidth + x) * 4;
        return (pixels[offset], pixels[offset + 1], pixels[offset + 2], pixels[offset + 3]);
    }

    public static int CountOpaque(HtmlPageFrame frame)
    {
        ReadOnlySpan<byte> pixels = frame.Pixels.Span;
        int count = 0;
        for (int i = 3; i < pixels.Length; i += 4)
        {
            if (pixels[i] == 255)
            {
                count++;
            }
        }

        return count;
    }

    public static int CountTransparent(HtmlPageFrame frame)
    {
        ReadOnlySpan<byte> pixels = frame.Pixels.Span;
        int count = 0;
        for (int i = 3; i < pixels.Length; i += 4)
        {
            if (pixels[i] == 0)
            {
                count++;
            }
        }

        return count;
    }

    public static void AssertPixel(HtmlPageFrame frame, int x, int y, byte b, byte g, byte r, byte a, int tolerance = 2)
    {
        (byte pb, byte pg, byte pr, byte pa) = Pixel(frame, x, y);
        Assert.That(
            Math.Abs(pb - b) <= tolerance
                && Math.Abs(pg - g) <= tolerance
                && Math.Abs(pr - r) <= tolerance
                && Math.Abs(pa - a) <= tolerance,
            $"pixel ({x},{y}) is B{pb} G{pg} R{pr} A{pa}, expected B{b} G{g} R{r} A{a}"
        );
    }
}
