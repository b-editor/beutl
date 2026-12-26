using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Sessions;
using Beutl.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.AgentToolkit.Tests.Sessions;

[TestFixture]
public sealed class ProfileSharedMediaFoldersTests
{
    private string _profile = null!;

    [SetUp]
    public void SetUp() => _profile = Directory.CreateTempSubdirectory("beutl-profile-folders-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_profile, recursive: true);

    [Test]
    public void The_server_takes_the_shared_media_folders_from_the_profile_settings()
    {
        string footage = Path.Combine(_profile, "media", "footage");
        File.WriteAllText(
            Path.Combine(_profile, "settings.json"),
            new JsonObject
            {
                ["Editor"] = new JsonObject
                {
                    ["SharedMediaFolders"] = new JsonObject
                    {
                        ["footage"] = footage,
                        ["relative"] = Path.Combine("media", "relative"),
                        ["a/b"] = footage,
                        ["number"] = 5,
                    },
                },
            }.ToJsonString()
        );

        using ServiceProvider services = new ServiceCollection().AddAgentToolkitServer(_profile).BuildServiceProvider();
        GlobalConfiguration configuration = services.GetRequiredService<GlobalConfiguration>();

        Assert.That(
            configuration.EditorConfig.SharedMediaFolders,
            Is.EquivalentTo(new Dictionary<string, string> { ["footage"] = footage })
        );
    }

    [TestCase(null)]
    [TestCase("not json")]
    [TestCase("[1, 2]")]
    [TestCase("{\"Editor\": 5}")]
    [TestCase("{\"Editor\": {\"SharedMediaFolders\": [\"footage\"]}}")]
    [TestCase("{\"Editor\": {}, \"Editor\": {}}")]
    [TestCase("{\"Editor\": {\"SharedMediaFolders\": {\"footage\": \"/a\", \"footage\": \"/b\"}}}")]
    public void A_missing_or_unexpected_settings_file_gives_no_folders(string? contents)
    {
        if (contents is not null)
            File.WriteAllText(Path.Combine(_profile, "settings.json"), contents);
        var editor = new EditorConfig();

        Assert.DoesNotThrow(() => ProfileSharedMediaFolders.Read(editor, _profile));
        Assert.That(editor.SharedMediaFolders, Is.Empty);
    }
}
