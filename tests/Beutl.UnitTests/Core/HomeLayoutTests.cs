namespace Beutl.UnitTests.Core;

public class HomeLayoutTests
{
    private string _home = null!;

    [SetUp]
    public void SetUp() => _home = Directory.CreateTempSubdirectory("beutl-home-layout-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_home, recursive: true);

    [Test]
    public void A_new_home_has_its_files_in_folders()
    {
        string settings = HomeLayout.GetPath(_home, HomeLayout.Settings);

        Assert.That(settings, Is.EqualTo(Path.Combine(_home, "config", "settings.json")));
        Assert.That(Directory.Exists(Path.GetDirectoryName(settings)), Is.True, "The file can be written at once.");
        Assert.That(HomeLayout.GetPath(_home, HomeLayout.AgentThreads), Is.EqualTo(Path.Combine(_home, "state", "agent-threads")));
        Assert.That(HomeLayout.GetPath(_home, HomeLayout.Cef), Is.EqualTo(Path.Combine(_home, "components", "cef")));
        Assert.That(HomeLayout.GetPath(_home, HomeLayout.AgentModels), Is.EqualTo(Path.Combine(_home, "cache", "agent-models")));
    }

    // Whatever is missing in it: a file that is not there for a moment, as while it is replaced on Windows, must not
    // make this process begin a new one elsewhere.
    [Test]
    public void The_home_of_an_earlier_version_is_used_as_it_is()
    {
        Directory.CreateDirectory(Path.Combine(_home, "agent-threads"));

        foreach (string entry in HomeLayout.Entries)
            Assert.That(HomeLayout.GetPath(_home, entry), Is.EqualTo(Path.Combine(_home, entry)));
        Assert.That(Directory.GetFileSystemEntries(_home), Has.Length.EqualTo(1));
    }

    [Test]
    public void An_earlier_version_that_runs_on_a_new_home_later_does_not_take_it_back()
    {
        HomeLayoutMigrationResult result = HomeLayoutMigration.Run(_home, () => throw new InvalidOperationException("There is nothing to move."));
        File.WriteAllText(Path.Combine(_home, "settings.json"), "{}");

        Assert.That(result.Placed, Is.Empty);
        Assert.That(HomeLayout.ReadMarker(_home), Is.EquivalentTo(HomeLayout.Entries));
        Assert.That(HomeLayout.GetPath(_home, HomeLayout.Settings), Is.EqualTo(Path.Combine(_home, "config", "settings.json")));
    }

    [Test]
    public void Only_the_recorded_entries_are_looked_for_in_their_folders()
    {
        HomeLayout.WriteMarker(_home, [HomeLayout.Settings]);

        Assert.That(HomeLayout.GetPath(_home, HomeLayout.Settings), Is.EqualTo(Path.Combine(_home, "config", "settings.json")));
        Assert.That(HomeLayout.GetPath(_home, HomeLayout.Browser), Is.EqualTo(Path.Combine(_home, "browser")));
    }

    [TestCase("")]
    [TestCase("[]")]
    [TestCase("{ \"entries\": 5 }")]
    [TestCase("{ \"entries\": [5] }")]
    [TestCase("{ \"entries\": [], \"entries\": [] }")]
    public void A_damaged_record_still_says_that_the_home_has_the_layout(string content)
    {
        HomeLayout.WriteMarker(_home, HomeLayout.Entries);
        File.WriteAllText(Path.Combine(_home, "state", "home-layout.json"), content);

        Assert.That(HomeLayout.ReadMarker(_home), Is.EquivalentTo(HomeLayout.Entries));
    }
}
