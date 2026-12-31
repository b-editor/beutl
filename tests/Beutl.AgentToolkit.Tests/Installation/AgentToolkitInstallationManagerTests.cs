using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Installation;

namespace Beutl.AgentToolkit.Tests.Installation;

[TestFixture]
public sealed class AgentToolkitInstallationManagerTests
{
    private static readonly AgentToolkitMcpServerCommand s_server = new("beutl-mcp", []);
    private static readonly IReadOnlySet<string> s_optional = new HashSet<string> { "group" };

    private static readonly AgentToolkitAsset[] s_assets =
    [
        new(AgentToolkitAssetKind.Skill, "edit/SKILL.md", "edit v1"),
        new(AgentToolkitAssetKind.Skill, "edit/references/more.md", "more v1"),
        new(AgentToolkitAssetKind.Skill, "film/SKILL.md", "film v1") { OptionalGroup = "group" },
        new(AgentToolkitAssetKind.Subagent, "builder.md", "---\nname: builder\ndescription: Builds.\n---\nBuild v1"),
    ];

    private string _root = null!;
    private string _home = null!;
    private string _manifest = null!;

    // The registrations of the CLI are read under the user profile of a test, not from this computer's.
    [OneTimeSetUp]
    public void OneTimeSetUp() => Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", null);

