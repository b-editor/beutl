using System.Text.Json.Nodes;
using Beutl.Configuration;
using Beutl.Serialization;

namespace Beutl.UnitTests.Configuration;

[TestFixture]
public class EditorConfigSharedMediaFoldersTests
{
    [Test]
    public void Serialize_AlwaysWritesTheKeyEvenWhenNoFolderIsSet()
    {
        var config = new EditorConfig();

        JsonObject json = CoreSerializer.SerializeToJsonObject(config);

        Assert.That(json[nameof(EditorConfig.SharedMediaFolders)], Is.InstanceOf<JsonObject>().And.Empty);
    }

    [Test]
    public void Deserialize_KeepsOnlyValidNamesAndAbsoluteFolderPaths()
    {
        string folder = Path.Combine(Path.GetTempPath(), "beutl-media-test", "footage");
        var json = new JsonObject
        {
            [nameof(EditorConfig.SharedMediaFolders)] = new JsonObject
            {
                ["footage"] = folder,
                ["a/b"] = folder,
                ["relative"] = "relative/folder",
            },
        };
        var config = new EditorConfig();

        CoreSerializer.PopulateFromJsonObject(config, json);

        Assert.That(config.SharedMediaFolders.Keys, Is.EqualTo(new[] { "footage" }));
        Assert.That(config.SharedMediaFolders["footage"], Is.EqualTo(folder));
    }

    [Test]
    public void CreateSharedMediaFolders_UsesTheEntriesAndTheDefaultRoot()
    {
        string folder = Path.Combine(Path.GetTempPath(), "beutl-media-test", "footage");
        var config = new EditorConfig();
        config.SharedMediaFolders["footage"] = folder;

        SharedMediaFolders folders = config.CreateSharedMediaFolders();

        Assert.Multiple(() =>
        {
            Assert.That(
                folders.Locations["footage"],
                Is.EqualTo(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)))
            );
            Assert.That(folders.DefaultRoot, Is.EqualTo(SharedMediaFolders.Default.DefaultRoot));
            Assert.That(
                folders.GetLocation("other"),
                Is.EqualTo(Path.Combine(SharedMediaFolders.Default.DefaultRoot, "other"))
            );
        });
    }
}
