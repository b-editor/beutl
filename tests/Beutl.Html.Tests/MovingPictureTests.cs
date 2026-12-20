extern alias CefWorker;

using System.Buffers.Binary;
using System.Text;
using CefWorker::Beutl.CefWorker.Hosting;

namespace Beutl.Html.Tests;

/// <summary>What the worker takes for a picture that moves, from the bytes of a file (see <see cref="MovingPicture"/>).</summary>
[TestFixture]
public class MovingPictureTests
{
    // A GIF of one pixel with one picture: the header and the screen with a table of two colors (19 bytes), an extension that says how the
    // picture is drawn, the picture, and the trailer.
    private static readonly byte[] s_oneFrame = Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7");

    private static bool IsMoving(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        return MovingPicture.IsMoving(stream);
    }

    private static byte[] Gif(int frames)
    {
        byte[] screen = s_oneFrame[..19];
        byte[] frame = s_oneFrame[19..^1];
        var bytes = new List<byte>(screen);
        for (int i = 0; i < frames; i++)
        {
            bytes.AddRange(frame);
        }

        bytes.Add(0x3B);
        return [.. bytes];
    }

    // The extended format, which a WebP that moves has to be in, and one that does not move may be in: the flags say which.
    private static byte[] WebPExtended(byte flags)
    {
        byte[] bytes = new byte[30];
        "RIFF"u8.CopyTo(bytes);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), 22);
        "WEBP"u8.CopyTo(bytes.AsSpan(8));
        "VP8X"u8.CopyTo(bytes.AsSpan(12));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16), 10);
        bytes[20] = flags;
        return bytes;
    }

    private static byte[] Png(params string[] chunks)
    {
        var bytes = new List<byte> { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        foreach (string type in chunks)
        {
            // A length, the type, the data and a check that nothing here reads.
            int length = type == "IHDR" ? 13 : type == "IEND" ? 0 : 8;
            byte[] header = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(header, (uint)length);
            bytes.AddRange(header);
            bytes.AddRange(Encoding.ASCII.GetBytes(type));
            bytes.AddRange(new byte[length + 4]);
        }

        return [.. bytes];
    }

    private static byte[] Avif(string major, params string[] compatible)
    {
        var bytes = new List<byte>();
        byte[] size = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(size, (uint)(16 + (compatible.Length * 4)));
        bytes.AddRange(size);
        bytes.AddRange("ftyp"u8.ToArray());
        bytes.AddRange(Encoding.ASCII.GetBytes(major));
        bytes.AddRange(new byte[4]);
        foreach (string brand in compatible)
        {
            bytes.AddRange(Encoding.ASCII.GetBytes(brand));
        }

        return [.. bytes];
    }

    [Test]
    public void A_gif_moves_when_it_has_a_second_picture()
    {
        Assert.That(IsMoving(Gif(1)), Is.False);
        Assert.That(IsMoving(Gif(2)), Is.True);
        Assert.That(IsMoving(Gif(5)), Is.True);
    }

    [Test]
    public void A_gif_that_ends_early_or_is_not_one_does_not_move()
    {
        Assert.That(IsMoving(Gif(2)[..30]), Is.False, "ends in its screen");
        Assert.That(IsMoving(Gif(2)[..(19 + (s_oneFrame.Length - 20) + 5)]), Is.False, "ends in its second picture");
        Assert.That(IsMoving("GIF89a"u8.ToArray()), Is.False, "has no screen");
        Assert.That(IsMoving([.. s_oneFrame[..19], 0x99, 1, 2, 3, 4]), Is.False, "has a block that no GIF has");
    }

    [Test]
    public void A_gif_whose_first_picture_is_larger_than_what_is_read_is_taken_for_one_that_moves()
    {
        // A header and a screen, then one picture of 17 MB in blocks of 255 bytes, and the trailer.
        var bytes = new List<byte>(s_oneFrame[..19]);
        bytes.AddRange([0x2C, 0, 0, 0, 0, 1, 0, 1, 0, 0, 2]);
        byte[] block = new byte[256];
        block[0] = 255;
        for (int i = 0; i < 17 * 1024 * 1024 / 255; i++)
        {
            bytes.AddRange(block);
        }

        bytes.AddRange([0, 0x3B]);
        Assert.That(IsMoving([.. bytes]), Is.True);
    }

    [Test]
    public void A_webp_moves_when_its_flags_say_so()
    {
        Assert.That(IsMoving(WebPExtended(0x02)), Is.True, "animation");
        Assert.That(IsMoving(WebPExtended(0x12)), Is.True, "animation with alpha");
        Assert.That(IsMoving(WebPExtended(0x10)), Is.False, "alpha");
        Assert.That(IsMoving(WebPExtended(0x00)), Is.False, "nothing");
    }

    [Test]
    public void A_webp_in_the_simple_format_or_cut_short_does_not_move()
    {
        byte[] simple = new byte[30];
        "RIFF"u8.CopyTo(simple);
        "WEBP"u8.CopyTo(simple.AsSpan(8));
        "VP8L"u8.CopyTo(simple.AsSpan(12));
        simple[20] = 0x02;
        Assert.That(IsMoving(simple), Is.False);
        Assert.That(IsMoving(WebPExtended(0x02)[..20]), Is.False);
        Assert.That(IsMoving("RIFF"u8.ToArray()), Is.False);
    }

    [Test]
    public void A_png_moves_when_it_has_an_animation_control_before_its_data()
    {
        Assert.That(IsMoving(Png("IHDR", "acTL", "fcTL", "IDAT", "fcTL", "fdAT", "IEND")), Is.True);
        Assert.That(IsMoving(Png("IHDR", "sRGB", "gAMA", "acTL", "IDAT", "IEND")), Is.True);
        Assert.That(IsMoving(Png("IHDR", "sRGB", "IDAT", "IEND")), Is.False);

        // A chunk of that name after the data of the picture is none of the format's.
        Assert.That(IsMoving(Png("IHDR", "IDAT", "acTL", "IEND")), Is.False);
        Assert.That(IsMoving(Png("IHDR")), Is.False);
    }

    [Test]
    public void An_avif_moves_when_it_is_a_sequence()
    {
        Assert.That(IsMoving(Avif("avis", "avif", "msf1")), Is.True, "as its major brand");
        Assert.That(IsMoving(Avif("avif", "mif1", "avis")), Is.True, "as a brand that it is compatible with");
        Assert.That(IsMoving(Avif("avif", "mif1", "miaf")), Is.False);
        Assert.That(IsMoving(Avif("isom", "mp41")), Is.False);
    }

    [Test]
    public void What_is_no_picture_does_not_move()
    {
        Assert.That(IsMoving([]), Is.False);
        Assert.That(IsMoving("<!doctype html><title>avis</title>"u8.ToArray()), Is.False);
        Assert.That(IsMoving(new byte[100]), Is.False);
    }

    [TestCase("anim.gif", true)]
    [TestCase("anim.webp", true)]
    [TestCase("still.webp", false)]
    [TestCase("index.html", false)]
    public void The_pictures_of_the_fixture_page_are_told_apart(string name, bool moves)
    {
        string path = Path.Combine(CefTestEnvironment.PageFolder("animated-picture"), name);
        Assert.That(MovingPicture.IsMoving(path), Is.EqualTo(moves));
    }

    [Test]
    public void A_file_that_is_not_there_does_not_move()
    {
        Assert.That(MovingPicture.IsMoving(Path.Combine(CefTestEnvironment.PageFolder("animated-picture"), "missing.gif")), Is.False);
    }
}