    [SetUp]
    public void SetUp()
    {
        // Canonical, as the installer records a path: the temp folder of macOS is behind a link.
        _root = FilePathComparison.ResolveCanonicalPath(
            Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "beutl-installations-" + Guid.NewGuid().ToString("N"))).FullName);
        _home = Directory.CreateDirectory(Path.Combine(_root, "home")).FullName;
        _manifest = Path.Combine(_root, "manifest.json");
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_root, recursive: true);

    private AgentToolkitInstallationManager Manager(
        AgentToolkitAsset[]? assets = null, string? preferred = null, Func<McpCliCommand, Task<McpCliResult>>? cli = null) => new()
        {
            ManifestPath = _manifest,
            UserProfile = _home,
            Assets = assets ?? s_assets,
            PreferredAgentId = preferred,
            RunMcpCli = cli ?? (_ => Task.FromResult(new McpCliResult(true, 0, ""))),
        };

    private static AgentToolkitAsset[] Newer() => [s_assets[0] with { Content = "edit v2" }, .. s_assets.Skip(1)];

    private AgentToolkitInstallRequest Request(
        string agentId, string? project = null, bool skills = true, bool subagents = true, bool mcp = true,
        IReadOnlySet<string>? groups = null, AgentToolkitOverrides? overrides = null)
        => new(AgentToolkitTarget.Resolve(
            agentId, project is null ? AgentInstallScope.Global : AgentInstallScope.Project, project ?? "",
            overrides ?? new AgentToolkitOverrides(), _home))
        {
            InstallSkills = skills,
            InstallSubagents = subagents,
            InstallMcp = mcp,
            McpServer = s_server,
            OptionalGroups = groups ?? AgentToolkitOptionalGroups.None,
        };

    [Test]
    public async Task Removing_subagents_after_the_old_config_disappears_keeps_the_pending_replacement()
    {
        var manager = Manager();
        var groups = AgentToolkitOptionalGroups.None;
        string project = Project();
        await manager.InstallAsync(Request("claude-code", project));
        string custom = Path.Combine(project, "custom.json");
        File.WriteAllText(custom, "{ // keep this comment\n}");
        var overrides = new AgentToolkitOverrides(McpConfigFileName: "custom.json");
        var report = await manager.InstallAsync(Request("claude-code", project, overrides: overrides));
        Assert.That(report.ManualMcpEdit, Is.Not.Null);
        File.Delete(Path.Combine(project, ".mcp.json"));
        await manager.UninstallAsync(manager.List(groups).Single().Installation, destinations =>
        {
            Assert.That(destinations.Mcp, Is.Null);
            Assert.That(destinations.Subagents, Is.Not.Null);
            return Task.FromResult<AgentToolkitDestinations?>(destinations with { Skills = null });
        });

        var remaining = manager.List(groups).Single();
        Assert.That(remaining.Installation.McpLocation, Is.Null);
        Assert.That(remaining.Installation.McpPending, Is.True);
        File.WriteAllText(custom, "{}");
        await manager.UpdateAsync(remaining, s_server, groups);
        Assert.That(manager.List(groups).Single().Installation.McpLocation, Is.EqualTo(custom));
    }

    private string Project(string name = "project") => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    private static AgentToolkitInstallationStatus Of(IEnumerable<AgentToolkitInstallationStatus> list, string agentId)
        => list.Single(status => status.Installation.AgentId == agentId);

    // What a version from before installations were recorded leaves in the manifest.
    private void ForgetInstallations(bool forgetMcp = false)
    {
        AgentToolkitInstallManifest manifest = AgentToolkitInstallManifestStore.Load(_manifest)!;
        AgentToolkitInstallManifestStore.Save(_manifest, manifest with
        {
            Installations = null,
            McpTargets = forgetMcp ? null : manifest.McpTargets,
            McpLayout = forgetMcp ? 0 : manifest.McpLayout,
        });
    }

    private static Task<McpCliResult> FailAdd(McpCliCommand command)
        => Task.FromResult(command.Arguments.Contains("add")
            ? new McpCliResult(false, 1, "add failed")
            : new McpCliResult(true, 0, ""));

    [Test]
    public async Task A_failed_cli_registration_is_retried_until_it_succeeds()
    {
        var groups = AgentToolkitOptionalGroups.None;
        var manager = Manager(cli: FailAdd);
        await manager.InstallAsync(Request("claude-code"));
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var status = manager.List(groups).Single();
            Assert.That((status.Installation.AgentId, status.HasSkills, status.HasSubagents, status.HasMcp),
                Is.EqualTo(("claude-code", true, true, false)));
            Assert.That((status.State, status.IsBehindBundle), Is.EqualTo((AgentToolkitInstallationState.Outdated, true)));
            await manager.UpdateAsync(status, s_server, groups);
        }

        await Manager().UpdateAsync(manager.List(groups).Single(), s_server, groups);
        var updated = manager.List(groups).Single();
        Assert.That((updated.HasMcp, updated.State, updated.IsBehindBundle),
            Is.EqualTo((true, AgentToolkitInstallationState.UpToDate, false)));
        Assert.That(AgentToolkitInstallManifestStore.Load(_manifest)!.McpLayout, Is.EqualTo(AgentToolkitInstallManifest.CurrentMcpLayout));
    }

    [Test]
    public async Task An_empty_old_target_list_recovers_only_registrations_the_agent_supports([Values] bool recorded)
    {
        var groups = AgentToolkitOptionalGroups.None;
        // Cline shares its skills folder with other agents, so old manifests need the preference.
        var manager = Manager(preferred: "cline");
        await manager.InstallAsync(Request("cline"));
        await manager.InstallAsync(Request("claude-code", mcp: false));
        var manifest = AgentToolkitInstallManifestStore.Load(_manifest)!;
        AgentToolkitInstallManifestStore.Save(_manifest, manifest with
        {
            Installations = recorded ? manifest.Installations : null,
            McpTargets = [],
            McpLayout = 0,
        });

        var list = manager.List(groups);
        Assert.That(list, Has.Count.EqualTo(2));
        Assert.That(Of(list, "cline").State, Is.EqualTo(AgentToolkitInstallationState.UpToDate));
        var status = Of(list, "claude-code");
        Assert.That((status.HasMcp, status.State, status.IsBehindBundle),
            Is.EqualTo((false, AgentToolkitInstallationState.Outdated, true)));
        await manager.UpdateAsync(status, s_server, groups);
        var updated = Of(manager.List(groups), "claude-code");
        Assert.That((updated.HasMcp, updated.State), Is.EqualTo((true, AgentToolkitInstallationState.UpToDate)));
    }

    [Test]
    public async Task A_failed_registration_does_not_age_another_agent_or_get_lost_on_a_skills_install()
    {
        var groups = AgentToolkitOptionalGroups.None;
        var manager = Manager(cli: FailAdd);
        await manager.InstallAsync(Request("cursor"));
        await manager.InstallAsync(Request("claude-code"));
        await manager.InstallAsync(Request("claude-code", subagents: false, mcp: false));
        var list = manager.List(groups);
        var cursor = Of(list, "cursor");
        Assert.That((cursor.HasMcp, cursor.State), Is.EqualTo((true, AgentToolkitInstallationState.UpToDate)));
        var status = Of(list, "claude-code");
        Assert.That((status.HasMcp, status.State, status.IsBehindBundle),
            Is.EqualTo((false, AgentToolkitInstallationState.Outdated, true)));
        await Manager().UpdateAsync(status, s_server, groups);
        Assert.That(manager.List(groups).All(item => item.HasMcp && item.State == AgentToolkitInstallationState.UpToDate), Is.True);
    }

    [Test]
    public async Task A_failed_replacement_of_an_existing_registration_needs_another_update([Values] bool cli)
    {
        var groups = AgentToolkitOptionalGroups.None;
        var manager = Manager();
        await manager.InstallAsync(Request(cli ? "claude-code" : "cursor"));
        var installed = manager.List(groups).Single();
        Assert.That(installed.HasMcp, Is.True);
        await Manager(cli: FailAdd).UpdateAsync(installed, cli ? s_server : null, groups);
        var failed = manager.List(groups).Single();
        Assert.That((failed.State, failed.IsBehindBundle), Is.EqualTo((AgentToolkitInstallationState.Outdated, true)));
        await manager.UpdateAsync(failed, s_server, groups);
        var updated = manager.List(groups).Single();
        Assert.That((updated.HasMcp, updated.State), Is.EqualTo((true, AgentToolkitInstallationState.UpToDate)));
    }

    [Test]
    public async Task Removing_mcp_cancels_a_pending_replacement([Values] bool cli)
    {
        var manager = Manager();
        var groups = AgentToolkitOptionalGroups.None;
        await manager.InstallAsync(Request(cli ? "claude-code" : "cursor"));
        await Manager(cli: FailAdd).UpdateAsync(manager.List(groups).Single(), cli ? s_server : null, groups);
        var failed = manager.List(groups).Single();
        Assert.That((failed.HasMcp, failed.IsBehindBundle), Is.EqualTo((true, true)));

        var report = await manager.UninstallAsync(failed.Installation, destinations =>
            Task.FromResult<AgentToolkitDestinations?>(destinations with { Skills = null, Subagents = null }));
        Assert.That(report!.RemovedMcp, Is.True);
        var remaining = manager.List(groups).Single();
        Assert.That((remaining.HasSkills, remaining.HasMcp, remaining.IsBehindBundle, remaining.State),
            Is.EqualTo((true, false, false, AgentToolkitInstallationState.UpToDate)));
        Assert.That(AgentToolkitInstallManifestStore.Load(_manifest)!.McpLayout, Is.EqualTo(AgentToolkitInstallManifest.CurrentMcpLayout));
        await manager.UpdateAsync(remaining, s_server, groups);
        Assert.That(manager.List(groups).Single().HasMcp, Is.False);
    }

    [Test]
    public async Task Giving_up_shared_mcp_cancels_only_that_agents_pending_replacement()
    {
        var manager = Manager();
        var groups = AgentToolkitOptionalGroups.None;
        string project = Project();
        await manager.InstallAsync(Request("claude-code", project));
        await manager.InstallAsync(Request("github-copilot", project));
        await manager.UpdateAsync(Of(manager.List(groups), "claude-code"), null, groups);
        var failed = Of(manager.List(groups), "claude-code");
        Assert.That((failed.HasMcp, failed.IsBehindBundle), Is.EqualTo((true, true)));

        var report = await manager.UninstallAsync(failed.Installation, destinations =>
            Task.FromResult<AgentToolkitDestinations?>(destinations with { Skills = null }));
        Assert.That(report!.RemovedMcp, Is.False);
        var remaining = Of(manager.List(groups), "claude-code");
        Assert.That((remaining.HasSkills, remaining.HasSubagents, remaining.HasMcp, remaining.State),
            Is.EqualTo((true, false, false, AgentToolkitInstallationState.UpToDate)));
        await manager.UpdateAsync(remaining, s_server, groups);
        var list = manager.List(groups);
        Assert.That(Of(list, "claude-code").HasMcp, Is.False);
        Assert.That(Of(list, "github-copilot").HasMcp, Is.True);
    }

    [Test]
    public async Task A_deleted_target_does_not_hide_a_new_registration_request([Values] bool legacy)
    {
        var manager = Manager();
        var groups = AgentToolkitOptionalGroups.None;
        await manager.InstallAsync(Request("cursor"));
        string original = Path.Combine(_home, ".cursor", "mcp.json");
        File.Delete(original);
        if (legacy)
        {
            var manifest = AgentToolkitInstallManifestStore.Load(_manifest)!;
            AgentToolkitInstallManifestStore.Save(_manifest, manifest with { McpTargets = [], McpLayout = 0 });
        }
        else
        {
            var overrides = new AgentToolkitOverrides(McpConfigFileName: "other.json", McpServersPropertyName: "servers");
            await manager.InstallAsync(Request("cursor", overrides: overrides) with { McpServer = null });
            Assert.That(AgentToolkitInstallManifestStore.Load(_manifest)!.Installations!.Single().McpLocation, Is.Null);
        }

        var pending = manager.List(groups).Single();
        Assert.That((pending.HasMcp, pending.IsBehindBundle), Is.EqualTo((false, true)));
        await manager.UpdateAsync(pending, s_server, groups);
        var updated = manager.List(groups).Single();
        Assert.That((updated.HasMcp, updated.State), Is.EqualTo((true, AgentToolkitInstallationState.UpToDate)));
        Assert.That(File.Exists(original), Is.EqualTo(legacy));
        if (!legacy)
            Assert.That(JsonNode.Parse(File.ReadAllText(Path.Combine(_home, "other.json")))!["servers"]!["beutl-agent"], Is.Not.Null);
    }

    [Test]
    public async Task An_update_respects_an_install_without_mcp()
    {
        var groups = AgentToolkitOptionalGroups.None;
        var manager = Manager(cli: _ => throw new InvalidOperationException("MCP was not requested."));
        await manager.InstallAsync(Request("claude-code", mcp: false));
        var status = manager.List(groups).Single();
        Assert.That((status.HasMcp, status.State), Is.EqualTo((false, AgentToolkitInstallationState.UpToDate)));
        await manager.UpdateAsync(status, s_server, groups);
        Assert.That(manager.List(groups).Single().HasMcp, Is.False);
    }

    [Test]
    public async Task Forgetting_a_pending_installation_does_not_enable_mcp_for_another_agent()
    {
        var groups = AgentToolkitOptionalGroups.None;
        var manager = Manager();
        await manager.InstallAsync(Request("claude-code", mcp: false));
        string project = Project();
        await manager.InstallAsync(Request("cursor", project) with { McpServer = null });
        Directory.Move(project, Path.Combine(_root, "moved"));
        await manager.ForgetAsync(Of(manager.List(groups), "cursor").Installation);

        var remaining = manager.List(groups).Single();
        Assert.That((remaining.HasMcp, remaining.State), Is.EqualTo((false, AgentToolkitInstallationState.UpToDate)));
    }

    [Test]
    public async Task A_retry_uses_the_requested_configuration_file_and_property()
    {
        var groups = AgentToolkitOptionalGroups.None;
        var manager = Manager();
        var overrides = new AgentToolkitOverrides(McpConfigFileName: "custom.json", McpServersPropertyName: "servers");
        await manager.InstallAsync(Request("cursor", overrides: overrides) with { McpServer = null });
        var status = manager.List(groups).Single();
        Assert.That((status.HasMcp, status.State), Is.EqualTo((false, AgentToolkitInstallationState.Outdated)));
        await manager.UpdateAsync(status, s_server, groups);
        var updated = manager.List(groups).Single();
        Assert.That((updated.HasMcp, updated.State), Is.EqualTo((true, AgentToolkitInstallationState.UpToDate)));
        Assert.That(JsonNode.Parse(File.ReadAllText(Path.Combine(_home, "custom.json")))!["servers"]!["beutl-agent"], Is.Not.Null);
    }

    [Test]
    public async Task A_failed_replacement_keeps_the_old_location_but_retries_the_new_settings([Values] bool deleteOriginal)
    {
        var manager = Manager();
        var groups = AgentToolkitOptionalGroups.None;
        await manager.InstallAsync(Request("cursor"));
        string original = Path.Combine(_home, ".cursor", "mcp.json");
        string custom = Path.Combine(_home, "custom.json");
        File.WriteAllText(custom, "{ // keep this comment\n}");
        var overrides = new AgentToolkitOverrides(McpConfigFileName: "custom.json", McpServersPropertyName: "servers");
        var report = await manager.InstallAsync(Request("cursor", overrides: overrides));
        Assert.That(report.ManualMcpEdit, Is.Not.Null);
        Assert.That(manager.List(groups).Single().Installation.McpLocation, Is.EqualTo(original));

        File.WriteAllText(custom, "{}");
        if (deleteOriginal)
            File.Delete(original);
        await manager.UpdateAsync(manager.List(groups).Single(), s_server, groups);
        // The previous registration can still be listed separately for removal.
        var updated = manager.List(groups).Single(status => status.HasSkills);
        Assert.That(updated.Installation.McpLocation, Is.EqualTo(custom));
        Assert.That(updated.Installation.McpPending, Is.False);
        Assert.That(File.Exists(original), Is.EqualTo(!deleteOriginal));
        Assert.That(JsonNode.Parse(File.ReadAllText(custom))!["servers"]!["beutl-agent"], Is.Not.Null);
    }

    [Test]
    public async Task A_failed_registration_alone_keeps_no_installation()
    {
        var manager = Manager(cli: FailAdd);
        await manager.InstallAsync(Request("claude-code", skills: false, subagents: false));
        Assert.That(manager.List(AgentToolkitOptionalGroups.None), Is.Empty);
        await manager.InstallAsync(Request("claude-code"));
        var status = manager.List(AgentToolkitOptionalGroups.None).Single();
        var report = await manager.UninstallAsync(status.Installation,
            destinations => Task.FromResult<AgentToolkitDestinations?>(destinations));
        Assert.That(report!.RemovedMcp, Is.False);
        Assert.That(report.RemovedFileCount, Is.Positive);
        Assert.That(File.Exists(_manifest), Is.False);
        Assert.That(manager.List(AgentToolkitOptionalGroups.None), Is.Empty);
    }

    [Test]
    public async Task Each_installation_stays_outdated_until_it_is_updated_itself()
    {
        AgentToolkitInstallationManager old = Manager();
        await old.InstallAsync(Request("claude-code"));
        await old.InstallAsync(Request("cursor"));
        Assert.That(old.List(AgentToolkitOptionalGroups.None).Select(status => status.State),
            Is.All.EqualTo(AgentToolkitInstallationState.UpToDate));

        AgentToolkitInstallationManager updated = Manager(Newer());
        IReadOnlyList<AgentToolkitInstallationStatus> before = updated.List(AgentToolkitOptionalGroups.None);
        await updated.UpdateAsync(Of(before, "cursor"), s_server, AgentToolkitOptionalGroups.None);
        IReadOnlyList<AgentToolkitInstallationStatus> after = updated.List(AgentToolkitOptionalGroups.None);

        Assert.Multiple(() =>
        {
            Assert.That(before.Select(status => status.State), Is.All.EqualTo(AgentToolkitInstallationState.Outdated));
            Assert.That(before.Select(status => status.IsBehindBundle), Is.All.True);
            Assert.That(Of(after, "cursor").State, Is.EqualTo(AgentToolkitInstallationState.UpToDate));
            // One record of what the last install took used to hide this one.
            Assert.That(Of(after, "claude-code").State, Is.EqualTo(AgentToolkitInstallationState.Outdated));
            Assert.That(File.ReadAllText(Path.Combine(_home, ".cursor", "skills", "edit", "SKILL.md")), Is.EqualTo("edit v2"));
            Assert.That(File.ReadAllText(Path.Combine(_home, ".claude", "skills", "edit", "SKILL.md")), Is.EqualTo("edit v1"));
        });
    }

    [Test]
    public async Task An_update_installs_the_parts_the_installation_has_and_no_others()
    {
        string project = Project();
        await Manager().InstallAsync(Request("claude-code", project, skills: false, mcp: false));

        // A newer skill is no reason to update an installation without skills.
        AgentToolkitInstallationManager newerSkill = Manager(Newer());
        Assert.That(newerSkill.List(AgentToolkitOptionalGroups.None).Single().State,
            Is.EqualTo(AgentToolkitInstallationState.UpToDate));

        AgentToolkitInstallationManager newerAgent = Manager([.. s_assets.Take(3), s_assets[3] with { Content = "Build v2" }]);
        AgentToolkitInstallationStatus status = newerAgent.List(AgentToolkitOptionalGroups.None).Single();
        Assert.That(status, Is.EqualTo(status with
        {
            HasSkills = false,
            HasSubagents = true,
            HasMcp = false,
            State = AgentToolkitInstallationState.Outdated,
        }));
        await newerAgent.UpdateAsync(status, s_server, AgentToolkitOptionalGroups.None);

        Assert.Multiple(() =>
        {
            Assert.That(newerAgent.List(AgentToolkitOptionalGroups.None).Single().State,
                Is.EqualTo(AgentToolkitInstallationState.UpToDate));
            Assert.That(File.ReadAllText(Path.Combine(project, ".claude", "agents", "builder.md")), Is.EqualTo("Build v2"));
            Assert.That(Directory.Exists(Path.Combine(project, ".claude", "skills")), Is.False);
            Assert.That(File.Exists(Path.Combine(project, ".mcp.json")), Is.False);
        });
    }

    [Test]
    public async Task Parts_installed_one_after_another_are_one_installation()
    {
        string project = Project();
        AgentToolkitInstallationManager manager = Manager();
        await manager.InstallAsync(Request("claude-code", project, subagents: false, mcp: false));
        await Manager(Newer()).InstallAsync(Request("claude-code", project, skills: false));

        AgentToolkitInstallationStatus status = Manager(Newer()).List(AgentToolkitOptionalGroups.None).Single();
        Assert.Multiple(() =>
        {
            Assert.That((status.HasSkills, status.HasSubagents, status.HasMcp), Is.EqualTo((true, true, true)));
            // The second install did not touch the skills, which are the older ones.
            Assert.That(status.State, Is.EqualTo(AgentToolkitInstallationState.Outdated));
        });
    }

    // The settings turn the optional skills on and off: an installation then differs from them, but not from the bundle.
    [Test]
    public async Task Turning_an_optional_group_on_or_off_asks_to_update_the_installed_skills()
    {
        AgentToolkitInstallationManager manager = Manager();
        await manager.InstallAsync(Request("cursor"));
        await manager.InstallAsync(Request("claude-code", skills: false, mcp: false));

        AgentToolkitInstallationStatus turnedOn = Of(manager.List(s_optional), "cursor");
        AgentToolkitInstallationState withoutSkills = Of(manager.List(s_optional), "claude-code").State;
        await manager.UpdateAsync(turnedOn, s_server, s_optional);
        string film = Path.Combine(_home, ".cursor", "skills", "film", "SKILL.md");
        bool installed = File.Exists(film);
        AgentToolkitInstallationState on = Of(manager.List(s_optional), "cursor").State;
        AgentToolkitInstallationStatus turnedOff = Of(manager.List(AgentToolkitOptionalGroups.None), "cursor");
        await manager.UpdateAsync(turnedOff, s_server, AgentToolkitOptionalGroups.None);

        Assert.Multiple(() =>
        {
            Assert.That((turnedOn.State, turnedOn.IsBehindBundle), Is.EqualTo((AgentToolkitInstallationState.Outdated, false)));
            Assert.That(withoutSkills, Is.EqualTo(AgentToolkitInstallationState.UpToDate));
            Assert.That(installed, Is.True);
            Assert.That(on, Is.EqualTo(AgentToolkitInstallationState.UpToDate));
            Assert.That((turnedOff.State, turnedOff.IsBehindBundle), Is.EqualTo((AgentToolkitInstallationState.Outdated, false)));
            Assert.That(File.Exists(film), Is.False);
        });
    }

    [Test]
    public async Task A_change_to_an_optional_group_concerns_only_the_installations_that_took_it()
    {
        AgentToolkitInstallationManager manager = Manager();
        await manager.InstallAsync(Request("cursor"));
        await manager.InstallAsync(Request("claude-code", groups: s_optional));
        AgentToolkitInstallationManager newer = Manager([.. s_assets.Take(2), s_assets[2] with { Content = "film v2" }, s_assets[3]]);

        Assert.Multiple(() =>
        {
            Assert.That(Of(newer.List(AgentToolkitOptionalGroups.None), "cursor").IsBehindBundle, Is.False);
            Assert.That(Of(newer.List(s_optional), "claude-code").IsBehindBundle, Is.True);
        });
    }

    // As on a PC where several agents were set up over the months: only the paths are recorded.
    [Test]
    public async Task Installations_of_earlier_versions_are_told_from_their_folders()
    {
        string project = Project();
        AgentToolkitInstallationManager manager = Manager();
        await manager.InstallAsync(Request("codex"));
        await manager.InstallAsync(Request("claude-code", skills: false));
        await manager.InstallAsync(Request("opencode"));
        await manager.InstallAsync(Request("cursor", project));
        await manager.InstallAsync(Request(AgentToolkitTarget.CustomAgentId, Project("custom"), overrides: new("my-skills", "my-agents")));
        ForgetInstallations();

        AgentToolkitInstallationStatus[] list = [.. manager.List(AgentToolkitOptionalGroups.None)];

        Assert.That(
            list.Select(status => (
                status.Installation.AgentId, status.Installation.Scope, status.Installation.Root,
                (status.HasSkills, status.HasSubagents, status.HasMcp), status.State)),
            Is.EquivalentTo(new[]
            {
                ("codex", AgentInstallScope.Global, _home, (true, true, true), AgentToolkitInstallationState.UpToDate),
                ("claude-code", AgentInstallScope.Global, _home, (false, true, true), AgentToolkitInstallationState.UpToDate),
                ("opencode", AgentInstallScope.Global, _home, (true, false, false), AgentToolkitInstallationState.UpToDate),
                ("cursor", AgentInstallScope.Project, project, (true, false, true), AgentToolkitInstallationState.UpToDate),
                (AgentToolkitTarget.CustomAgentId, AgentInstallScope.Project, Path.Combine(_root, "custom"), (true, true, true),
                    AgentToolkitInstallationState.UpToDate),
            }));
    }

    [Test]
    public async Task Unrecorded_installations_are_compared_by_their_files_and_updated_one_by_one()
    {
        AgentToolkitInstallationManager manager = Manager();
        await manager.InstallAsync(Request("codex"));
        await manager.InstallAsync(Request("claude-code"));
        ForgetInstallations();

        AgentToolkitInstallationManager newer = Manager(Newer());
        IReadOnlyList<AgentToolkitInstallationStatus> before = newer.List(AgentToolkitOptionalGroups.None);
        await newer.UpdateAsync(Of(before, "codex"), s_server, AgentToolkitOptionalGroups.None);
        IReadOnlyList<AgentToolkitInstallationStatus> after = newer.List(AgentToolkitOptionalGroups.None);

        Assert.Multiple(() =>
        {
            Assert.That(before.Select(status => status.State), Is.All.EqualTo(AgentToolkitInstallationState.Outdated));
            Assert.That(Of(after, "codex").State, Is.EqualTo(AgentToolkitInstallationState.UpToDate));
            Assert.That(Of(after, "claude-code").State, Is.EqualTo(AgentToolkitInstallationState.Outdated));
            Assert.That(AgentToolkitInstallManifestStore.Load(_manifest)!.Installations!.Select(item => item.AgentId),
                Is.EquivalentTo(new[] { "codex", "claude-code" }));
        });
    }

    // An update deletes a skill that is no longer shipped only while it is as it was installed.
    [Test]
    public async Task A_retired_skill_asks_for_an_update_unless_it_was_edited()
    {
        await Manager([.. s_assets, new(AgentToolkitAssetKind.Skill, "retired/SKILL.md", "retired")]).InstallAsync(Request("opencode"));
        ForgetInstallations();
        AgentToolkitInstallationState unedited = Manager().List(AgentToolkitOptionalGroups.None).Single().State;

        File.WriteAllText(Path.Combine(_home, ".config", "opencode", "skills", "retired", "SKILL.md"), "mine now");

        Assert.Multiple(() =>
        {
            Assert.That(unedited, Is.EqualTo(AgentToolkitInstallationState.Outdated));
            Assert.That(Manager().List(AgentToolkitOptionalGroups.None).Single().State, Is.EqualTo(AgentToolkitInstallationState.UpToDate));
        });
    }

    [Test]
    public async Task A_shared_folder_goes_to_the_preferred_agent_and_else_to_the_shared_entry()
    {
        string project = Project();
        await Manager().InstallAsync(Request("zed", project));
        ForgetInstallations();

        string Shown(string? preferred) => Manager(preferred: preferred).List(AgentToolkitOptionalGroups.None).Single().Installation.AgentId;

        Assert.Multiple(() =>
        {
            Assert.That(Shown("zed"), Is.EqualTo("zed"));
            Assert.That(Shown("claude-code"), Is.EqualTo("universal"));
            Assert.That(Shown(null), Is.EqualTo("universal"));
        });
    }

    // Versions before the registrations were recorded wrote "beutl-agent" and "beutl-live", the latter with a token.
    [Test]
    public async Task An_unrecorded_registration_is_found_in_the_configuration_and_replaced()
    {
        string project = Project(), plain = Project("plain");
        await Manager().InstallAsync(Request("cursor", project));
        await Manager().InstallAsync(Request("cursor", plain, mcp: false));
        ForgetInstallations(forgetMcp: true);
        string config = Path.Combine(project, ".cursor", "mcp.json");
        File.WriteAllText(config, """{"mcpServers":{"beutl-agent":{},"beutl-live":{"url":"http://127.0.0.1/"},"other":{}}}""");

        AgentToolkitInstallationManager manager = Manager();
        IReadOnlyList<AgentToolkitInstallationStatus> before = manager.List(AgentToolkitOptionalGroups.None);
        AgentToolkitInstallationStatus outdated = before.Single(status => status.Installation.Root == project);
        await manager.UpdateAsync(outdated, s_server, AgentToolkitOptionalGroups.None);

        Assert.Multiple(() =>
        {
            Assert.That((outdated.HasMcp, outdated.State), Is.EqualTo((true, AgentToolkitInstallationState.Outdated)));
            AgentToolkitInstallationStatus other = before.Single(status => status.Installation.Root == plain);
            Assert.That((other.HasMcp, other.State), Is.EqualTo((false, AgentToolkitInstallationState.UpToDate)));
            Assert.That(JsonNode.Parse(File.ReadAllText(config))!["mcpServers"]!.AsObject().Select(entry => entry.Key),
                Is.EquivalentTo(new[] { "beutl-agent", "other" }));
            Assert.That(manager.List(AgentToolkitOptionalGroups.None).Select(status => status.State),
                Is.All.EqualTo(AgentToolkitInstallationState.UpToDate));
            Assert.That(AgentToolkitInstallManifestStore.Load(_manifest)!.McpLayout,
                Is.EqualTo(AgentToolkitInstallManifest.CurrentMcpLayout));
        });
    }

    // As a dotfiles manager keeps it: the agent's file is a link to the configuration.
    [Test]
    public async Task An_unrecorded_registration_behind_a_link_is_listed_once_after_the_update()
    {
        string project = Project(), kept = Path.Combine(project, "kept.json"), config = Path.Combine(project, ".cursor", "mcp.json");
        await Manager().InstallAsync(Request("cursor", project));
        ForgetInstallations(forgetMcp: true);
        File.Move(config, kept);
        try
        {
            File.CreateSymbolicLink(config, kept);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Ignore("Symlink creation is unavailable.");
        }

        AgentToolkitInstallationManager manager = Manager();
        await manager.UpdateAsync(manager.List(AgentToolkitOptionalGroups.None).Single(), s_server, AgentToolkitOptionalGroups.None);

        Assert.That(
            manager.List(AgentToolkitOptionalGroups.None).Select(status => (status.Installation.AgentId, status.HasMcp, status.State)),
            Is.EqualTo(new[] { ("cursor", true, AgentToolkitInstallationState.UpToDate) }));
    }

    [Test]
    [TestCase(true)]
    [TestCase(false)]
    public async Task An_unrecorded_registration_of_the_cli_is_expected_where_mcp_was_installed(bool expected)
    {
        await Manager().InstallAsync(Request("claude-code"));
        ForgetInstallations(forgetMcp: true);

        AgentToolkitInstallationStatus status = new AgentToolkitInstallationManager
        {
            ManifestPath = _manifest,
            UserProfile = _home,
            Assets = s_assets,
            ExpectsUnrecordedMcp = expected,
        }.List(AgentToolkitOptionalGroups.None).Single();

        Assert.That((status.HasMcp, status.State), Is.EqualTo((expected, expected
            ? AgentToolkitInstallationState.Outdated : AgentToolkitInstallationState.UpToDate)));
    }

    // Records the registrations as an earlier version left them.
    private void AgeMcp()
    {
        AgentToolkitInstallManifest manifest = AgentToolkitInstallManifestStore.Load(_manifest)!;
        AgentToolkitInstallManifestStore.Save(_manifest, manifest with
        {
            McpLayout = 0,
            McpTargets = [.. manifest.McpTargets!.Select(target => target with { Layout = 0 })],
        });
    }

    [Test]
    public async Task The_old_mcp_layout_stays_recorded_until_every_registration_is_replaced()
    {
        string project = Project(), other = Project("other"), plain = Project("plain");
        AgentToolkitInstallationManager manager = Manager();
        await manager.InstallAsync(Request("cursor", project));
        await manager.InstallAsync(Request("claude-code", other));
        AgeMcp();

        IReadOnlyList<AgentToolkitInstallationStatus> before = manager.List(AgentToolkitOptionalGroups.None);
        await manager.InstallAsync(Request("cline", plain, mcp: false));
        int withoutMcp = AgentToolkitInstallManifestStore.Load(_manifest)!.McpLayout;
        await manager.UpdateAsync(Of(before, "cursor"), s_server, AgentToolkitOptionalGroups.None);
        AgentToolkitInstallManifest first = AgentToolkitInstallManifestStore.Load(_manifest)!;
        IReadOnlyList<AgentToolkitInstallationStatus> between = manager.List(AgentToolkitOptionalGroups.None);
        await manager.UpdateAsync(Of(before, "claude-code"), s_server, AgentToolkitOptionalGroups.None);
        AgentToolkitInstallManifest second = AgentToolkitInstallManifestStore.Load(_manifest)!;

        Assert.Multiple(() =>
        {
            Assert.That(before.Select(status => status.IsBehindBundle), Is.All.True);
            Assert.That(withoutMcp, Is.EqualTo(0));
            Assert.That(first.McpLayout, Is.EqualTo(0));
            Assert.That(first.McpTargets!.Select(target => target.Layout), Is.EquivalentTo(new[] { 0, 1 }));
            Assert.That(Of(between, "cursor").State, Is.EqualTo(AgentToolkitInstallationState.UpToDate));
            Assert.That(Of(between, "claude-code").State, Is.EqualTo(AgentToolkitInstallationState.Outdated));
            Assert.That(second.McpLayout, Is.EqualTo(AgentToolkitInstallManifest.CurrentMcpLayout));
        });
    }

    [Test]
    public async Task A_registration_whose_configuration_is_gone_does_not_hold_the_layout_back()
    {
        string project = Project(), other = Project("other");
        AgentToolkitInstallationManager manager = Manager();
        await manager.InstallAsync(Request("cursor", project));
        await manager.InstallAsync(Request("cursor", other));
        AgeMcp();
        File.Delete(Path.Combine(other, ".cursor", "mcp.json"));

        await manager.InstallAsync(Request("cursor", project));

        Assert.That(AgentToolkitInstallManifestStore.Load(_manifest)!.McpLayout,
            Is.EqualTo(AgentToolkitInstallManifest.CurrentMcpLayout));
    }

    // From before the registrations were recorded, so that nobody knows where the old entries are.
    [Test]
    public async Task An_unknown_old_layout_ends_with_an_install_that_replaces_the_entry_or_has_none_to_replace()
    {
        int LayoutNow() => AgentToolkitInstallManifestStore.Load(_manifest)!.McpLayout;
        void Reset() => AgentToolkitInstallManifestStore.Save(_manifest, new AgentToolkitInstallManifest("stale", []));
        string project = Project();
        AgentToolkitInstallationManager manager = Manager();

        Reset();
        // There is no server to register, so the configuration still has the old entries.
        await manager.InstallAsync(Request("cursor", project) with { McpServer = null });
        int withoutServer = LayoutNow();
        await manager.InstallAsync(Request("cursor", project));
        int replaced = LayoutNow();
        Reset();
        await manager.InstallAsync(Request("cline", project));

        Assert.Multiple(() =>
        {
            Assert.That(withoutServer, Is.EqualTo(0));
            Assert.That(replaced, Is.EqualTo(AgentToolkitInstallManifest.CurrentMcpLayout));
            Assert.That(LayoutNow(), Is.EqualTo(AgentToolkitInstallManifest.CurrentMcpLayout), "Cline takes no registration.");
        });
    }

    [Test]
    public async Task What_another_installation_uses_too_stays_when_one_is_removed()
    {
        string project = Project();
        AgentToolkitInstallationManager manager = Manager();
        await manager.InstallAsync(Request("codex", project));
        await manager.InstallAsync(Request("zed", project));
        string skill = Path.Combine(project, ".agents", "skills", "edit", "SKILL.md");
        string agent = Path.Combine(project, ".codex", "agents", "builder.toml");

        AgentToolkitDestinations? offered = null;
        await manager.UninstallAsync(Of(manager.List(AgentToolkitOptionalGroups.None), "codex").Installation, destinations =>
        {
            offered = destinations;
            return Task.FromResult<AgentToolkitDestinations?>(destinations);
        });

        Assert.Multiple(() =>
        {
            Assert.That(offered!.Skills, Is.Null);
            Assert.That(offered.Shared, Is.EqualTo(new[] { Path.Combine(project, ".agents", "skills") }));
            Assert.That(File.Exists(skill), Is.True);
            Assert.That(File.Exists(agent), Is.False);
            Assert.That(manager.List(AgentToolkitOptionalGroups.None).Select(status => status.Installation.AgentId),
                Is.EqualTo(new[] { "zed" }));
        });

        await manager.UninstallAsync(Of(manager.List(AgentToolkitOptionalGroups.None), "zed").Installation,
            destinations => Task.FromResult<AgentToolkitDestinations?>(destinations));
        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(skill), Is.False);
            Assert.That(File.Exists(_manifest), Is.False);
        });
    }

    // A manager of a profile of its own, with a CLI that keeps its registrations where `claude mcp add` does.
    private AgentToolkitInstallationManager Profile(string name) => new()
    {
        ManifestPath = Path.Combine(_root, name + ".json"),
        UserProfile = _home,
        BeutlHome = Directory.CreateDirectory(Path.Combine(_root, name)).FullName,
        Assets = s_assets,
        RunMcpCli = command =>
        {
            string path = Path.Combine(_home, ".claude.json");
            var servers = new JsonObject();
            if (command.Arguments.Contains("add"))
            {
                string home = command.Arguments.Single(argument => argument.StartsWith("BEUTL_HOME=", StringComparison.Ordinal));
                servers["beutl-agent"] = new JsonObject { ["env"] = new JsonObject { ["BEUTL_HOME"] = home["BEUTL_HOME=".Length..] } };
            }

            File.WriteAllText(path, new JsonObject { ["mcpServers"] = servers }.ToJsonString());
            return Task.FromResult(new McpCliResult(true, 0, ""));
        },
    };

    private static readonly TestCaseData[] s_registrations =
    [
        new("claude-code", true, ".mcp.json"),
        new("codex", true, Path.Combine(".codex", "config.toml")),
        new("claude-code", false, ".claude.json"),
    ];

    private static Task<AgentToolkitDestinations?> All(AgentToolkitDestinations destinations)
        => Task.FromResult<AgentToolkitDestinations?>(destinations);

    [TestCaseSource(nameof(s_registrations))]
    public async Task A_registration_that_another_profile_replaced_is_left_to_it(string agentId, bool isProject, string file)
    {
        IReadOnlySet<string> groups = AgentToolkitOptionalGroups.None;
        string root = isProject ? Project() : _home;
        AgentToolkitInstallRequest request = Request(agentId, isProject ? root : null);
        AgentToolkitInstallationManager first = Profile("first"), second = Profile("second");
        await first.InstallAsync(request);
        // Without a server the update stays pending, which is no claim to what another profile installs meanwhile.
        await first.UpdateAsync(first.List(groups).Single(), null, groups);
        AgentToolkitInstallationStatus stale = first.List(groups).Single();
        Assert.That((stale.HasMcp, stale.Installation.McpPending), Is.EqualTo((true, true)));
        await second.InstallAsync(request with { InstallSkills = false, InstallSubagents = false });

        await first.UpdateAsync(stale, s_server, groups);
        Assert.That(Registered(), Is.EqualTo("second"));
        AgentToolkitInstallationStatus status = first.List(groups).Single();
        Assert.That((status.HasSkills, status.HasMcp, status.State),
            Is.EqualTo((true, false, AgentToolkitInstallationState.UpToDate)));
        await first.UpdateAsync(status, s_server, groups);
        Assert.That(Registered(), Is.EqualTo("second"));
        AgentToolkitUninstallReport? report = await first.UninstallAsync(first.List(groups).Single().Installation, destinations =>
        {
            Assert.That(destinations.Mcp, Is.Null);
            return All(destinations);
        });
        Assert.That((report!.RemovedMcp, Registered()), Is.EqualTo((false, "second")));

        // The profile that has it removes it, and one that installs again takes it.
        await first.InstallAsync(request);
        Assert.That((Registered(), second.List(groups).Count), Is.EqualTo(("first", 0)));
        report = await first.UninstallAsync(first.List(groups).Single().Installation, All);
        Assert.That((report!.RemovedMcp, Registered()), Is.EqualTo((true, "")));

        string Registered()
        {
            string text = File.ReadAllText(Path.Combine(root, file));
            return string.Concat(new[] { "first", "second" }.Where(text.Contains));
        }
    }

    [Test]
    public async Task A_profile_that_installs_while_another_asks_what_to_remove_keeps_its_registration()
    {
        AgentToolkitInstallationManager first = Profile("first"), second = Profile("second");
        AgentToolkitInstallRequest request = Request("claude-code", Project(), skills: false, subagents: false);
        await first.InstallAsync(request);
        await first.UninstallAsync(first.List(AgentToolkitOptionalGroups.None).Single().Installation, async destinations =>
        {
            Assert.That(destinations.Mcp, Is.Not.Null);
            await second.InstallAsync(request);
            return destinations;
        });

        Assert.That(File.ReadAllText(Path.Combine(Project(), ".mcp.json")), Does.Contain("second"));
    }

    [Test]
    public async Task A_registration_stays_with_a_profile_whose_folder_was_moved()
    {
        await Profile("old").InstallAsync(Request("claude-code", Project()));
        Directory.Delete(Path.Combine(_root, "old"));
        File.Move(Path.Combine(_root, "old.json"), Path.Combine(_root, "new.json"));
        AgentToolkitInstallationManager moved = Profile("new");
        AgentToolkitInstallationStatus status = moved.List(AgentToolkitOptionalGroups.None).Single();
        Assert.That(status.HasMcp, Is.True);

        AgentToolkitUninstallReport? report = await moved.UninstallAsync(status.Installation, All);
        Assert.That(report!.RemovedMcp, Is.True);
        Assert.That(File.ReadAllText(Path.Combine(Project(), ".mcp.json")), Does.Not.Contain("beutl-agent"));
    }

    // As people do who keep their skills in one place: ~/.claude/skills is a link to ~/.agents/skills.
    [Test]
    public async Task Agents_whose_folders_are_linked_share_one_copy_of_the_files()
    {
        string shared = Directory.CreateDirectory(Path.Combine(_home, ".agents", "skills")).FullName;
        Directory.CreateDirectory(Path.Combine(_home, ".claude"));
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(_home, ".claude", "skills"), shared);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Ignore("Symlink creation is unavailable.");
        }

        string skill = Path.Combine(shared, "edit", "SKILL.md");
        await Manager().InstallAsync(Request("codex", mcp: false));
        await Manager().InstallAsync(Request("claude-code", mcp: false));
        bool installed = File.Exists(skill);

        AgentToolkitInstallationManager newer = Manager(Newer());
        var backups = new List<BackedUpFile>();
        foreach (AgentToolkitInstallationStatus status in newer.List(AgentToolkitOptionalGroups.None))
            backups.AddRange((await newer.UpdateAsync(status, s_server, AgentToolkitOptionalGroups.None)).BackedUpFiles);
        string updated = File.ReadAllText(skill);
        AgentToolkitInstallationState[] states =
            [.. newer.List(AgentToolkitOptionalGroups.None).Select(status => status.State)];

        AgentToolkitDestinations? offered = null;
        await newer.UninstallAsync(Of(newer.List(AgentToolkitOptionalGroups.None), "claude-code").Installation, destinations =>
        {
            offered = destinations;
            return Task.FromResult<AgentToolkitDestinations?>(destinations);
        });

        Assert.Multiple(() =>
        {
            Assert.That(installed, Is.True, "The second install wrote the files that the first one had, and kept them.");
            Assert.That(updated, Is.EqualTo("edit v2"));
            Assert.That(backups, Is.Empty, "Nobody edited them.");
            Assert.That(states, Is.EqualTo(new[] { AgentToolkitInstallationState.UpToDate, AgentToolkitInstallationState.UpToDate }));
            Assert.That(offered!.Skills, Is.Null);
            Assert.That(offered.Shared, Has.Count.EqualTo(1));
            Assert.That(File.Exists(skill), Is.True, "Codex still uses them.");
        });
    }

    [Test]
    public async Task Files_removed_by_hand_take_the_installation_off_the_list([Values] bool isEarlierVersion)
    {
        string project = Project();
        AgentToolkitInstallationManager manager = Manager();
        await manager.InstallAsync(Request("cline", project));
        await manager.InstallAsync(Request("opencode"));
        await manager.InstallAsync(Request("warp", project, skills: false));
        if (isEarlierVersion)
            ForgetInstallations();
        Directory.Delete(Path.Combine(project, ".agents"), recursive: true);
        Directory.Delete(Path.Combine(project, ".warp"), recursive: true);
        Directory.Delete(Path.Combine(_home, ".config"), recursive: true);

        Assert.That(manager.List(AgentToolkitOptionalGroups.None), Is.Empty);
    }

    [Test]
    public async Task A_configuration_file_removed_by_hand_is_no_longer_recorded()
    {
        string project = Project();
        AgentToolkitInstallationManager manager = Manager();
        await manager.InstallAsync(Request("cursor", project));
        File.Delete(Path.Combine(project, ".cursor", "mcp.json"));

        AgentToolkitInstallationStatus status = manager.List(AgentToolkitOptionalGroups.None).Single();
        await manager.InstallAsync(Request("claude-code", mcp: false));

        Assert.Multiple(() =>
        {
            Assert.That((status.HasSkills, status.HasMcp), Is.EqualTo((true, false)));
            Assert.That(AgentToolkitInstallManifestStore.Load(_manifest)!.McpTargets, Is.Empty);
        });
    }

    [Test]
    public async Task A_missing_folder_is_shown_until_it_is_forgotten()
    {
        string project = Project(), other = Project("other");
        AgentToolkitInstallationManager manager = Manager();
        await manager.InstallAsync(Request("cursor", project));
        await manager.InstallAsync(Request("claude-code", project));
        await manager.InstallAsync(Request("claude-code", other));
        Directory.Move(project, project + "-away");
        Directory.Move(other, other + "-away");

        AgentToolkitInstallationStatus missing = Of(manager.List(AgentToolkitOptionalGroups.None), "cursor");
        await manager.ForgetAsync(missing.Installation);
        Directory.Move(project + "-away", project);
        Directory.Move(other + "-away", other);

        Assert.Multiple(() =>
        {
            Assert.That(missing.State, Is.EqualTo(AgentToolkitInstallationState.FolderMissing));
            // The others were as much gone, but nobody asked to forget them.
            Assert.That(manager.List(AgentToolkitOptionalGroups.None).Select(status => (
                    status.Installation.AgentId, status.Installation.Root, (status.HasSkills, status.HasSubagents, status.HasMcp))),
                Is.EquivalentTo(new[]
                {
                    ("claude-code", project, (true, true, true)), ("claude-code", other, (true, true, true)),
                }));
        });
    }

    [Test]
    public async Task What_is_on_a_disconnected_drive_stays_recorded_while_others_change([Values] bool isEarlierVersion)
    {
        string project = Project(), custom = Project("custom"), other = Project("other");
        AgentToolkitInstallationManager manager = Manager();
        await manager.InstallAsync(Request("claude-code", project));
        await manager.InstallAsync(Request(AgentToolkitTarget.CustomAgentId, custom, overrides: new("my-skills", "my-agents")));
        if (isEarlierVersion)
            ForgetInstallations();
        Directory.Move(project, project + "-away");
        Directory.Move(custom, custom + "-away");
        await manager.InstallAsync(Request("cursor", other));
        IReadOnlyList<AgentToolkitInstallationStatus> disconnected = manager.List(AgentToolkitOptionalGroups.None);
        await manager.UninstallAsync(Of(disconnected, "cursor").Installation,
            destinations => Task.FromResult<AgentToolkitDestinations?>(destinations));
        Directory.Move(project + "-away", project);
        Directory.Move(custom + "-away", custom);

        Assert.Multiple(() =>
        {
            Assert.That(
                disconnected.Where(status => status.State == AgentToolkitInstallationState.FolderMissing)
                    .Select(status => status.Installation.Root),
                Is.EquivalentTo(new[] { project, custom }));
            Assert.That(
                manager.List(AgentToolkitOptionalGroups.None).Select(status => (
                    status.Installation.Root, (status.HasSkills, status.HasSubagents, status.HasMcp), status.State)),
                Is.EquivalentTo(new[]
                {
                    (project, (true, true, true), AgentToolkitInstallationState.UpToDate),
                    (custom, (true, true, true), AgentToolkitInstallationState.UpToDate),
                }));
        });
    }

    [Test]
    public async Task A_project_that_was_moved_goes_on_in_its_new_folder()
    {
        string project = Project(), moved = Path.Combine(_root, "moved");
        await Manager().InstallAsync(Request("cursor", project));
        await Manager().InstallAsync(Request("claude-code", project));
        Directory.Move(project, moved);

        AgentToolkitInstallationManager newer = Manager(Newer());
        AgentToolkitInstallReport report = await newer.RelocateAsync(
            Of(newer.List(AgentToolkitOptionalGroups.None), "cursor"), moved, s_server, AgentToolkitOptionalGroups.None);
        IReadOnlyList<AgentToolkitInstallationStatus> list = newer.List(AgentToolkitOptionalGroups.None);

        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(Path.Combine(moved, ".agents", "skills", "edit", "SKILL.md")), Is.EqualTo("edit v2"));
            Assert.That(report.BackedUpFiles, Is.Empty, "Nobody edited the files that moved.");
            Assert.That(list.Select(status => status.Installation.Root), Is.EqualTo(new[] { moved, moved }));
            Assert.That(Of(list, "cursor").State, Is.EqualTo(AgentToolkitInstallationState.UpToDate));
            // The other agent of the project moved with it, and is updated on its own.
            Assert.That((Of(list, "claude-code").State, Of(list, "claude-code").HasMcp),
                Is.EqualTo((AgentToolkitInstallationState.Outdated, true)));
            Assert.That(Directory.Exists(project), Is.False);
        });
    }

    [Test]
    public async Task Installs_at_the_same_time_are_all_recorded()
    {
        string[] agents = ["claude-code", "codex", "cursor", "gemini-cli", "windsurf"];
        await Task.WhenAll(agents.Select(agent => Manager().InstallAsync(Request(agent))));

        Assert.That(Manager().List(AgentToolkitOptionalGroups.None).Select(status => status.Installation.AgentId), Is.EquivalentTo(agents));
    }
}
