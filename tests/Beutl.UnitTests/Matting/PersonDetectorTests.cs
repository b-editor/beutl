using Beutl.Matting;
using Beutl.Media.Decoding;
using Beutl.UnitTests.Editor.Services;
using SkiaSharp;

namespace Beutl.UnitTests.Matting;

[TestFixture]
public sealed class PersonDetectorTests
{
    [Test]
    public void A_person_that_several_cells_see_is_one()
    {
        // A cell has the place, the size, how sure it is of anything, and how much it is each of 80 things.
        var values = new float[8400 * 85];
        // The picture takes the upper 360 of the 640 lines.
        Set(row: 20, column: 30, x: 0.5f, y: 0.5f, width: 80, height: 160, score: 0.9f);
        Set(row: 20, column: 31, x: -0.4f, y: 0.5f, width: 84, height: 164, score: 0.8f);
        Set(row: 20, column: 60, x: 0, y: 0, width: 80, height: 160, score: 0.5f);

        List<PersonBox> people = PersonDetector.ReadPeople(values, 640, 360);

        Assert.That(people, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(people[0].CenterX, Is.EqualTo(244 / 640f).Within(1e-4));
            Assert.That(people[0].CenterY, Is.EqualTo(164 / 360f).Within(1e-4));
            Assert.That(people[0].Width, Is.EqualTo(80 / 640f).Within(1e-4));
            Assert.That(people[0].Score, Is.EqualTo(0.9f).Within(1e-4));
        });

        void Set(int row, int column, float x, float y, float width, float height, float score)
        {
            Span<float> cell = values.AsSpan(((row * 80) + column) * 85, 85);
            (cell[0], cell[1], cell[2], cell[3], cell[4], cell[5]) = (x, y, MathF.Log(width / 8), MathF.Log(height / 8), 1, score);
        }
    }

    [Test]
    public async Task A_picture_is_looked_at_once_and_one_that_cannot_be_read_is_left_out()
    {
        string file = Path.Combine(Directory.CreateTempSubdirectory("beutl_people_").FullName, "a.testcuts");
        File.WriteAllText(file, "a");
        var decoders = new DecoderRegistry(new Beutl.Configuration.ExtensionConfig());
        decoders.Register(new CutTestDecoderInfo());
        int looked = 0;
        using PeopleFinder finder = PeopleFinder.Create(() => decoders, () => new Detector(() => looked++));

        // Two elements that show the same part.
        await finder.FindAsync([new PeopleRequest(file, [0, 6, 12]), new PeopleRequest(file, [0, 6, 12])], null, CancellationToken.None);
        var found = await finder.FindAsync([new PeopleRequest(file, [6, 12, 18, 200])], null, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(looked, Is.EqualTo(4));
            Assert.That(found.Single().Keys.Order(), Is.EqualTo(new[] { 0, 6, 12, 18 }));
            Assert.That(finder.GetModelStatus().State, Is.EqualTo(ModelState.Ready));
        });
        Directory.Delete(Path.GetDirectoryName(file)!, recursive: true);
    }

    private sealed class Detector(Action look) : IPersonDetector
    {
        public PeopleInPicture Find(SKBitmap picture)
        {
            look();
            return PeopleInPicture.Empty;
        }

        public void Dispose()
        {
        }
    }
}
