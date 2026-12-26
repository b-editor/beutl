using System.Text.Json.Nodes;
using Beutl.Api.Services.SettingsSync;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Api.SettingsSync;

// A home is one environment until it shows up on another machine, OS or path (#5086). A machine is told by its id, and
// by its name only where it has none (#5136).
[TestFixture]
public sealed class SettingsSyncEnvironmentTests
{
    // Machine ids as an OS gives them. Only their hashes may reach a file.
    private const string MachineA = "0F8FAD5B-D9CB-469F-A165-70867728950E";
    private const string MachineB = "7c9e6679-7425-40de-944b-e07fc1f90ae7";

    private TemporaryDirectory _home = null!;
    private SettingsSyncLocalStore _store = null!;

    private string EnvironmentFile => Path.Combine(_store.FolderPath, "environment.json");

    [SetUp]
    public void SetUp()
    {
        _home = new TemporaryDirectory();
        Directory.CreateDirectory(_home.Path);
        _store = new SettingsSyncLocalStore(_home.Path, SettingsSyncTestProcess.ServerKey);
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
        RecordAnEdit();

        SettingsSyncEnvironmentFile copied = Load("PC-1", _home.Path);

        Assert.Multiple(() =>
        {
            Assert.That(copied.Id, Is.Not.EqualTo(original.Id));
            Assert.That(copied.HomePath, Is.EqualTo(SettingsSyncEnvironmentIdentity.NormalizeHomePath(_home.Path)));
            Assert.That(Outbox(), Is.Empty);
        });
    }

