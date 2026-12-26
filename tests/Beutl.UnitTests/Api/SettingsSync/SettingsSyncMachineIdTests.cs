using Beutl.Api.Services.SettingsSync;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Api.SettingsSync;

// The id settings sync tells a machine by, and the hash it keeps of it (#5136).
[TestFixture]
public sealed class SettingsSyncMachineIdTests
{
    private const string MachineId = "0f8fad5b-d9cb-469f-a165-70867728950e";
    private const string LinuxId = "0123456789abcdef0123456789abcdef";

    // The hashes are in users' homes, so neither the prefix nor how an id is spelled may change.
    [Test]
    public void The_hash_is_SHA256_of_the_prefixed_id_whatever_its_case_and_the_whitespace_around_it()
    {
        // printf '%s' 'beutl-settings-sync-machine-id-v1:0f8fad5b-d9cb-469f-a165-70867728950e' | sha256sum
        const string Expected = "6d267a4f407e2a7b589079da0e3f241a8cb960df62d56c1657f9657197842254";

        Assert.Multiple(() =>
        {
            Assert.That(SettingsSyncMachineId.Hash(MachineId), Is.EqualTo(Expected));
            Assert.That(SettingsSyncMachineId.Hash("  " + MachineId.ToUpperInvariant() + "\r\n"), Is.EqualTo(Expected));
            Assert.That(SettingsSyncMachineId.Hash(LinuxId), Is.Not.EqualTo(Expected));
        });
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase(" \n")]
    public void No_id_has_no_hash(string? machineId)
    {
        Assert.That(SettingsSyncMachineId.Hash(machineId), Is.Null);
    }

    [TestCase(LinuxId + "\n", LinuxId)]
    [TestCase("  0123456789ABCDEF0123456789ABCDEF \r\n", LinuxId)]
    [TestCase(null, null)]
    [TestCase("", null)]
    [TestCase("\n", null)]
    [TestCase("uninitialized\n", null)]
    [TestCase("0123456789abcdef0123456789abcde\n", null)]
    [TestCase("0123456789abcdef0123456789abcdef0\n", null)]
    [TestCase("0123456789abcdef0123456789abcdeg\n", null)]
    [TestCase("00000000000000000000000000000000\n", null)]
    public void A_Linux_machine_id_is_32_hexadecimal_digits_without_the_whitespace_around_them(
        string? text,
        string? expected
    )
    {
        Assert.That(SettingsSyncMachineId.ParseLinux(text), Is.EqualTo(expected));
    }

    [Test]
    public void The_first_Linux_file_that_holds_an_id_gives_it()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(directory.Path);
        string missing = Path.Combine(directory.Path, "missing");
        string empty = Path.Combine(directory.Path, "empty");
        string first = Path.Combine(directory.Path, "first");
        string second = Path.Combine(directory.Path, "second");
        File.WriteAllText(empty, "");
        File.WriteAllText(first, LinuxId + "\n");
        File.WriteAllText(second, "fedcba9876543210fedcba9876543210\n");

        Assert.Multiple(() =>
        {
            Assert.That(SettingsSyncMachineId.ReadLinux([first, second]), Is.EqualTo(LinuxId));
            Assert.That(
                SettingsSyncMachineId.ReadLinux([missing, empty, second]),
                Is.EqualTo("fedcba9876543210fedcba9876543210")
            );
            Assert.That(SettingsSyncMachineId.ReadLinux([missing, empty, directory.Path]), Is.Null);
        });
    }

    [TestCase("0F8FAD5B-D9CB-469F-A165-70867728950E", MachineId)]
    [TestCase(" {0f8fad5b-d9cb-469f-a165-70867728950e}\r\n", MachineId)]
    [TestCase("00000000-0000-0000-0000-000000000000", null)]
    [TestCase("not a GUID", null)]
    [TestCase("", null)]
    [TestCase(null, null)]
    public void A_GUID_machine_id_is_spelled_one_way_and_is_not_empty(string? text, string? expected)
    {
        Assert.That(SettingsSyncMachineId.ParseGuid(text), Is.EqualTo(expected));
    }

    // The reader of the OS the tests run on. The assertion is on a flag, so that a failure does not print the id.
    [Test]
    public void This_machine_s_id_is_read_as_its_OS_spells_it()
    {
        string? id = SettingsSyncMachineId.Read();

        bool expected = OperatingSystem.IsLinux()
            // A container may have no machine-id file.
            ? id is null || SettingsSyncMachineId.ParseLinux(id) == id
            : id is not null && SettingsSyncMachineId.ParseGuid(id) == id;

        Assert.That(expected, Is.True, "This machine's id is missing or is not spelled as its OS spells one.");
    }
}
