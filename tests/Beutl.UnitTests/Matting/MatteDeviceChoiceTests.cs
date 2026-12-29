using Beutl.Matting;

namespace Beutl.UnitTests.Matting;

[TestFixture]
public sealed class MatteDeviceChoiceTests
{
    private string _folder = null!;

    [SetUp]
    public void SetUp() => _folder = Directory.CreateTempSubdirectory("beutl_matting_").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_folder, recursive: true);

    private string FilePath => Path.Combine(_folder, "mattes", "device.txt");

    [TestCase(true)]
    [TestCase(false)]
    public void What_the_first_picture_has_shown_is_known_after_a_restart(bool usesGpu)
    {
        bool? before = new MatteDeviceChoice(FilePath).UsesGpu;
        new MatteDeviceChoice(FilePath).UsesGpu = usesGpu;

        Assert.That((before, new MatteDeviceChoice(FilePath).UsesGpu), Is.EqualTo(((bool?)null, (bool?)usesGpu)));
    }

    [Test]
    public void A_file_that_says_something_else_has_it_tried_again()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, "npu");

        Assert.That(new MatteDeviceChoice(FilePath).UsesGpu, Is.Null);
    }

    [Test]
    public void Where_it_cannot_be_written_the_pictures_go_on()
    {
        // A file stands where the folder would be.
        File.WriteAllText(Path.GetDirectoryName(FilePath)!, "");
        var choice = new MatteDeviceChoice(FilePath);

        Assert.That(() => choice.UsesGpu = true, Throws.Nothing);
        Assert.That(choice.UsesGpu, Is.Null);
    }
}
