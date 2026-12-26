using System.Text.Json.Nodes;
using Beutl.Api.Services.SettingsSync;

namespace Beutl.UnitTests.Api.SettingsSync;

// The engine's side of a document that keeps parts beside its own (#5193): what the document may reach, and how a
// cycle comes to look at it, with a document that knows nothing of templates.
[TestFixture]
public sealed class SettingsSyncCompositeDocumentTests
{
    private const string Account = "user-1";
    private const string Probe = "probe";
    private const string List = "LIST";

    private readonly List<SettingsSyncTestProcess> _processes = [];
    private readonly List<string> _homes = [];
    private FakeSettingsSyncServer _server = null!;

    [SetUp]
    public void SetUp() => _server = new FakeSettingsSyncServer();

    [TearDown]
    public void TearDown()
    {
        foreach (SettingsSyncTestProcess process in _processes)
            process.Dispose();
        _processes.Clear();

        foreach (string home in _homes)
        {
            if (Directory.Exists(home))
                Directory.Delete(home, recursive: true);
        }

        _homes.Clear();
    }

    // A part is reached by its name alone.
    [TestCase("")]
    [TestCase("set")]
    [TestCase("keymap")]
    [TestCase("env")]
    [TestCase("pro")]
    public void A_prefix_that_a_documents_name_starts_with_is_refused(string prefix)
    {
        Assert.Throws<ArgumentException>(() => Launch(new ProbeDocument(Probe, prefix)));
    }

