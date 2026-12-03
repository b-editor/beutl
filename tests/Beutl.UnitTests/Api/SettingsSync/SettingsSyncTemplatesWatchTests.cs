using Beutl.Editor.Components.SettingsSync;

namespace Beutl.UnitTests.Api.SettingsSync;

// The templates document's own watcher (#5193), which the other tests leave off.
[TestFixture]
public sealed class SettingsSyncTemplatesWatchTests
{
    private string _home = null!;
    private string _objects = null!;
    private string _nodes = null!;

    [SetUp]
    public void SetUp()
    {
        _home = Path.Combine(Path.GetTempPath(), "beutl-settings-sync-" + Guid.NewGuid().ToString("N"));
        _objects = Path.Combine(_home, "templates");
        _nodes = Path.Combine(_home, "nodeTemplates");
        Directory.CreateDirectory(_objects);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_home))
            Directory.Delete(_home, recursive: true);
    }

    // To a sync a folder that is gone tells nothing of its templates, while an empty one tells that all of them were
    // removed, which it then does in the cloud. So watching must not make a folder.
    [Test]
    public void Watching_makes_no_folder()
    {
        using var document = new SettingsSyncTemplatesDocument(_objects, _nodes);

        document.StartWatching();

        Assert.That(Directory.Exists(_nodes), Is.False);
    }

    [Test]
    public void A_folder_made_later_is_watched_from_the_next_sync_and_a_template_saved_in_it_is_noticed()
    {
        using var document = new SettingsSyncTemplatesDocument(_objects, _nodes);
        using var noticed = new ManualResetEventSlim();
        document.LocalChangeSuspected += _ => noticed.Set();
        document.StartWatching();

        // Each sync starts watching the folders that are there by then.
        Directory.CreateDirectory(_nodes);
        document.StartWatching();
        File.WriteAllText(Path.Combine(_nodes, "Glow.json"), "{ \"Nodes\": [] }");

        Assert.That(noticed.Wait(TimeSpan.FromSeconds(10)), Is.True);
    }
}