    [Test]
    public void Another_machine_or_OS_is_a_new_environment()
    {
        string id = Load("PC-1", _home.Path).Id;
        string otherMachine = Load("PC-2", _home.Path).Id;
        string otherOs = SettingsSyncEnvironmentIdentity
            .LoadOrCreate(_store, SettingsSyncEnvironmentIdentity.Create("PC-2", "LINUX", _home.Path))
            .Id;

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

    [Test]
    public void A_renamed_machine_keeps_its_environment_and_what_the_outbox_held()
    {
        SettingsSyncEnvironmentFile original = Load("PC-1", _home.Path, MachineA);
        RecordAnEdit();

        SettingsSyncEnvironmentFile renamed = Load("Studio-PC", _home.Path, MachineA);

        Assert.Multiple(() =>
        {
            Assert.That(renamed.Id, Is.EqualTo(original.Id));
            Assert.That(Outbox(), Has.Count.EqualTo(1));
            // The file follows the machine's name. The environment keeps the name it has.
            Assert.That(ReadFile().MachineName, Is.EqualTo("Studio-PC"));
            Assert.That(ReadFile().Name, Is.EqualTo("PC-1"));
        });
    }

    [Test]
    public void Another_machine_id_is_a_new_environment_and_drops_what_the_outbox_held()
    {
        SettingsSyncEnvironmentFile original = Load("PC-1", _home.Path, MachineA);
        RecordAnEdit();

        // The home on another machine of the same name, OS and path, as a restored disk image is.
        SettingsSyncEnvironmentFile other = Load("PC-1", _home.Path, MachineB);

        Assert.Multiple(() =>
        {
            Assert.That(other.Id, Is.Not.EqualTo(original.Id));
            Assert.That(ReadFile().MachineIdHash, Is.EqualTo(SettingsSyncMachineId.Hash(MachineB)));
            Assert.That(Outbox(), Is.Empty);
        });
    }

    [Test]
    public void A_machine_without_an_id_is_told_by_its_name()
    {
        SettingsSyncEnvironmentFile original = Load("PC-1", _home.Path);
        string sameName = Load("PC-1", _home.Path).Id;
        string otherName = Load("PC-2", _home.Path).Id;

        Assert.Multiple(() =>
        {
            Assert.That(original.MachineIdHash, Is.Null);
            Assert.That(sameName, Is.EqualTo(original.Id));
            Assert.That(otherName, Is.Not.EqualTo(original.Id));
        });
    }

    // One failed read of the id must not cost a home its environment and its outbox.
    [Test]
    public void A_machine_whose_id_cannot_be_read_any_more_is_told_by_its_name_and_the_file_keeps_the_id()
    {
        SettingsSyncEnvironmentFile original = Load("PC-1", _home.Path, MachineA);
        RecordAnEdit();

        string unread = Load("PC-1", _home.Path).Id;
        string? keptHash = ReadFile().MachineIdHash;
        int keptEdits = Outbox().Count;
        // The id counts again once it is read, and without it another name is another machine.
        string readAgain = Load("Studio-PC", _home.Path, MachineA).Id;
        string otherName = Load("PC-2", _home.Path).Id;

        Assert.Multiple(() =>
        {
            Assert.That(unread, Is.EqualTo(original.Id));
            Assert.That(keptHash, Is.EqualTo(SettingsSyncMachineId.Hash(MachineA)));
            Assert.That(keptEdits, Is.EqualTo(1));
            Assert.That(readAgain, Is.EqualTo(original.Id));
            Assert.That(otherName, Is.Not.EqualTo(original.Id));
        });
    }

    // Builds from before #5136 wrote environment.json without a machine id.
    [Test]
    public void A_file_without_a_machine_id_keeps_its_environment_and_takes_the_id()
    {
        const string Id = "3f2504e0-4f89-41d3-9a0c-0305e82c3301";
        WriteFileWithoutMachineId(Id, "PC-1");
        RecordAnEdit();

        SettingsSyncEnvironmentFile upgraded = Load("PC-1", _home.Path, MachineA);
        string? writtenHash = ReadFile().MachineIdHash;
        int keptEdits = Outbox().Count;
        // From then on the id tells the machine.
        string renamed = Load("Studio-PC", _home.Path, MachineA).Id;

        Assert.Multiple(() =>
        {
            Assert.That(upgraded.Id, Is.EqualTo(Id));
            Assert.That(upgraded.Name, Is.EqualTo("Studio"));
            Assert.That(writtenHash, Is.EqualTo(SettingsSyncMachineId.Hash(MachineA)));
            Assert.That(keptEdits, Is.EqualTo(1));
            Assert.That(renamed, Is.EqualTo(Id));
        });
    }

    [Test]
    public void A_file_without_a_machine_id_from_a_machine_of_another_name_is_a_new_environment()
    {
        const string Id = "3f2504e0-4f89-41d3-9a0c-0305e82c3301";
        WriteFileWithoutMachineId(Id, "PC-1");

        Assert.That(Load("PC-2", _home.Path, MachineA).Id, Is.Not.EqualTo(Id));
    }

    [Test]
    public void The_file_holds_the_hash_and_never_the_machine_id()
    {
        SettingsSyncEnvironmentIdentity identity = SettingsSyncEnvironmentIdentity.Create(
            "PC-1",
            "WINDOWS",
            _home.Path,
            MachineA
        );
        SettingsSyncEnvironmentIdentity.LoadOrCreate(_store, identity);

        string file = File.ReadAllText(EnvironmentFile);

        Assert.Multiple(() =>
        {
            Assert.That(file, Does.Contain(SettingsSyncMachineId.Hash(MachineA)));
            Assert.That(file, Does.Not.Contain(MachineA).IgnoreCase);
            Assert.That(file, Does.Not.Contain(MachineA.Replace("-", "")).IgnoreCase);
            // A record prints its members, as a log of it would.
            Assert.That(identity.ToString(), Does.Not.Contain(MachineA).IgnoreCase);
        });
    }

    // Renaming an environment writes its whole file again.
    [Test]
    public async Task Renaming_the_environment_keeps_the_machine_id_in_its_file()
    {
        string id;
        using (
            var process = new SettingsSyncTestProcess(
                new FakeSettingsSyncServer(),
                _home.Path,
                "PC-1",
                machineId: MachineA
            )
        )
        {
            id = process.EnvironmentId;
            process.SignIn("user-1");
            await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
            await process.Service.RenameEnvironmentAsync("Studio");
        }

        SettingsSyncEnvironmentFile file = ReadFile();
        string renamedMachine = Load("Studio-PC", _home.Path, MachineA).Id;

        Assert.Multiple(() =>
        {
            Assert.That(file.Name, Is.EqualTo("Studio"));
            Assert.That(file.MachineIdHash, Is.EqualTo(SettingsSyncMachineId.Hash(MachineA)));
            Assert.That(renamedMachine, Is.EqualTo(id));
        });
    }

    [Test]
    public void The_identity_of_this_machine_keeps_the_hash_of_the_id_it_reads()
    {
        Assert.Multiple(() =>
        {
            Assert.That(
                SettingsSyncEnvironmentIdentity.ForThisMachine(_home.Path, () => MachineA).MachineIdHash,
                Is.EqualTo(SettingsSyncMachineId.Hash(MachineA))
            );
            Assert.That(SettingsSyncEnvironmentIdentity.ForThisMachine(_home.Path, () => null).MachineIdHash, Is.Null);
            // Left alone, it reads this machine's.
            Assert.That(
                SettingsSyncEnvironmentIdentity.ForThisMachine(_home.Path).MachineIdHash,
                Is.EqualTo(SettingsSyncMachineId.Hash(SettingsSyncMachineId.Read()))
            );
        });
    }

    private SettingsSyncEnvironmentFile Load(string machineName, string homePath, string? machineId = null) =>
        SettingsSyncEnvironmentIdentity.LoadOrCreate(
            _store,
            SettingsSyncEnvironmentIdentity.Create(machineName, "WINDOWS", homePath, machineId)
        );

    private SettingsSyncEnvironmentFile ReadFile() => _store.Locked(() => _store.ReadEnvironment())!;

    private List<SettingsSyncOutboxEntry> Outbox() => _store.Locked(_store.ReadOutbox).Entries;

    private void RecordAnEdit() =>
        _store.Locked(() =>
            _store.WriteOutbox(
                new SettingsSyncOutboxFile
                {
                    AccountId = "user-1",
                    Entries =
                    [
                        new SettingsSyncOutboxEntry(
                            "settings",
                            "Editor.FrameCacheMaxSize",
                            SettingsSyncSlot.Environment,
                            JsonValue.Create(512),
                            Removed: false,
                            Sequence: 1
                        ),
                    ],
                }
            )
        );

    // The file as those builds wrote it, for this home on a Windows machine.
    private void WriteFileWithoutMachineId(string id, string machineName)
    {
        var file = new JsonObject
        {
            ["id"] = id,
            ["machineName"] = machineName,
            ["os"] = "WINDOWS",
            ["homePath"] = SettingsSyncEnvironmentIdentity.NormalizeHomePath(_home.Path),
            ["name"] = "Studio",
        };
        Directory.CreateDirectory(_store.FolderPath);
        File.WriteAllText(EnvironmentFile, file.ToJsonString());
    }
}
