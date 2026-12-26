using System.Text.Json.Nodes;
using Beutl.Api.Services.SettingsSync;
using Beutl.Editor.Components.SettingsSync;

namespace Beutl.UnitTests.Api.SettingsSync;

// The templates document (#5193): object templates and node templates as files that every Beutl on a home shares, each
// one a document of its own beside an index.
[TestFixture]
public sealed class SettingsSyncTemplatesTests
{
    private const string Account = SettingsSyncTemplatesTestWorld.Account;
    private const string Templates = SettingsSyncTemplatesTestWorld.Templates;
    private const string List = SettingsSyncTemplatesTestWorld.List;
    private const string Settings = SettingsSyncSettingsDocument.DocumentName;
    private const string Keymap = SettingsSyncKeymapDocument.DocumentName;

    private static readonly Guid s_title = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid s_other = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly Guid s_third = Guid.Parse("33333333-3333-4333-8333-333333333333");
    private static readonly string s_titleKey = SettingsSyncTemplatesDocument.ObjectKey(s_title);
    private static readonly string s_otherKey = SettingsSyncTemplatesDocument.ObjectKey(s_other);
    private static readonly string s_thirdKey = SettingsSyncTemplatesDocument.ObjectKey(s_third);
    private static readonly string s_glowKey = SettingsSyncTemplatesDocument.NodeKey("Glow");

    private SettingsSyncTemplatesTestWorld _world = null!;

    [SetUp]
    public void SetUp() => _world = new SettingsSyncTemplatesTestWorld();

    [TearDown]
    public void TearDown() => _world.Dispose();