    [Test]
    public void Two_documents_cannot_keep_their_parts_under_one_prefix()
    {
        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentException>(() =>
                Launch(new ProbeDocument(Probe, "p-"), new ProbeDocument("other", "p-x-"))
            );
            Assert.Throws<ArgumentException>(() =>
                Launch(new ProbeDocument(Probe, "p-x-"), new ProbeDocument("other", "p-"))
            );
        });
    }

    [Test]
    public async Task It_reads_writes_and_deletes_only_the_documents_under_its_prefix()
    {
        var refused = new List<string>();
        var probe = new ProbeDocument(Probe, "p-")
        {
            OnSync = async (session, token) =>
            {
                foreach (string name in new[] { "settings", "keymap", "environments", Probe, "p-", "P-x", "tpl-x" })
                {
                    try
                    {
                        await session.ReadPartAsync(name, token);
                    }
                    catch (ArgumentException)
                    {
                        refused.Add($"GET {name}");
                    }

                    try
                    {
                        await session.WritePartAsync(name, null, new JsonObject(), token);
                    }
                    catch (ArgumentException)
                    {
                        refused.Add($"PUT {name}");
                    }

                    try
                    {
                        await session.DeletePartAsync(name, token);
                    }
                    catch (ArgumentException)
                    {
                        refused.Add($"DELETE {name}");
                    }
                }

                long revision = await session.WritePartAsync("p-x", null, new JsonObject { ["schema"] = 1 }, token);
                SettingsSyncRemoteDocument? part = await session.ReadPartAsync("p-x", token);
                Assert.That(part!.Revision, Is.EqualTo(revision));
                await session.WritePartAsync("p-y", null, new JsonObject { ["schema"] = 1 }, token);
                await session.DeletePartAsync("p-x", token);
            },
        };
        SettingsSyncTestProcess process = Launch(probe);
        int mark = _server.Requests.Count;

        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud, [Probe]);

        Assert.Multiple(() =>
        {
            Assert.That(refused, Has.Count.EqualTo(21));
            Assert.That(
                _server.Requests.Skip(mark),
                Is.EqualTo(
                    new[]
                    {
                        "GET environments",
                        "PUT environments",
                        $"GET {Probe}",
                        $"PUT {Probe}",
                        "PUT p-x",
                        "GET p-x",
                        "PUT p-y",
                        "DELETE p-x",
                    }
                )
            );
            Assert.That(_server.NamesOf(Account), Is.EqualTo(new[] { "environments", "p-y", Probe }));
            Assert.That(process.Status.EnabledDocuments, Is.EqualTo(new[] { Probe }));
        });
    }

    [Test]
    public async Task A_light_cycle_asks_the_document_whether_what_is_here_changed()
    {
        var probe = new ProbeDocument(Probe, "p-");
        SettingsSyncTestProcess process = Launch(probe);
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        int mark = _server.Requests.Count;

        await ActivateAsync(process);
        Assert.That(_server.Requests.Skip(mark), Is.EqualTo(new[] { List }));

        probe.Changed = true;
        await ActivateAsync(process);
        Assert.That(_server.Requests.Skip(mark), Is.EqualTo(new[] { List, List, $"GET {Probe}" }));
    }

    [Test]
    public async Task A_sync_that_could_not_apply_everything_runs_again_at_the_next_light_cycle()
    {
        var probe = new ProbeDocument(Probe, "p-");
        SettingsSyncTestProcess process = Launch(probe);
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        probe.Applied = false;
        await process.SyncAsync();
        int mark = _server.Requests.Count;

        await ActivateAsync(process);
        probe.Applied = true;
        await ActivateAsync(process);
        await ActivateAsync(process);

        Assert.That(
            _server.Requests.Skip(mark),
            Is.EqualTo(new[] { List, $"GET {Probe}", List, $"GET {Probe}", List })
        );
    }

    [Test]
    public async Task A_change_the_document_suspects_starts_a_cycle_only_while_the_document_is_on()
    {
        var probe = new ProbeDocument(Probe, "p-");
        SettingsSyncTestProcess process = Launch(probe);
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        int mark = _server.Requests.Count;

        probe.Changed = true;
        probe.Suspect();
        process.Time.Advance(SettingsSyncService.DebounceDelay);
        await process.Service.LastTriggeredSync;
        Assert.That(_server.Requests.Skip(mark), Is.EqualTo(new[] { List, $"GET {Probe}" }));

        await process.Service.DisableAsync([Probe]);
        mark = _server.Requests.Count;
        probe.Suspect();
        process.Time.Advance(SettingsSyncService.DebounceDelay);
        await process.Service.LastTriggeredSync;
        Assert.That(_server.Requests.Skip(mark), Is.Empty);
    }

    [Test]
    public async Task The_parts_a_sync_left_here_show_in_the_status_while_sync_itself_is_idle()
    {
        var probe = new ProbeDocument(Probe, "p-") { TooLarge = 1, OverLimit = 2 };
        SettingsSyncTestProcess process = Launch(probe);

        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        Assert.Multiple(() =>
        {
            Assert.That(process.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));
            Assert.That(process.Status.PartsLeftLocal, Is.EqualTo(new SettingsSyncPartsLeftLocal(Probe, 1, 2)));
        });

        probe.TooLarge = 0;
        probe.OverLimit = 0;
        await process.SyncAsync();
        Assert.That(process.Status.PartsLeftLocal, Is.Null);

        // Off, its count is no longer the status's business.
        probe.OverLimit = 3;
        await process.SyncAsync();
        await process.Service.DisableAsync([Probe]);
        Assert.That(process.Status.PartsLeftLocal, Is.Null);
    }

    // The main window becomes active once the 30 seconds since the last cycle have passed.
    private static async Task ActivateAsync(SettingsSyncTestProcess process)
    {
        process.Time.Advance(SettingsSyncService.ActivationFloor + TimeSpan.FromSeconds(1));
        process.Service.OnMainWindowActivated();
        await process.Service.LastTriggeredSync;
    }

    private SettingsSyncTestProcess Launch(params SettingsSyncDocument[] documents)
    {
        string home = Path.Combine(Path.GetTempPath(), "beutl-settings-sync-" + Guid.NewGuid().ToString("N"));
        _homes.Add(home);
        var process = new SettingsSyncTestProcess(_server, home, "PC-1", additionalDocuments: documents);
        _processes.Add(process);
        process.SignIn(Account);
        return process;
    }

    // A document with parts and nothing else: its own document is created when it is turned on.
    private sealed class ProbeDocument(string name, string prefix) : SettingsSyncCompositeDocument
    {
        public override string Name => name;

        public override string PartPrefix => prefix;

        public Func<SettingsSyncCompositeSession, CancellationToken, Task>? OnSync { get; init; }

        public bool Changed { get; set; }

        public bool Applied { get; set; } = true;

        public int TooLarge { get; set; }

        public int OverLimit { get; set; }

        public override bool HasLocalChanges() => Changed;

        public void Suspect() => OnLocalChangeSuspected();

        public override async Task<SettingsSyncCompositeResult> SyncAsync(
            SettingsSyncCompositeSession session,
            CancellationToken cancellationToken
        )
        {
            SettingsSyncRemoteDocument? remote = await session.ReadAsync(cancellationToken);
            long revision = remote?.Revision
                ?? await session.WriteAsync(null, new JsonObject { ["schema"] = Schema }, cancellationToken);
            if (OnSync is not null)
                await OnSync(session, cancellationToken);

            session.WriteSynced(revision, new JsonObject { ["schema"] = Schema }, TooLarge, OverLimit);
            Changed = false;
            return new SettingsSyncCompositeResult(revision, Applied);
        }
    }
}
