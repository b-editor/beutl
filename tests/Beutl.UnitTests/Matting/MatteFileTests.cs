using Beutl.Matting;
using Beutl.Media.Mattes;

namespace Beutl.UnitTests.Matting;

[TestFixture]
public sealed class MatteFileTests
{
    private string _folder = null!;

    [SetUp]
    public void SetUp() => _folder = Directory.CreateTempSubdirectory("beutl_mattes_").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_folder, recursive: true);

    private string FilePath => Path.Combine(_folder, "new", "a.mattes");

    [Test]
    public void What_was_added_is_there_after_it_is_opened_again()
    {
        BackgroundMatte matte = Create(7);
        using (var file = new MatteFile(FilePath))
        {
            file.Add(3, matte);
            file.Add(UInt128.MaxValue, Create(9));
        }

        using var again = new MatteFile(FilePath);
        Assert.Multiple(() =>
        {
            Assert.That(again.TryGet(3, out BackgroundMatte? read), Is.True);
            Assert.That((read!.Width, read.Height), Is.EqualTo((40, 30)));
            Assert.That(read.Values.SequenceEqual(matte.Values), Is.True);
            Assert.That(again.Contains(UInt128.MaxValue), Is.True);
            Assert.That(again.TryGet(4, out _), Is.False);
        });
    }

    [Test]
    public void That_a_picture_does_not_exist_is_remembered()
    {
        using (var file = new MatteFile(FilePath))
            file.Add(3, null);

        using var again = new MatteFile(FilePath);
        Assert.Multiple(() =>
        {
            Assert.That(again.TryGet(3, out BackgroundMatte? read), Is.True);
            Assert.That(read, Is.Null);
        });
    }

    // As after a crash or a full disk.
    [TestCase(1)]
    [TestCase(30)]
    public void A_file_that_was_cut_off_goes_on_after_its_last_whole_matte(int missingBytes)
    {
        using (var file = new MatteFile(FilePath))
        {
            file.Add(1, Create(1));
            file.Add(2, Create(2));
        }

        using (FileStream stream = File.OpenWrite(FilePath))
            stream.SetLength(stream.Length - missingBytes);
        using (var file = new MatteFile(FilePath))
        {
            Assert.That((file.Contains(1), file.Contains(2)), Is.EqualTo((true, false)));
            file.Add(5, Create(5));
        }

        using var again = new MatteFile(FilePath);
        Assert.Multiple(() =>
        {
            Assert.That(again.TryGet(1, out BackgroundMatte? first) && first!.Values.SequenceEqual(Create(1).Values), Is.True);
            Assert.That(again.TryGet(5, out BackgroundMatte? last) && last!.Values.SequenceEqual(Create(5).Values), Is.True);
        });
    }

    [Test]
    public void A_file_that_is_something_else_is_left_alone([Values("Something else.", "BT")] string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, content);

        using (var file = new MatteFile(FilePath))
        {
            file.Add(1, Create(1));
            Assert.That(file.TryGet(1, out BackgroundMatte? read) && read!.Values.SequenceEqual(Create(1).Values), Is.True);
        }

        Assert.That(File.ReadAllText(FilePath), Is.EqualTo(content));
    }

    [Test]
    [Platform(Exclude = "Win", Reason = "Making a link needs a right there that not every user has.")]
    public void A_link_is_not_written_through([Values] bool hasTarget)
    {
        string target = Path.Combine(_folder, "target");
        if (hasTarget)
            File.WriteAllBytes(target, []);
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.CreateSymbolicLink(FilePath, target);

        using (var file = new MatteFile(FilePath))
        {
            file.Add(1, Create(1));
            Assert.That(file.Contains(1), Is.True);
        }

        Assert.That(File.Exists(target) ? new FileInfo(target).Length : -1, Is.EqualTo(hasTarget ? 0 : -1));
    }

    // Data that says that it is 65535 pixels a side, and data that is no matte.
    [TestCase(65535, 65535)]
    [TestCase(40, 30)]
    public void Damaged_data_counts_as_missing_and_is_made_again(int width, int height)
    {
        using (var file = new MatteFile(FilePath))
            file.Add(1, Create(1));
        using (FileStream stream = File.OpenWrite(FilePath))
        {
            stream.Position = 8 + 20;
            stream.Write([(byte)width, (byte)(width >> 8), (byte)height, (byte)(height >> 8), 1, 2, 3, 4]);
        }

        using var again = new MatteFile(FilePath);
        Assert.That(again.TryGet(1, out _), Is.False);
        again.Add(1, Create(2));
        Assert.That(again.TryGet(1, out BackgroundMatte? read) && read!.Values.SequenceEqual(Create(2).Values), Is.True);
    }

    // A project that someone else made can say anything. The rest of the file cannot be trusted then either.
    [Test]
    public void A_matte_of_gigabytes_is_not_read()
    {
        using (var file = new MatteFile(FilePath))
        {
            file.Add(1, Create(1));
            file.Add(2, Create(2));
        }

        using (FileStream stream = File.Open(FilePath, FileMode.Open))
        {
            stream.Position = 8 + 16;
            stream.Write(BitConverter.GetBytes(64 * 1024 * 1024));
            stream.SetLength(65 * 1024 * 1024);
        }

        using var again = new MatteFile(FilePath);
        Assert.That((again.Contains(1), again.Contains(2)), Is.EqualTo((false, false)));
    }

    // Without data an entry is 20 bytes, so a file of a few gigabytes would fill the memory with its index alone.
    [Test]
    public void A_file_with_more_mattes_than_any_video_has_is_not_used_and_left_as_it_is()
    {
        using (var file = new MatteFile(FilePath))
        {
            for (int i = 0; i < 4; i++)
                file.Add((UInt128)i, null);
        }

        byte[] before = File.ReadAllBytes(FilePath);
        using (var many = new MatteFile(FilePath, maxEntries: 3))
        {
            Assert.That(many.Contains(0), Is.False);
            many.Add(9, Create(9));
            Assert.That(many.Contains(9), Is.True, "It is kept for this process.");
        }

        Assert.That(File.ReadAllBytes(FilePath), Is.EqualTo(before));
        using var enough = new MatteFile(FilePath, maxEntries: 4);
        Assert.That(enough.Contains(3), Is.True);
    }

    // The editor and an agent's server can have the same project open.
    [Test]
    public void A_second_one_on_the_same_file_reads_it_and_keeps_its_own()
    {
        using var first = new MatteFile(FilePath);
        first.Add(1, Create(1));
        using var second = new MatteFile(FilePath);
        second.Add(2, Create(2));

        Assert.Multiple(() =>
        {
            Assert.That(second.Contains(1), Is.True);
            Assert.That(second.TryGet(2, out BackgroundMatte? own) && own!.Values.SequenceEqual(Create(2).Values), Is.True);
        });

        first.Add(3, Create(3));
        second.Dispose();
        first.Dispose();
        using var again = new MatteFile(FilePath);
        Assert.That((again.Contains(1), again.Contains(2), again.Contains(3)), Is.EqualTo((true, false, true)));
    }

    private static BackgroundMatte Create(int seed)
    {
        var values = new byte[40 * 30];
        new Random(seed).NextBytes(values);
        return new BackgroundMatte(40, 30, values);
    }
}