    [Test]
    public async Task A_template_added_on_one_environment_arrives_on_the_other_byte_for_byte()
    {
        (SettingsSyncTemplatesTestProcess first, SettingsSyncTemplatesTestProcess second) =
            await TwoEnvironmentsAsync();
        // A byte order mark, text outside ASCII and a number the server would write another way.
        string title = (char)0xFEFF + Object(s_title, "日本語 \\\"quoted\\\" \U0001F600");
        string glow = Node("x");

        first.WriteObject("Title", title);
        first.WriteNode("Glow", glow);
        await first.NoticeAsync();
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(second.ReadObject("Title"), Is.EqualTo(title));
            Assert.That(second.ReadNode("Glow"), Is.EqualTo(glow));
            Assert.That(
                _world.CloudEntries().Select(pair => pair.Key),
                Is.EquivalentTo(new[] { s_titleKey, s_glowKey })
            );
            // The index: the display name, the hash of the file's text and the document that holds it.
            Assert.That(
                _world.CloudEntry(s_titleKey)!.ToJsonString(),
                Is.EqualTo(
                    new JsonObject
                    {
                        ["name"] = "Title",
                        ["hash"] = SettingsSyncTemplatesDocument.HashOf(title),
                        ["document"] = SettingsSyncTemplatesDocument.PartName(s_titleKey),
                    }.ToJsonString()
                )
            );
            Assert.That(_world.CloudText(s_titleKey), Is.EqualTo(title));
            Assert.That(_world.CloudText(s_glowKey), Is.EqualTo(glow));
            Assert.That(first.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));
            Assert.That(first.Status.PartsLeftLocal, Is.Null);
        });
    }

    [Test]
    public void A_parts_name_is_one_the_server_takes_and_follows_from_the_key()
    {
        string name = SettingsSyncTemplatesDocument.PartName(s_titleKey);

        Assert.Multiple(() =>
        {
            Assert.That(name, Does.Match("^tpl-[a-z2-7]{26}$"));
            Assert.That(SettingsSyncTemplatesDocument.PartName(s_titleKey), Is.EqualTo(name));
            Assert.That(SettingsSyncTemplatesDocument.PartName(s_otherKey), Is.Not.EqualTo(name));
            Assert.That(
                SettingsSyncTemplatesDocument.PartName(SettingsSyncTemplatesDocument.NodeKey("日本語 / x")),
                Does.Match("^tpl-[a-z2-7]{26}$")
            );
        });
    }

    [Test]
    public async Task A_change_made_on_one_environment_replaces_the_file_on_the_other()
    {
        (SettingsSyncTemplatesTestProcess first, SettingsSyncTemplatesTestProcess second) =
            await TwoWithTitleAndGlowAsync();
        string title = Object(s_title, "changed");
        string glow = Node("changed");

        first.WriteObject("Title", title);
        first.WriteNode("Glow", glow);
        await first.NoticeAsync();
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(second.ReadObject("Title"), Is.EqualTo(title));
            Assert.That(second.ReadNode("Glow"), Is.EqualTo(glow));
            Assert.That(_world.CloudText(s_titleKey), Is.EqualTo(title));
            Assert.That(_world.Parts(), Has.Length.EqualTo(2));
        });

        // And back: the second environment's edit of what it received.
        string again = Object(s_title, "changed again");
        second.WriteObject("Title", again);
        await second.NoticeAsync();
        await first.SyncAsync();
        Assert.That(first.ReadObject("Title"), Is.EqualTo(again));
    }

    [Test]
    public async Task A_renamed_object_template_keeps_its_id_and_the_other_environment_renames_its_file()
    {
        (SettingsSyncTemplatesTestProcess first, SettingsSyncTemplatesTestProcess second) =
            await TwoWithTitleAndGlowAsync();
        string text = first.ReadObject("Title")!;
        int mark = _world.Server.Requests.Count;

        first.RenameObject("Title", "Renamed");
        await first.NoticeAsync();
        string[] upload = _world.RequestsSince(mark);
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            // The text did not change, so its part is neither read nor written.
            Assert.That(upload, Is.EqualTo(new[] { List, $"GET {Templates}", $"PUT {Templates}" }));
            Assert.That(_world.RequestsSince(mark).Where(IsAboutAPart), Is.Empty);
            Assert.That(second.ObjectNames(), Is.EqualTo(new[] { "Renamed" }));
            Assert.That(second.ReadObject("Renamed"), Is.EqualTo(text));
            Assert.That(_world.CloudEntry(s_titleKey)!["name"]!.GetValue<string>(), Is.EqualTo("Renamed"));
            Assert.That(_world.CloudEntries(), Has.Count.EqualTo(2));
        });
    }

    [Test]
    public async Task A_renamed_node_template_is_a_removal_and_an_addition()
    {
        (SettingsSyncTemplatesTestProcess first, SettingsSyncTemplatesTestProcess second) =
            await TwoWithTitleAndGlowAsync();
        string text = first.ReadNode("Glow")!;
        string shineKey = SettingsSyncTemplatesDocument.NodeKey("Shine");

        first.RenameNode("Glow", "Shine");
        await first.NoticeAsync();
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(second.NodeNames(), Is.EqualTo(new[] { "Shine" }));
            Assert.That(second.ReadNode("Shine"), Is.EqualTo(text));
            Assert.That(
                _world.CloudEntries().Select(pair => pair.Key),
                Is.EquivalentTo(new[] { s_titleKey, shineKey })
            );
            Assert.That(
                _world.Parts(),
                Is.EquivalentTo(
                    new[]
                    {
                        SettingsSyncTemplatesDocument.PartName(s_titleKey),
                        SettingsSyncTemplatesDocument.PartName(shineKey),
                    }
                )
            );
        });
    }

    [Test]
    public async Task A_template_removed_on_one_environment_is_removed_from_the_cloud_and_from_the_other()
    {
        (SettingsSyncTemplatesTestProcess first, SettingsSyncTemplatesTestProcess second) =
            await TwoWithTitleAndGlowAsync();
        int mark = _world.Server.Requests.Count;

        first.DeleteObject("Title");
        first.DeleteNode("Glow");
        await first.NoticeAsync();
        string[] removal = _world.RequestsSince(mark);
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            // The index first, then the parts it no longer names.
            Assert.That(
                removal,
                Is.EqualTo(
                    new[]
                    {
                        List,
                        $"GET {Templates}",
                        $"PUT {Templates}",
                        $"DELETE {SettingsSyncTemplatesDocument.PartName(s_glowKey)}",
                        $"DELETE {SettingsSyncTemplatesDocument.PartName(s_titleKey)}",
                    }
                )
            );
            Assert.That(_world.CloudEntries(), Is.Empty);
            Assert.That(_world.Parts(), Is.Empty);
            Assert.That(second.ObjectNames(), Is.Empty);
            Assert.That(second.NodeNames(), Is.Empty);
            Assert.That(first.HomeEntries(), Is.Empty);
            Assert.That(second.HomeEntries(), Is.Empty);
        });

        // Nothing comes back.
        await first.SyncAsync();
        await second.SyncAsync();
        Assert.Multiple(() =>
        {
            Assert.That(first.ObjectNames().Concat(first.NodeNames()), Is.Empty);
            Assert.That(_world.CloudEntries(), Is.Empty);
        });
    }

    // The home's copy of the index belongs to the home. A second process there that has not synced since compares the
    // files with what the first one synced, and so takes a template that was removed elsewhere for removed, not for new.
    [Test]
    public async Task A_stale_second_process_on_the_home_does_not_bring_a_removed_template_back()
    {
        string home = _world.NewHome();
        SettingsSyncTemplatesTestProcess running = await _world.LaunchAsync(home, "PC-1");
        SettingsSyncTemplatesTestProcess stale = await _world.LaunchAsync(home, "PC-1");
        SettingsSyncTemplatesTestProcess other = await _world.LaunchAsync("PC-2");
        await running.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        await other.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        // The stale process synced once, before the template existed.
        await stale.SyncAsync();

        other.WriteObject("Title", Object(s_title));
        other.WriteNode("Glow", Node());
        await other.NoticeAsync();
        // The running process writes the files into the home both share.
        await running.SyncAsync();
        Assert.That(stale.ObjectNames().Concat(stale.NodeNames()), Is.EqualTo(new[] { "Title", "Glow" }));

        other.DeleteObject("Title");
        other.DeleteNode("Glow");
        await other.NoticeAsync();
        int mark = _world.Server.Requests.Count;

        // The files are still there, and this process never saw them.
        await stale.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(
                _world.RequestsSince(mark).Where(request => request.StartsWith("PUT ", StringComparison.Ordinal)),
                Is.Empty
            );
            Assert.That(_world.CloudEntries(), Is.Empty);
            Assert.That(_world.Parts(), Is.Empty);
            Assert.That(stale.ObjectNames().Concat(stale.NodeNames()), Is.Empty);
        });

        // Nor does the process that wrote them bring them back.
        await running.SyncAsync();
        await other.SyncAsync();
        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudEntries(), Is.Empty);
            Assert.That(other.ObjectNames().Concat(other.NodeNames()), Is.Empty);
        });
    }

    [Test]
    public async Task Of_two_processes_on_a_home_the_second_does_not_upload_again_what_the_first_did()
    {
        string home = _world.NewHome();
        SettingsSyncTemplatesTestProcess first = await _world.LaunchAsync(home, "PC-1");
        SettingsSyncTemplatesTestProcess second = await _world.LaunchAsync(home, "PC-1");
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        await second.SyncAsync();

        first.WriteObject("Title", Object(s_title));
        await first.NoticeAsync();
        int mark = _world.Server.Requests.Count;
        await second.ActivateAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_world.RequestsSince(mark), Is.EqualTo(new[] { List, $"GET {Templates}" }));
            Assert.That(second.ObjectNames(), Is.EqualTo(new[] { "Title" }));
        });
    }

    [Test]
    public async Task A_template_edited_here_and_removed_elsewhere_goes_up_again()
    {
        (SettingsSyncTemplatesTestProcess first, SettingsSyncTemplatesTestProcess second) =
            await TwoWithTitleAndGlowAsync();
        string edited = Object(s_title, "edited");

        second.WriteObject("Title", edited);
        first.DeleteObject("Title");
        await first.NoticeAsync();
        await second.NoticeAsync();
        await first.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudText(s_titleKey), Is.EqualTo(edited));
            Assert.That(first.ReadObject("Title"), Is.EqualTo(edited));
            Assert.That(second.ReadObject("Title"), Is.EqualTo(edited));
        });
    }

    [Test]
    public async Task A_template_removed_here_and_edited_elsewhere_since_comes_back()
    {
        (SettingsSyncTemplatesTestProcess first, SettingsSyncTemplatesTestProcess second) =
            await TwoWithTitleAndGlowAsync();
        string edited = Object(s_title, "edited");

        first.WriteObject("Title", edited);
        await first.NoticeAsync();
        second.DeleteObject("Title");
        await second.NoticeAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudText(s_titleKey), Is.EqualTo(edited));
            Assert.That(second.ReadObject("Title"), Is.EqualTo(edited));
        });
    }

    [Test]
    public async Task A_packages_templates_and_other_subfolders_are_never_uploaded_and_a_sync_never_removes_them()
    {
        (SettingsSyncTemplatesTestProcess first, SettingsSyncTemplatesTestProcess second) =
            await TwoEnvironmentsAsync();
        string packaged = Object(s_other, "from a package");
        string nested = Object(s_third, "the user's own subfolder");
        foreach (SettingsSyncTemplatesTestProcess process in (SettingsSyncTemplatesTestProcess[])[first, second])
        {
            process.WriteObject(Path.Combine("Pack", "Theirs"), packaged);
            File.WriteAllText(Path.Combine(process.Objects, "Pack", ".beutl-package-owner"), "pack");
            process.WriteObject(Path.Combine("Sub", "Nested"), nested);
        }

        first.WriteObject("Title", Object(s_title));
        await first.NoticeAsync();
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudEntries().Select(pair => pair.Key), Is.EqualTo(new[] { s_titleKey }));
            Assert.That(_world.Parts(), Has.Length.EqualTo(1));
            Assert.That(second.ObjectNames(), Is.EqualTo(new[] { "Title" }));
        });

        // A removal, and a turn of both environments, leave the folders as they are.
        first.DeleteObject("Title");
        await first.NoticeAsync();
        await second.SyncAsync();
        await first.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudEntries(), Is.Empty);
            foreach (SettingsSyncTemplatesTestProcess process in (SettingsSyncTemplatesTestProcess[])[first, second])
            {
                Assert.That(process.ObjectNames(), Is.Empty);
                Assert.That(process.ReadObject(Path.Combine("Pack", "Theirs")), Is.EqualTo(packaged));
                Assert.That(File.Exists(Path.Combine(process.Objects, "Pack", ".beutl-package-owner")), Is.True);
                Assert.That(process.ReadObject(Path.Combine("Sub", "Nested")), Is.EqualTo(nested));
            }
        });
    }

    // The index is what another environment wrote. A name in it only ever becomes a file at the top level of the
    // templates folders.
    [Test]
    public async Task A_name_from_the_cloud_never_writes_into_a_packages_folder_or_outside_the_templates_folders()
    {
        (_, SettingsSyncTemplatesTestProcess second) = await TwoWithTitleAndGlowAsync();
        string packaged = Object(s_other, "from a package");
        second.WriteObject(Path.Combine("Pack", "Theirs"), packaged);
        string text = Object(s_third, "sent under a path");
        string evilKey = SettingsSyncTemplatesDocument.NodeKey("../evil");
        string node = Node("a node under a path");
        _world.Server.Write(
            Account,
            SettingsSyncTemplatesDocument.PartName(s_thirdKey),
            SettingsSyncTemplatesDocument.PartContent(text)
        );
        _world.Server.Write(
            Account,
            SettingsSyncTemplatesDocument.PartName(evilKey),
            SettingsSyncTemplatesDocument.PartContent(node)
        );
        _world.Server.Update(Account, Templates, content =>
        {
            JsonObject entries = content["entries"]!.AsObject();
            // An existing template renamed to a path, a new one named by one, and a node template whose key is one.
            entries[s_titleKey]!["name"] = "Pack/Theirs";
            entries[s_thirdKey] = Entry("..\\..\\escaped", text, s_thirdKey);
            entries[evilKey] = Entry("../evil", node, evilKey);
        });

        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(second.ReadObject(Path.Combine("Pack", "Theirs")), Is.EqualTo(packaged));
            Assert.That(second.ObjectNames(), Is.EqualTo(new[] { ".._.._escaped", "Pack_Theirs" }));
            Assert.That(second.ReadObject(".._.._escaped"), Is.EqualTo(text));
            Assert.That(second.NodeNames(), Is.EqualTo(new[] { "Glow" }));
            Assert.That(Directory.EnumerateFiles(second.Process.Home, "*evil*", SearchOption.AllDirectories), Is.Empty);
            Assert.That(
                Directory
                    .EnumerateFiles(second.Process.Home, "*escaped*", SearchOption.AllDirectories)
                    .Select(Path.GetFileName),
                Is.EqualTo(new[] { ".._.._escaped.json" })
            );
            Assert.That(Directory.EnumerateFiles(Path.GetDirectoryName(second.Process.Home)!, "*escaped*"), Is.Empty);
        });

        // The names the cloud gave stay the cloud's: the files' names here do not go up as renames.
        await second.SyncAsync();
        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudEntry(s_titleKey)!["name"]!.GetValue<string>(), Is.EqualTo("Pack/Theirs"));
            Assert.That(_world.CloudEntry(s_thirdKey)!["name"]!.GetValue<string>(), Is.EqualTo("..\\..\\escaped"));
            Assert.That(_world.CloudEntries().ContainsKey(evilKey), Is.True);
        });
    }

    // Upload: the parts, then the index. Removal: the index, then the parts. So at no moment does the index name a
    // document that is not there, also when another environment's write makes an upload start over.
    [Test]
    public async Task No_index_ever_names_a_document_that_is_not_there()
    {
        _world.CheckTheIndexAtEveryWrite();
        SettingsSyncTemplatesTestProcess first = await _world.LaunchAsync("PC-1");
        SettingsSyncTemplatesTestProcess second = await _world.LaunchAsync("PC-2");
        first.WriteObject("Title", Object(s_title));
        first.WriteNode("Glow", Node());
        int mark = _world.Server.Requests.Count;
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        string[] turnOn = [.. _world.RequestsSince(mark).Where(IsAboutTemplates)];
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);

        // A change, an addition and a removal in one sync, while the other environment writes the index in between.
        first.WriteObject("Title", Object(s_title, "changed"));
        first.WriteObject("Other", Object(s_other));
        first.DeleteNode("Glow");
        bool raced = false;
        _world.Server.BeforePut = async (_, name) =>
        {
            if (name != Templates || raced)
                return;

            raced = true;
            second.WriteObject("Third", Object(s_third));
            await second.SyncAsync();
        };
        mark = _world.Server.Requests.Count;
        await first.SyncAsync();
        _world.Server.BeforePut = null;
        string[] sync = [.. _world.RequestsSince(mark).Where(IsAboutTemplates)];
        await second.SyncAsync();
        second.DeleteObject("Other");
        second.DeleteObject("Third");
        await second.NoticeAsync();
        await first.SyncAsync();

        string title = SettingsSyncTemplatesDocument.PartName(s_titleKey);
        string other = SettingsSyncTemplatesDocument.PartName(s_otherKey);
        string third = SettingsSyncTemplatesDocument.PartName(s_thirdKey);
        string glow = SettingsSyncTemplatesDocument.PartName(s_glowKey);
        Assert.Multiple(() =>
        {
            Assert.That(raced, Is.True);
            Assert.That(_world.BrokenIndexes, Is.Empty);
            // Turning it on creates the index, empty, then the parts in the order of their keys, then names them.
            Assert.That(
                turnOn,
                Is.EqualTo(
                    new[] { $"GET {Templates}", $"PUT {Templates}", $"PUT {glow}", $"PUT {title}", $"PUT {Templates}" }
                )
            );
            // The first attempt's index write is refused, and the second finds its parts there.
            Assert.That(
                sync,
                Is.EqualTo(
                    new[]
                    {
                        $"GET {Templates}",
                        $"GET {title}",
                        $"PUT {title}",
                        $"PUT {other}",
                        $"PUT {Templates}",
                        // The other environment's sync, inside that write.
                        $"GET {Templates}",
                        $"PUT {third}",
                        $"PUT {Templates}",
                        $"GET {Templates}",
                        $"GET {title}",
                        $"PUT {other}",
                        $"GET {other}",
                        $"PUT {Templates}",
                        $"DELETE {glow}",
                        $"GET {third}",
                    }
                )
            );
            Assert.That(_world.CloudEntries().Select(pair => pair.Key), Is.EqualTo(new[] { s_titleKey }));
            Assert.That(_world.Parts(), Is.EqualTo(new[] { title }));
            Assert.That(first.ObjectNames(), Is.EqualTo(new[] { "Title" }));
            Assert.That(second.ObjectNames(), Is.EqualTo(new[] { "Title" }));
            Assert.That(first.NodeNames().Concat(second.NodeNames()), Is.Empty);
        });
    }

    // An upload that fails after the index was written leaves the removal half done. The next sync finishes it.
    [Test]
    public async Task A_removal_interrupted_after_the_index_is_finished_by_the_next_sync()
    {
        (SettingsSyncTemplatesTestProcess first, SettingsSyncTemplatesTestProcess second) =
            await TwoWithTitleAndGlowAsync();
        first.DeleteNode("Glow");
        _world.Server.AfterWrite = (_, request) =>
        {
            if (request == $"PUT {Templates}")
                _world.Server.Offline = true;
        };

        await first.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(first.Status.Error, Is.EqualTo(SettingsSyncErrorKind.Offline));
            Assert.That(_world.CloudEntries().ContainsKey(s_glowKey), Is.False);
            Assert.That(_world.Parts(), Does.Contain(SettingsSyncTemplatesDocument.PartName(s_glowKey)));
        });

        _world.Server.AfterWrite = null;
        _world.Server.Offline = false;
        await first.SyncAsync();
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(first.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));
            Assert.That(_world.Parts(), Is.EqualTo(new[] { SettingsSyncTemplatesDocument.PartName(s_titleKey) }));
            Assert.That(second.NodeNames(), Is.Empty);
            Assert.That(first.NodeNames(), Is.Empty);
        });
    }

    [Test]
    public async Task A_template_over_the_size_limit_goes_up_without_its_preview()
    {
        (SettingsSyncTemplatesTestProcess first, SettingsSyncTemplatesTestProcess second) =
            await TwoEnvironmentsAsync();
        string preview = new('A', 300 * 1024);
        string large = Object(s_title, "with a preview", preview);

        first.WriteObject("Title", large);
        await first.NoticeAsync();
        await second.SyncAsync();
        int mark = _world.Server.Requests.Count;
        // Another turn of both: the part without the preview is the file's text as far as the sender is concerned.
        await first.SyncAsync();
        await second.SyncAsync();

        string sent = _world.CloudText(s_titleKey)!;
        JsonObject expected = JsonNode.Parse(large)!.AsObject();
        expected.Remove("Preview");
        Assert.Multiple(() =>
        {
            Assert.That(sent, Does.Not.Contain("Preview"));
            Assert.That(JsonNode.DeepEquals(JsonNode.Parse(sent), expected), Is.True);
            Assert.That(sent, Does.Contain("\"Sigma\": 1.0"));
            Assert.That(second.ReadObject("Title"), Is.EqualTo(sent));
            // The sender keeps its file, with the preview.
            Assert.That(first.ReadObject("Title"), Is.EqualTo(large));
            Assert.That(
                _world.RequestsSince(mark).Where(request => !request.StartsWith("GET ", StringComparison.Ordinal)),
                Is.Empty
            );
            Assert.That(_world.RequestsSince(mark).Where(IsAboutAPart), Is.Empty);
            Assert.That(first.Status.PartsLeftLocal, Is.Null);
        });
    }

    [Test]
    public async Task A_template_still_too_large_stays_here_and_the_status_says_how_many_did()
    {
        (SettingsSyncTemplatesTestProcess first, SettingsSyncTemplatesTestProcess second) =
            await TwoEnvironmentsAsync();
        string huge = Object(s_title, new string('n', 300 * 1024), "AAAA");
        string hugeNode = Node(new string('n', 300 * 1024));

        first.WriteObject("Title", huge);
        first.WriteNode("Glow", hugeNode);
        first.WriteObject("Other", Object(s_other));
        await first.NoticeAsync();
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudEntries().Select(pair => pair.Key), Is.EqualTo(new[] { s_otherKey }));
            Assert.That(first.ReadObject("Title"), Is.EqualTo(huge));
            Assert.That(first.ReadNode("Glow"), Is.EqualTo(hugeNode));
            Assert.That(second.ObjectNames(), Is.EqualTo(new[] { "Other" }));
            // Sync itself works, and the category stays on.
            Assert.That(first.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));
            Assert.That(first.Status.EnabledDocuments, Does.Contain(Templates));
            Assert.That(first.Status.PartsLeftLocal, Is.EqualTo(new SettingsSyncPartsLeftLocal(Templates, 2, 0)));
            Assert.That(second.Status.PartsLeftLocal, Is.Null);
        });

        // Nothing changed, so a light cycle does not look at the files again.
        int mark = _world.Server.Requests.Count;
        await first.ActivateAsync();
        Assert.That(_world.RequestsSince(mark), Is.EqualTo(new[] { List }));

        // Made smaller, it goes up and the status no longer counts it.
        first.WriteObject("Title", Object(s_title));
        first.DeleteNode("Glow");
        await first.NoticeAsync();
        Assert.Multiple(() =>
        {
            Assert.That(
                _world.CloudEntries().Select(pair => pair.Key),
                Is.EquivalentTo(new[] { s_titleKey, s_otherKey })
            );
            Assert.That(first.Status.PartsLeftLocal, Is.Null);
        });
    }

    [Test]
    public async Task Over_the_servers_cap_the_rest_stay_here_and_go_up_when_there_is_room()
    {
        _world.Server.MaxPartDocuments = 2;
        (SettingsSyncTemplatesTestProcess first, SettingsSyncTemplatesTestProcess second) =
            await TwoEnvironmentsAsync();
        first.WriteObject("Title", Object(s_title));
        first.WriteObject("Other", Object(s_other));
        first.WriteObject("Third", Object(s_third));
        first.WriteNode("Glow", Node());
        int mark = _world.Server.Requests.Count;

        await first.NoticeAsync();
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            // In the order of their keys, until the server says it keeps no more. The rest is not sent to be refused.
            Assert.That(_world.CloudEntries().Select(pair => pair.Key), Is.EqualTo(new[] { s_glowKey, s_titleKey }));
            Assert.That(
                _world.RequestsSince(mark).Count(request => request.StartsWith("PUT tpl-", StringComparison.Ordinal)),
                Is.EqualTo(3)
            );
            Assert.That(first.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));
            Assert.That(first.Status.EnabledDocuments, Does.Contain(Templates));
            Assert.That(first.Status.PartsLeftLocal, Is.EqualTo(new SettingsSyncPartsLeftLocal(Templates, 0, 2)));
            Assert.That(first.ObjectNames(), Is.EqualTo(new[] { "Other", "Third", "Title" }));
            Assert.That(second.ObjectNames(), Is.EqualTo(new[] { "Title" }));
        });

        // Room again, such as after a template was removed: the next full cycle sends the rest.
        _world.Server.MaxPartDocuments = 200;
        await first.SyncAsync();
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudEntries(), Has.Count.EqualTo(4));
            Assert.That(first.Status.PartsLeftLocal, Is.Null);
            Assert.That(second.ObjectNames(), Is.EqualTo(new[] { "Other", "Third", "Title" }));
        });
    }

    // Until b-editor/beutl-web#360 is deployed the server has no delete of one document and counts the parts with every
    // other document.
    [Test]
    public async Task A_server_from_before_the_delete_and_the_separate_cap_still_syncs()
    {
        _world.Server.SupportsDelete = false;
        _world.Server.MaxPartDocuments = null;
        // The environments, the settings, the shortcuts and the index, and room for one part.
        _world.Server.MaxDocuments = 5;
        (SettingsSyncTemplatesTestProcess first, SettingsSyncTemplatesTestProcess second) =
            await TwoEnvironmentsAsync();
        first.WriteNode("Glow", Node("first"));
        first.WriteObject("Title", Object(s_title));
        await first.NoticeAsync();
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudEntries().Select(pair => pair.Key), Is.EqualTo(new[] { s_glowKey }));
            Assert.That(first.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));
            Assert.That(first.Status.EnabledDocuments, Does.Contain(Templates));
            Assert.That(first.Status.PartsLeftLocal, Is.EqualTo(new SettingsSyncPartsLeftLocal(Templates, 0, 1)));
            Assert.That(second.NodeNames(), Is.EqualTo(new[] { "Glow" }));
        });

        // A removal: the index drops the template, the delete is taken for done, and the part stays behind.
        first.DeleteNode("Glow");
        await first.NoticeAsync();
        await second.SyncAsync();
        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudEntries().ContainsKey(s_glowKey), Is.False);
            Assert.That(_world.Parts(), Does.Contain(SettingsSyncTemplatesDocument.PartName(s_glowKey)));
            Assert.That(second.NodeNames(), Is.Empty);
        });

        // A template of that name again: it goes up over the part that was left.
        string again = Node("again");
        first.WriteNode("Glow", again);
        int mark = _world.Server.Requests.Count;
        await first.NoticeAsync();
        await second.SyncAsync();
        string glow = SettingsSyncTemplatesDocument.PartName(s_glowKey);
        Assert.Multiple(() =>
        {
            Assert.That(
                _world.RequestsSince(mark).Where(IsAboutAPart).Take(3),
                Is.EqualTo(new[] { $"PUT {glow}", $"GET {glow}", $"PUT {glow}" })
            );
            Assert.That(_world.CloudText(s_glowKey), Is.EqualTo(again));
            Assert.That(second.ReadNode("Glow"), Is.EqualTo(again));
        });
    }

    [TestCase(nameof(SettingsSyncEnableChoice.UseCloud))]
    [TestCase(nameof(SettingsSyncEnableChoice.ReplaceCloud))]
    public async Task Turning_it_on_unions_the_templates_and_the_choice_decides_one_both_sides_have(string choiceName)
    {
        SettingsSyncEnableChoice choice = Enum.Parse<SettingsSyncEnableChoice>(choiceName);
        SettingsSyncTemplatesTestProcess first = await _world.LaunchAsync("PC-1");
        SettingsSyncTemplatesTestProcess second = await _world.LaunchAsync("PC-2");
        first.WriteObject("Title", Object(s_title, "the cloud's"));
        first.WriteObject("Only first", Object(s_other));
        first.WriteNode("Glow", Node("the cloud's"));
        first.WriteNode("Only first", Node());
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        second.WriteObject("Title", Object(s_title, "this environment's"));
        second.WriteObject("Only second", Object(s_third));
        second.WriteNode("Glow", Node("this environment's"));
        second.WriteNode("Only second", Node());

        await second.Service.EnableAsync(choice);
        await first.SyncAsync();

        string winner = choice == SettingsSyncEnableChoice.UseCloud ? "the cloud's" : "this environment's";
        Assert.Multiple(() =>
        {
            foreach (SettingsSyncTemplatesTestProcess process in (SettingsSyncTemplatesTestProcess[])[first, second])
            {
                Assert.That(process.ObjectNames(), Is.EqualTo(new[] { "Only first", "Only second", "Title" }));
                Assert.That(process.NodeNames(), Is.EqualTo(new[] { "Glow", "Only first", "Only second" }));
                Assert.That(process.ReadObject("Title"), Is.EqualTo(Object(s_title, winner)));
                Assert.That(process.ReadNode("Glow"), Is.EqualTo(Node(winner)));
            }

            Assert.That(_world.CloudEntries(), Has.Count.EqualTo(6));
            Assert.That(_world.CloudText(s_titleKey), Is.EqualTo(Object(s_title, winner)));
        });
    }

    // Turning it on with "use the cloud's" while the cloud's text cannot be had, here during an upload elsewhere that has
    // written the part and not yet the index. The choice outlasts that: the next sync does not send the file here over
    // the cloud's, and the file follows the cloud once it can. An edit made here since the choice still goes up.
    [TestCase(false)]
    [TestCase(true)]
    public async Task The_clouds_text_that_could_not_be_had_when_turning_it_on_is_not_replaced_by_the_one_here(
        bool editedSince
    )
    {
        SettingsSyncTemplatesTestProcess first = await _world.LaunchAsync("PC-1");
        SettingsSyncTemplatesTestProcess second = await _world.LaunchAsync("PC-2");
        first.WriteObject("Title", Object(s_title, "the cloud's"));
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        string here = Object(s_title, "this environment's");
        second.WriteObject("Title", here);
        string newer = Object(s_title, "the cloud's, newer");
        _world.Server.Write(
            Account,
            SettingsSyncTemplatesDocument.PartName(s_titleKey),
            SettingsSyncTemplatesDocument.PartContent(newer)
        );

        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        Assert.That(second.ReadObject("Title"), Is.EqualTo(here));

        // The upload elsewhere ends: the index names the part's text.
        _world.Server.Update(Account, Templates, content =>
            content["entries"]![s_titleKey]!["hash"] = SettingsSyncTemplatesDocument.HashOf(newer)
        );
        string edited = Object(s_title, "edited since");
        if (editedSince)
            second.WriteObject("Title", edited);

        await second.SyncAsync();

        string expected = editedSince ? edited : newer;
        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudText(s_titleKey), Is.EqualTo(expected));
            Assert.That(second.ReadObject("Title"), Is.EqualTo(expected));
        });
    }

    // Turning it on again does not read what the home synced before it was turned off: a template removed while it was
    // off is no removal, and comes back from the cloud.
    [Test]
    public async Task Turning_it_on_again_unions_too()
    {
        (_, SettingsSyncTemplatesTestProcess second) = await TwoWithTitleAndGlowAsync();
        await second.Service.DisableAsync([Templates]);
        second.DeleteObject("Title");
        second.WriteObject("Other", Object(s_other));
        await second.SyncAsync();
        Assert.That(_world.CloudEntries(), Has.Count.EqualTo(2));

        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud, [Templates]);

        Assert.Multiple(() =>
        {
            Assert.That(second.ObjectNames(), Is.EqualTo(new[] { "Other", "Title" }));
            Assert.That(_world.CloudEntries(), Has.Count.EqualTo(3));
        });
    }

    [Test]
    public async Task A_name_already_taken_here_gets_a_number_and_the_cloud_keeps_the_name()
    {
        (SettingsSyncTemplatesTestProcess first, SettingsSyncTemplatesTestProcess second) =
            await TwoEnvironmentsAsync();
        // Each environment saves a template of its own under the same name before either syncs.
        first.WriteObject("Title", Object(s_title, "first's"));
        second.WriteObject("Title", Object(s_other, "second's"));
        await first.NoticeAsync();
        await second.NoticeAsync();
        await first.SyncAsync();
        // Another turn of both: the numbered names are no renames.
        await second.SyncAsync();
        await first.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(first.ObjectNames(), Is.EqualTo(new[] { "Title", "Title (2)" }));
            Assert.That(second.ObjectNames(), Is.EqualTo(new[] { "Title", "Title (2)" }));
            Assert.That(first.ReadObject("Title (2)"), Is.EqualTo(Object(s_other, "second's")));
            Assert.That(second.ReadObject("Title (2)"), Is.EqualTo(Object(s_title, "first's")));
            Assert.That(_world.CloudEntry(s_titleKey)!["name"]!.GetValue<string>(), Is.EqualTo("Title"));
            Assert.That(_world.CloudEntry(s_otherKey)!["name"]!.GetValue<string>(), Is.EqualTo("Title"));
            // The file's name here is this home's own, and is not in the index.
            Assert.That(second.HomeEntries()[s_titleKey]!["file"]!.GetValue<string>(), Is.EqualTo("Title (2)"));
            Assert.That(_world.CloudEntry(s_titleKey)!.ContainsKey("file"), Is.False);
        });

        // Renaming the numbered file is a rename as any other.
        second.RenameObject("Title (2)", "First's title");
        await second.NoticeAsync();
        await first.SyncAsync();
        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudEntry(s_titleKey)!["name"]!.GetValue<string>(), Is.EqualTo("First's title"));
            Assert.That(first.ObjectNames(), Is.EqualTo(new[] { "First's title", "Title (2)" }));
        });
    }

    [Test]
    public async Task A_node_template_whose_name_another_file_has_here_is_not_written_under_another_name()
    {
        (SettingsSyncTemplatesTestProcess first, SettingsSyncTemplatesTestProcess second) =
            await TwoEnvironmentsAsync();
        // Not text, so it is no template this build syncs, but it has the name.
        File.WriteAllBytes(
            Path.Combine(Directory.CreateDirectory(second.Nodes).FullName, "Glow.json"),
            [0xFF, 0xFE, 0x00]
        );
        await second.SyncAsync();

        first.WriteNode("Glow", Node());
        await first.NoticeAsync();
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(second.NodeNames(), Is.EqualTo(new[] { "Glow" }));
            Assert.That(
                File.ReadAllBytes(Path.Combine(second.Nodes, "Glow.json")),
                Is.EqualTo(new byte[] { 0xFF, 0xFE, 0x00 })
            );
            Assert.That(_world.CloudEntries().ContainsKey(s_glowKey), Is.True);
            Assert.That(second.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));
        });
    }

    // Two files that carry one id: the one this home synced stays the template, and the copy is left alone.
    [Test]
    public async Task Of_two_files_with_one_id_the_synced_one_stays_the_template()
    {
        (SettingsSyncTemplatesTestProcess first, SettingsSyncTemplatesTestProcess second) =
            await TwoWithTitleAndGlowAsync();
        string copy = Object(s_title, "a copy made in the file manager");
        // Sorts before the template's own file.
        first.WriteObject("A copy", copy);

        await first.NoticeAsync();
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudEntry(s_titleKey)!["name"]!.GetValue<string>(), Is.EqualTo("Title"));
            Assert.That(_world.CloudText(s_titleKey), Is.EqualTo(Object(s_title)));
            Assert.That(first.ReadObject("A copy"), Is.EqualTo(copy));
            Assert.That(second.ObjectNames(), Is.EqualTo(new[] { "Title" }));
        });
    }

    [Test]
    public async Task A_file_that_cannot_be_read_now_is_not_taken_for_removed()
    {
        (SettingsSyncTemplatesTestProcess first, SettingsSyncTemplatesTestProcess second) =
            await TwoWithTitleAndGlowAsync();
        int mark = _world.Server.Requests.Count;

        using (
            new FileStream(
                Path.Combine(first.Objects, "Title.json"),
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.None
            )
        )
        using (
            new FileStream(Path.Combine(first.Nodes, "Glow.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.None)
        )
        {
            await first.SyncAsync();
        }

        Assert.Multiple(() =>
        {
            Assert.That(
                _world.RequestsSince(mark).Where(request => !request.StartsWith("GET ", StringComparison.Ordinal)),
                Is.Empty
            );
            Assert.That(_world.CloudEntries(), Has.Count.EqualTo(2));
            Assert.That(first.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));
        });

        // The next cycle looks again, though no revision changed, and finds everything in place.
        mark = _world.Server.Requests.Count;
        await first.ActivateAsync();
        await first.ActivateAsync();
        await second.SyncAsync();
        Assert.Multiple(() =>
        {
            Assert.That(_world.RequestsSince(mark).Take(3), Is.EqualTo(new[] { List, $"GET {Templates}", List }));
            Assert.That(_world.CloudEntries(), Has.Count.EqualTo(2));
            Assert.That(second.ObjectNames(), Is.EqualTo(new[] { "Title" }));
        });
    }

    [Test]
    public async Task A_file_that_is_no_template_any_more_is_neither_removed_from_the_cloud_nor_written_over()
    {
        (SettingsSyncTemplatesTestProcess first, SettingsSyncTemplatesTestProcess second) =
            await TwoWithTitleAndGlowAsync();

        first.WriteObject("Title", "{ half a file");
        await first.NoticeAsync();
        second.WriteObject("Title", Object(s_title, "changed elsewhere"));
        await second.NoticeAsync();
        await first.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudText(s_titleKey), Is.EqualTo(Object(s_title, "changed elsewhere")));
            Assert.That(first.ObjectNames(), Is.EqualTo(new[] { "Title" }));
            Assert.That(first.ReadObject("Title"), Is.EqualTo("{ half a file"));
        });
    }

    [Test]
    public async Task With_nothing_changed_a_light_cycle_asks_only_for_the_list_and_a_notice_starts_none()
    {
        (SettingsSyncTemplatesTestProcess first, SettingsSyncTemplatesTestProcess second) =
            await TwoWithTitleAndGlowAsync();
        int mark = _world.Server.Requests.Count;

        await first.ActivateAsync();
        await second.ActivateAsync();
        await first.NoticeAsync();
        await second.NoticeAsync();

        Assert.That(_world.RequestsSince(mark), Is.EqualTo(new[] { List, List }));
    }

    // Nothing records an edit of a file, so the light cycle asks the document, which compares names, sizes and times.
    [Test]
    public async Task A_file_changed_here_makes_the_next_light_cycle_upload_it_though_nobody_noticed()
    {
        (SettingsSyncTemplatesTestProcess first, _) = await TwoWithTitleAndGlowAsync();
        string title = SettingsSyncTemplatesDocument.PartName(s_titleKey);
        string other = SettingsSyncTemplatesDocument.PartName(s_otherKey);
        int mark = _world.Server.Requests.Count;

        first.WriteObject("Title", Object(s_title, "changed"));
        first.WriteObject("Other", Object(s_other));
        await first.ActivateAsync();

        Assert.Multiple(() =>
        {
            // The changed part is read for its revision; the untouched node template's part is not.
            Assert.That(
                _world.RequestsSince(mark),
                Is.EqualTo(
                    new[]
                    {
                        List,
                        $"GET {Templates}",
                        $"GET {title}",
                        $"PUT {title}",
                        $"PUT {other}",
                        $"PUT {Templates}",
                    }
                )
            );
            Assert.That(_world.CloudText(s_titleKey), Is.EqualTo(Object(s_title, "changed")));
        });

        mark = _world.Server.Requests.Count;
        await first.ActivateAsync();
        Assert.That(_world.RequestsSince(mark), Is.EqualTo(new[] { List }));
    }

    [Test]
    public async Task A_light_cycle_reads_only_the_part_whose_hash_differs_from_the_file_here()
    {
        (SettingsSyncTemplatesTestProcess first, SettingsSyncTemplatesTestProcess second) =
            await TwoWithTitleAndGlowAsync();
        first.WriteObject("Title", Object(s_title, "changed"));
        await first.NoticeAsync();
        int mark = _world.Server.Requests.Count;

        await second.ActivateAsync();

        Assert.Multiple(() =>
        {
            Assert.That(
                _world.RequestsSince(mark),
                Is.EqualTo(
                    new[] { List, $"GET {Templates}", $"GET {SettingsSyncTemplatesDocument.PartName(s_titleKey)}" }
                )
            );
            Assert.That(second.ReadObject("Title"), Is.EqualTo(Object(s_title, "changed")));
        });

        // What the cycle wrote here is no change of the user's.
        mark = _world.Server.Requests.Count;
        await second.ActivateAsync();
        await second.NoticeAsync();
        Assert.That(_world.RequestsSince(mark), Is.EqualTo(new[] { List }));
    }

    [Test]
    public async Task A_noticed_change_starts_a_light_cycle_that_reads_only_the_templates()
    {
        (SettingsSyncTemplatesTestProcess first, _) = await TwoWithTitleAndGlowAsync();
        int mark = _world.Server.Requests.Count;

        first.DeleteNode("Glow");
        await first.NoticeAsync();

        Assert.That(
            _world.RequestsSince(mark),
            Is.EqualTo(
                new[]
                {
                    List,
                    $"GET {Templates}",
                    $"PUT {Templates}",
                    $"DELETE {SettingsSyncTemplatesDocument.PartName(s_glowKey)}",
                }
            )
        );
    }

    // A home where sync was on before this build: nothing was chosen for the templates, so they stay off until the user
    // turns them on.
    [Test]
    public async Task On_a_home_where_sync_is_already_on_the_templates_start_off()
    {
        string home = _world.NewHome();
        SettingsSyncTemplatesTestProcess before = await _world.LaunchAsync(home, "PC-1", withDocument: false);
        await before.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        // There before this build starts, so that the cycle its sign-in starts is looked at too.
        before.WriteObject("Title", Object(s_title));
        int mark = _world.Server.Requests.Count;
        SettingsSyncTemplatesTestProcess now = await _world.LaunchAsync(home, "PC-1");

        await now.SyncAsync();
        await now.NoticeAsync();
        await now.ActivateAsync();

        Assert.Multiple(() =>
        {
            Assert.That(now.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));
            Assert.That(now.Status.EnabledDocuments, Is.EqualTo(new[] { Settings, Keymap }));
            Assert.That(_world.RequestsSince(mark).Where(IsAboutTemplates), Is.Empty);
            Assert.That(_world.Server.Read(Account, Templates), Is.Null);
            Assert.That(now.Service.Documents, Does.Contain(Templates));
        });

        await now.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud, [Templates]);

        Assert.Multiple(() =>
        {
            Assert.That(now.Status.EnabledDocuments, Is.EqualTo(new[] { Settings, Keymap, Templates }));
            Assert.That(_world.CloudEntries().Select(pair => pair.Key), Is.EqualTo(new[] { s_titleKey }));
        });
    }

    [Test]
    public async Task While_the_templates_are_off_a_change_of_the_files_starts_no_cycle()
    {
        (SettingsSyncTemplatesTestProcess first, _) = await TwoWithTitleAndGlowAsync();
        await first.Service.DisableAsync([Templates]);
        int mark = _world.Server.Requests.Count;

        first.WriteObject("Other", Object(s_other));
        await first.NoticeAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_world.RequestsSince(mark), Is.Empty);
            Assert.That(_world.CloudEntries(), Has.Count.EqualTo(2));
        });
    }

    // An entry a newer build wrote in a way this one cannot read stays in the index, and the file here stays too.
    [Test]
    public async Task An_entry_this_build_cannot_read_is_kept_and_its_file_is_left_alone()
    {
        const string TitleEntry = """{"name":"Title","chunks":["tpl-a","tpl-b"]}""";
        const string LutEntry = """{"name":"A kind this build does not know"}""";
        (SettingsSyncTemplatesTestProcess first, SettingsSyncTemplatesTestProcess second) =
            await TwoWithTitleAndGlowAsync();
        _world.Server.Update(Account, Templates, content =>
        {
            JsonObject entries = content["entries"]!.AsObject();
            entries[s_titleKey] = JsonNode.Parse(TitleEntry);
            entries["lut/abc"] = JsonNode.Parse(LutEntry);
            content["future"] = true;
        });

        first.WriteObject("Other", Object(s_other));
        first.DeleteObject("Title");
        await first.SyncAsync();
        await second.SyncAsync();

        JsonObject cloud = _world.Server.Read(Account, Templates)!;
        Assert.Multiple(() =>
        {
            Assert.That(cloud["future"]!.GetValue<bool>(), Is.True);
            Assert.That(cloud["entries"]!["lut/abc"]?.ToJsonString(), Is.EqualTo(LutEntry));
            Assert.That(cloud["entries"]![s_titleKey]?.ToJsonString(), Is.EqualTo(TitleEntry));
            Assert.That(cloud["entries"]![s_otherKey], Is.Not.Null);
            Assert.That(second.ObjectNames(), Is.EqualTo(new[] { "Other", "Title" }));
        });
    }

    [Test]
    public async Task A_part_that_does_not_hold_the_text_the_index_names_is_not_written_here()
    {
        (SettingsSyncTemplatesTestProcess first, SettingsSyncTemplatesTestProcess second) =
            await TwoWithTitleAndGlowAsync();
        string before = second.ReadObject("Title")!;
        // An upload elsewhere that has written the part and not yet the index.
        first.WriteObject("Title", Object(s_title, "changed"));
        await first.NoticeAsync();
        string halfWay = Object(s_title, "half way");
        _world.Server.Write(
            Account,
            SettingsSyncTemplatesDocument.PartName(s_titleKey),
            SettingsSyncTemplatesDocument.PartContent(halfWay)
        );

        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(second.ReadObject("Title"), Is.EqualTo(before));
            Assert.That(second.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));
        });

        // Another try would read the same part, so a light cycle does not ask for it while the index stays.
        int mark = _world.Server.Requests.Count;
        await second.ActivateAsync();
        Assert.That(_world.RequestsSince(mark), Is.EqualTo(new[] { List }));

        // The upload elsewhere ends. The index's change is what a light cycle sees, and it reads the part then.
        _world.Server.Update(Account, Templates, content =>
            content["entries"]![s_titleKey]!["hash"] = SettingsSyncTemplatesDocument.HashOf(halfWay)
        );
        await second.ActivateAsync();
        Assert.That(second.ReadObject("Title"), Is.EqualTo(halfWay));
    }

    // A part is read for the account the cycle began with. An answer that comes after another account signed in is not
    // written into the folders, which are the home's whoever is signed in.
    [Test]
    public async Task A_part_that_arrives_after_another_account_signed_in_is_not_written_here()
    {
        (SettingsSyncTemplatesTestProcess first, SettingsSyncTemplatesTestProcess second) =
            await TwoEnvironmentsAsync();
        first.WriteObject("Title", Object(s_title));
        await first.NoticeAsync();
        string part = SettingsSyncTemplatesDocument.PartName(s_titleKey);
        _world.Server.AfterGet = (_, name) =>
        {
            if (name == part)
            {
                _world.Server.AfterGet = null;
                second.Process.SignIn("user-2");
            }
        };

        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_world.Server.Requests, Does.Contain($"GET {part}"));
            Assert.That(second.ObjectNames(), Is.Empty);
            Assert.That(second.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Off));
        });
    }

    // An index that is gone is the cloud's data deleted, as for every other document: sync stops. It is not an index
    // without entries, which would remove every template here.
    [Test]
    public async Task An_index_gone_from_the_cloud_stops_sync_and_removes_no_file()
    {
        (SettingsSyncTemplatesTestProcess first, _) = await TwoWithTitleAndGlowAsync();
        _world.Server.Delete(Account, Templates);
        int mark = _world.Server.Requests.Count;

        await first.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(first.Status.StopReason, Is.EqualTo(SettingsSyncStopReason.CloudDataDeleted));
            Assert.That(first.ObjectNames().Concat(first.NodeNames()), Is.EqualTo(new[] { "Title", "Glow" }));
            Assert.That(_world.RequestsSince(mark).Where(IsAWrite), Is.Empty);
            Assert.That(_world.Parts(), Has.Length.EqualTo(2));
        });
    }

    // A newer build's index is not read at all: neither the files here nor the cloud change.
    [Test]
    public async Task An_index_of_a_newer_format_is_left_alone_and_removes_no_file()
    {
        (SettingsSyncTemplatesTestProcess first, _) = await TwoWithTitleAndGlowAsync();
        _world.Server.Update(Account, Templates, content =>
        {
            content["schema"] = 2;
            content["entries"] = new JsonArray();
        });
        int mark = _world.Server.Requests.Count;

        await first.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(first.Status.Error, Is.EqualTo(SettingsSyncErrorKind.UnsupportedSchema));
            Assert.That(first.Status.ErrorDocument, Is.EqualTo(Templates));
            Assert.That(first.ObjectNames().Concat(first.NodeNames()), Is.EqualTo(new[] { "Title", "Glow" }));
            Assert.That(_world.RequestsSince(mark).Where(IsAWrite), Is.Empty);
            Assert.That(_world.Server.Read(Account, Templates)!["entries"], Is.InstanceOf<JsonArray>());
            Assert.That(_world.Parts(), Has.Length.EqualTo(2));
        });
    }

    private static bool IsAWrite(string request) =>
        request.StartsWith("PUT ", StringComparison.Ordinal) || request.StartsWith("DELETE ", StringComparison.Ordinal);

    private static string Object(Guid id, string note = "a", string? preview = null) =>
        SettingsSyncTemplatesTestProcess.ObjectText(id, note, preview);

    private static string Node(string note = "a") => SettingsSyncTemplatesTestProcess.NodeText(note);

    private static JsonObject Entry(string name, string text, string key) =>
        new()
        {
            ["name"] = name,
            ["hash"] = SettingsSyncTemplatesDocument.HashOf(text),
            ["document"] = SettingsSyncTemplatesDocument.PartName(key),
        };

    private static bool IsAboutAPart(string request) =>
        request.Contains($" {SettingsSyncTemplatesDocument.PartNamePrefix}", StringComparison.Ordinal);

    private static bool IsAboutTemplates(string request) =>
        IsAboutAPart(request) || request.EndsWith($" {Templates}", StringComparison.Ordinal);

    // Two environments with the templates on and none yet.
    private async Task<(
        SettingsSyncTemplatesTestProcess First,
        SettingsSyncTemplatesTestProcess Second
    )> TwoEnvironmentsAsync()
    {
        SettingsSyncTemplatesTestProcess first = await _world.LaunchAsync("PC-1");
        SettingsSyncTemplatesTestProcess second = await _world.LaunchAsync("PC-2");
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        // The first applies the revision the second's registration made, so that its light cycles start from the list.
        await first.SyncAsync();
        return (first, second);
    }

    // Two environments that both have the object template "Title" and the node template "Glow".
    private async Task<(
        SettingsSyncTemplatesTestProcess First,
        SettingsSyncTemplatesTestProcess Second
    )> TwoWithTitleAndGlowAsync()
    {
        SettingsSyncTemplatesTestProcess first = await _world.LaunchAsync("PC-1");
        SettingsSyncTemplatesTestProcess second = await _world.LaunchAsync("PC-2");
        first.WriteObject("Title", Object(s_title));
        first.WriteNode("Glow", Node());
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        await first.SyncAsync();
        Assert.That(second.ReadObject("Title"), Is.EqualTo(Object(s_title)));
        Assert.That(second.ReadNode("Glow"), Is.EqualTo(Node()));
        return (first, second);
    }
}
