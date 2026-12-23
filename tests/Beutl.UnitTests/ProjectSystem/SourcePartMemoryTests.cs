using System.Text.Json.Nodes;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.UnitTests.ProjectSystem;

// What a scene remembers of source files beside their parts: what was last read of each.
[TestFixture]
public sealed class SourcePartMemoryTests
{
    private string _folder = null!;

    [SetUp]
    public void SetUp() => _folder = Directory.CreateTempSubdirectory("source-parts-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_folder, recursive: true);

    private string At(string name) => Path.Combine(_folder, name);

    private Scene NewScene() => new(640, 360, "s") { Uri = new Uri(At("s.scene")) };

    private static JsonObject Reading(int length) => new() { ["PageLength"] = length };

    private static string? Text(JsonNode? node) => node?.ToJsonString();

    private JsonObject Stored() => JsonNode.Parse(File.ReadAllText(At("s.scene")))!.AsObject();

    [Test]
    public void What_was_read_of_a_file_is_written_beside_its_parts_and_read_back()
    {
        Scene scene = NewScene();
        CoreSerializer.StoreToUri(scene, scene.Uri!);
        Assert.That(Stored().ContainsKey("SourceReadings"), Is.False, "nothing to remember is not written");

        scene.SourceParts.Set(At("film.html"), [string.Empty]);
        scene.SourceParts.Remember(At("film.html"), Reading(1));
        CoreSerializer.StoreToUri(scene, scene.Uri!);
        JsonObject stored = Stored();
        Scene opened = CoreSerializer.RestoreFromUri<Scene>(scene.Uri!);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Text(stored["SourceReadings"]!["film.html"]), Is.EqualTo("""{"PageLength":1}"""));
            Assert.That(Text(stored["SourceParts"]!["film.html"]), Is.EqualTo("""[""]"""), "which keep their shape");
            Assert.That(Text(opened.SourceParts.ReadingOf(At("film.html"))), Is.EqualTo("""{"PageLength":1}"""));
        }
    }

    [Test]
    public void An_entry_that_does_not_read_is_left_out_and_the_scene_opens()
    {
        Scene scene = NewScene();
        CoreSerializer.StoreToUri(scene, scene.Uri!);
        JsonObject stored = Stored();
        stored["SourceReadings"] = new JsonObject
        {
            ["film.html"] = 5,
            ["https://example.com/page.html"] = Reading(1),
            ["other.html"] = Reading(2),
        };
        File.WriteAllText(At("s.scene"), stored.ToJsonString());

        Scene opened = CoreSerializer.RestoreFromUri<Scene>(scene.Uri!);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(opened.SourceParts.ReadingOf(At("film.html")), Is.Null);
            Assert.That(Text(opened.SourceParts.ReadingOf(At("other.html"))), Is.EqualTo("""{"PageLength":2}"""));
        }
    }

    [Test]
    public void What_was_read_goes_wherever_the_parts_go()
    {
        SourcePartMemory memory = NewScene().SourceParts;
        memory.Set(At("film.html"), [string.Empty]);
        memory.Remember(At("film.html"), Reading(1));
        memory.Set(At("film.html"), [string.Empty, "clip"]);
        Assert.That(Text(memory.ReadingOf(At("film.html"))), Is.EqualTo("""{"PageLength":1}"""), "new parts keep it");

        memory.Move(new Uri(At("film.html")), new Uri(At("moved.html")));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(memory.ReadingOf(At("film.html")), Is.Null);
            Assert.That(Text(memory.ReadingOf(At("moved.html"))), Is.EqualTo("""{"PageLength":1}"""));
        }

        // Another copy that has the parts of a file and no reading of it leaves none, and one that has a reading gives it.
        SourcePartMemory other = NewScene().SourceParts;
        other.Set(At("moved.html"), [string.Empty]);
        memory.CopyPartsFrom(other);
        Assert.That(memory.ReadingOf(At("moved.html")), Is.Not.Null, "its parts alone say nothing of the reading");
        memory.CopyReadingsFrom(other);
        Assert.That(memory.ReadingOf(At("moved.html")), Is.Null);
        other.Remember(At("moved.html"), Reading(3));
        memory.CopyReadingsFrom(other);
        Assert.That(Text(memory.ReadingOf(At("moved.html"))), Is.EqualTo("""{"PageLength":3}"""));

        memory.Remember(At("kept/in.html"), Reading(4));
        memory.KeepOnlyBelow(At("kept"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(memory.ReadingOf(At("moved.html")), Is.Null);
            Assert.That(memory.ReadingOf(At("kept/in.html")), Is.Not.Null);
        }

        memory.Remove(At("kept/in.html"));
        Assert.That(memory.ReadingOf(At("kept/in.html")), Is.Null);
    }
}
