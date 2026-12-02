using Beutl.Configuration;

namespace Beutl.UnitTests.Configuration;

// What settings sync (#5190) needs of the preferences: an edit made here is told apart from a value a sync wrote.
[TestFixture]
public sealed class DefaultPreferencesTests
{
    private string _directory = null!;

    private string FilePath => Path.Combine(_directory, "preferences.json");

    [SetUp]
    public void SetUp() => _directory = Directory.CreateTempSubdirectory("preferences-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, true);

    [Test]
    public void Set_raises_Edited_with_the_key_once_the_value_is_saved()
    {
        var preferences = new DefaultPreferences(FilePath);
        var edited = new List<(string Key, string Saved)>();
        preferences.Edited += key => edited.Add((key, new DefaultPreferences(FilePath).Get(key, "none")));

        preferences.Set("Picker.PinnedItems", "[\"Inter\"]");
        preferences.Set("Picker.ShowTiles", false);
        preferences.Set<string?>("Picker.PinnedItems", null);

        Assert.That(edited, Is.EqualTo(new[]
        {
            ("Picker.PinnedItems", "[\"Inter\"]"),
            ("Picker.ShowTiles", "False"),
            ("Picker.PinnedItems", "none"),
        }));
    }

    [Test]
    public void SetWithoutNotifying_saves_the_value_and_raises_nothing()
    {
        var preferences = new DefaultPreferences(FilePath);
        preferences.Set("Picker.PinnedItems", "[\"Inter\"]");
        preferences.Set("Other.PinnedItems", "[\"Blur\"]");
        int edits = 0;
        preferences.Edited += _ => edits++;

        preferences.SetWithoutNotifying("Picker.PinnedItems", "[\"Inter\",\"Roboto\"]");
        preferences.SetWithoutNotifying("Other.PinnedItems", null);

        var saved = new DefaultPreferences(FilePath);
        Assert.Multiple(() =>
        {
            Assert.That(edits, Is.Zero);
            Assert.That(preferences.Get("Picker.PinnedItems", "none"), Is.EqualTo("[\"Inter\",\"Roboto\"]"));
            Assert.That(saved.Get("Picker.PinnedItems", "none"), Is.EqualTo("[\"Inter\",\"Roboto\"]"));
            Assert.That(saved.Get("Other.PinnedItems", "none"), Is.EqualTo("none"));
        });
    }

    [Test]
    public void The_default_store_is_the_public_one()
    {
        Assert.That(Preferences.DefaultStore, Is.SameAs(Preferences.Default));
    }
}
