using System.Text;
using System.Text.Json.Nodes;
using Beutl.Editor.VersionControl.Changes;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.UnitTests.Editor.VersionControl.Changes;

// The tests build model objects, save them, change them and save them again, as hand-written JSON goes stale with the
// format.
internal static class ProjectChangeDetectorTesting
{
    public const string ElementPath = "scene/clip.belm";

    public static readonly SceneDescriptor MainScene = new("scene/main.scene", "Main");

    // An element at 2 s for 4 s on layer 1 with a white rectangle.
    public static (Element Element, RectShape Shape) CreateElement()
    {
        var element = new Element
        {
            Name = { Value = "Clip" },
            Start = { Value = MediaTime.FromSeconds(2) },
            Length = { Value = MediaTime.FromSeconds(4) },
            ZIndex = { Value = 1 },
        };
        var shape = new RectShape { Fill = { Value = new SolidColorBrush(Colors.White) } };
        element.AddObject(shape);
        return (element, shape);
    }

    public static JsonObject ToJson(Element element) => CoreSerializer.SerializeToJsonObject(element);

    public static byte[] ToBytes(Element element) => ToBytes(ToJson(element));

    public static byte[] ToBytes(JsonNode node) => Encoding.UTF8.GetBytes(node.ToJsonString());

    // The JSON of the element's first object.
    public static JsonObject FirstObject(JsonObject element) => (JsonObject)element["Objects"]![0]!;

    public static ProjectChangeSet Detect(
        IReadOnlyDictionary<string, byte[]?> oldFiles,
        IReadOnlyDictionary<string, byte[]?> newFiles,
        params SceneDescriptor[] scenes
    )
    {
        return new ProjectChangeDetector().Detect(
            new ProjectFileSnapshot(oldFiles),
            new ProjectFileSnapshot(newFiles),
            new ProjectChangeContext(scenes)
        );
    }

    // Compares the element file at ElementPath on both sides.
    public static ProjectChangeSet DetectElement(byte[] oldBytes, byte[] newBytes)
    {
        return Detect(
            new Dictionary<string, byte[]?> { [ElementPath] = oldBytes },
            new Dictionary<string, byte[]?> { [ElementPath] = newBytes },
            MainScene
        );
    }

    public static ProjectChangeSet DetectElement(JsonNode oldJson, JsonNode newJson) =>
        DetectElement(ToBytes(oldJson), ToBytes(newJson));

    // The items of the one element that changed, or none when nothing did.
    public static IReadOnlyList<ProjectChange> DetectItems(byte[] oldBytes, byte[] newBytes) =>
        ItemsOf(DetectElement(oldBytes, newBytes));

    public static IReadOnlyList<ProjectChange> DetectItems(JsonNode oldJson, JsonNode newJson) =>
        ItemsOf(DetectElement(oldJson, newJson));

    private static IReadOnlyList<ProjectChange> ItemsOf(ProjectChangeSet changes)
    {
        Assert.That(changes.OtherFiles, Is.Empty);
        if (changes.Scenes.Count == 0)
        {
            return [];
        }

        Assert.That(changes.Scenes, Has.Count.EqualTo(1));
        Assert.That(changes.Scenes[0].Elements, Has.Count.EqualTo(1));
        Assert.That(changes.Scenes[0].Elements[0].Status, Is.EqualTo(ElementChangeStatus.Modified));
        return changes.Scenes[0].Elements[0].Items;
    }
}
