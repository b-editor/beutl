using System.Text.Json.Nodes;
using Beutl.Api.Services.SettingsSync;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Api.SettingsSync;

// A home is one environment until it shows up on another machine, OS or path (#5086).
[TestFixture]
public sealed class SettingsSyncEnvironmentTests
{
    private TemporaryDirectory _home = null!;
    private SettingsSyncLocalStore _store = null!;

    [SetUp]
    public void SetUp()
    {
        _home = new TemporaryDirectory();
        Directory.CreateDirectory(_home.Path);
        _store = new SettingsSyncLocalStore(_home.Path, "test");
    }

    [TearDown]
    public void TearDown() => _home.Dispose();

    [Test]
    public void The_same_home_keeps_its_environment()
    {
        string id = Load("PC-1", _home.Path).Id;

        Assert.Multiple(() =>
        {
            Assert.That(Load("PC-1", _home.Path).Id, Is.EqualTo(id));
            // The same path spelled with a trailing separator, and the machine name in another case.
            Assert.That(Load("pc-1", _home.Path + Path.DirectorySeparatorChar).Id, Is.EqualTo(id));
        });
    }

    [Test]
    public void A_copied_home_is_a_new_environment_and_drops_what_the_outbox_held()
    {
        SettingsSyncEnvironmentFile original = Load("PC-1", Path.Combine(_home.Path, "elsewhere"));
        _store.Locked(() => _store.WriteOutbox(new SettingsSyncOutboxFile
        {
            AccountId = "user-1",
            Entries =
            [
                new SettingsSyncOutboxEntry("settings", "Editor.FrameCacheMaxSize", SettingsSyncSlot.Environment,
                    JsonValue.Create(512), Removed: false, Sequence: 1),
            ],
        }));

        SettingsSyncEnvironmentFile copied = Load("PC-1", _home.Path);

        Assert.Multiple(() =>
        {
            Assert.That(copied.Id, Is.Not.EqualTo(original.Id));
            Assert.That(copied.HomePath, Is.EqualTo(SettingsSyncEnvironmentIdentity.NormalizeHomePath(_home.Path)));
            Assert.That(_store.Locked(_store.ReadOutbox).Entries, Is.Empty);
        });
    }

    [Test]
    public void Another_machine_or_OS_is_a_new_environment()
    {
        string id = Load("PC-1", _home.Path).Id;
        string otherMachine = Load("PC-2", _home.Path).Id;
        string otherOs = SettingsSyncEnvironmentIdentity.LoadOrCreate(
            _store, SettingsSyncEnvironmentIdentity.Create("PC-2", "LINUX", _home.Path)).Id;

        Assert.Multiple(() =>
        {
            Assert.That(otherMachine, Is.Not.EqualTo(id));
            Assert.That(otherOs, Is.Not.EqualTo(otherMachine));
        });
    }

    [Test]
    public void A_new_environment_is_named_after_the_machine_as_the_server_takes_names()
    {
        Assert.That(Load("PC\u0001-" + new string('x', 100), _home.Path).Name, Is.EqualTo("PC-" + new string('x', 77)));
    }

    private SettingsSyncEnvironmentFile Load(string machineName, string homePath)
        => SettingsSyncEnvironmentIdentity.LoadOrCreate(
            _store, SettingsSyncEnvironmentIdentity.Create(machineName, "WINDOWS", homePath));
}
