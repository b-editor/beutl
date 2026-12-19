using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.AgentToolkit.Installation;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Language;
using Beutl.Pages.SettingsPages;
using Beutl.Testing.Headless;
using Beutl.ViewModels.SettingsPages;
using FluentAvalonia.UI.Controls;
using Tomlyn;
using Tomlyn.Model;
using UninstallDestinations = Beutl.ViewModels.SettingsPages.AiAgentSettingsPageViewModel.UninstallDestinations;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class AiAgentSettingsPageViewModelTests
{
    private static AgentChoiceItem Choice(AiAgentSettingsPageViewModel viewModel, string id)
    {
        return viewModel.AgentChoices.Single(a => a.Id == id);
    }

    [AvaloniaTest]
    public void Empty_config_defaults_to_first_catalog_agent_and_global_scope()
    {
        using var viewModel = new AiAgentSettingsPageViewModel(new AiAgentConfig());

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Multiple(() =>
        {
            Assert.That(viewModel.SelectedAgent.Value.Id, Is.EqualTo("claude-code"));
            Assert.That(viewModel.SelectedScope.Value.Scope, Is.EqualTo(AgentInstallScope.Global));
            Assert.That(viewModel.IsProjectFolderVisible.Value, Is.False);
            Assert.That(viewModel.CanInstallSubagents.Value, Is.True);
            // ~/.claude.json is app-managed, so global MCP goes through `claude mcp add`.
            Assert.That(viewModel.CanInstallMcp.Value, Is.True);
            Assert.That(
                viewModel.ResolvedSkillsPath.Value,
                Is.EqualTo(Path.Combine(home, ".claude", "skills")));
            Assert.That(viewModel.McpCommand.Value, Is.Not.Empty);
            // One MCP server serves live and headless editing; it is on by default.
            Assert.That(viewModel.InstallMcp.Value, Is.True);
            Assert.That(viewModel.CanInstallMcpServer.Value, Is.True);
            Assert.That(viewModel.IsMcpCommandMissing.Value, Is.False);
        });
    }

    [AvaloniaTest]
    public void Missing_launcher_command_disables_the_mcp_toggle()
    {
        using var viewModel = new AiAgentSettingsPageViewModel(new AiAgentConfig());

        viewModel.McpCommand.Value = "";

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.CanInstallMcpServer.Value, Is.False);
            Assert.That(viewModel.IsMcpCommandMissing.Value, Is.True);
            Assert.That(viewModel.CanInstallMcp.Value, Is.True);
        });
    }

    [AvaloniaTest]
    public void Claude_code_project_scope_enables_mcp_at_the_repo_root()
    {
        using var viewModel = new AiAgentSettingsPageViewModel(new AiAgentConfig());

        viewModel.SelectedScope.Value = viewModel.ScopeChoices.Single(
            s => s.Scope == AgentInstallScope.Project);
        viewModel.ProjectRoot.Value = "/repo";

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.CanInstallMcp.Value, Is.True);
            Assert.That(
                viewModel.ResolvedMcpConfigPath.Value,
                Is.EqualTo(Path.Combine("/repo", ".mcp.json")));
        });
    }

    [AvaloniaTest]
    public void Codex_uses_its_config_file_and_converts_subagents()
    {
        using var viewModel = new AiAgentSettingsPageViewModel(new AiAgentConfig());

        viewModel.SelectedAgent.Value = Choice(viewModel, "codex");

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.CanInstallMcp.Value, Is.True);
            Assert.That(viewModel.ResolvedMcpConfigPath.Value, Does.EndWith("config.toml"));
            // The server is a launcher, so no running editor is needed to install it.
            Assert.That(viewModel.CanInstallMcpServer.Value, Is.True);
            Assert.That(viewModel.CanInstallSubagents.Value, Is.True);
            Assert.That(
                viewModel.ResolvedSubagentsPath.Value,
                Does.EndWith(Path.Combine(".codex", "agents")));
            Assert.That(
                viewModel.ResolvedSkillsPath.Value,
                Does.EndWith(Path.Combine(".agents", "skills")));
        });
    }

    [AvaloniaTest]
    [NonParallelizable]
    [TestCase(AgentInstallScope.Global)]
    [TestCase(AgentInstallScope.Project)]
    public async Task Switching_to_codex_ignores_other_agents_mcp_overrides(AgentInstallScope scope)
    {
        string root = Path.Combine(BeutlHomeIsolation.CurrentHome!, "codex-overrides-" + Guid.NewGuid().ToString("N"));
        string codexHome = Path.Combine(root, "global-codex-home");
        string? previousHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        Environment.SetEnvironmentVariable("CODEX_HOME", codexHome);
        try
        {
            var config = new AiAgentConfig
            {
                AgentId = { Value = AiAgentSettingsPageViewModel.CustomAgentId },
                InstallScope = { Value = scope.ToString() },
                ProjectRoot = { Value = root },
                McpConfigFileName = { Value = "other-mcp.json" },
                McpServersPropertyName = { Value = "mcpServers" },
                InstallSkills = { Value = false },
                InstallSubagents = { Value = false },
                InstallMcp = { Value = true },
                StdioCommand = { Value = "beutl-mcp" },
            };
            using var viewModel = new AiAgentSettingsPageViewModel(config);
            viewModel.SelectedAgent.Value = Choice(viewModel, "codex");
            string expected = scope == AgentInstallScope.Global ? Path.Combine(codexHome, "config.toml")
                : Path.Combine(root, ".codex", "config.toml");
            // Check the destination before allowing the global install to write anything.
            Assert.That(viewModel.ResolvedMcpConfigPath.Value, Is.EqualTo(expected));

            await viewModel.InstallAsync();

            Assert.That(File.Exists(expected), Is.True, viewModel.Status.Value);
            TomlTable saved = TomlSerializer.Deserialize<TomlTable>(await File.ReadAllTextAsync(expected))!;
            Assert.That(saved.Keys, Is.EqualTo(new[] { "mcp_servers" }));
            Assert.That(((TomlTable)saved["mcp_servers"]).ContainsKey("beutl-agent"), Is.True);

            viewModel.SelectedAgent.Value = Choice(viewModel, AiAgentSettingsPageViewModel.CustomAgentId);
            Assert.That(viewModel.ResolvedMcpConfigPath.Value, Is.EqualTo(Path.Combine(root, "other-mcp.json")));
            Assert.That(config.McpConfigFileName.Value, Is.EqualTo("other-mcp.json"));
            Assert.That(config.McpServersPropertyName.Value, Is.EqualTo("mcpServers"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEX_HOME", previousHome);
        }
    }

    [AvaloniaTest]
    [NonParallelizable]
    public async Task Relative_codex_home_blocks_global_mcp_installation_but_not_project_scope()
    {
        string? previousHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        string relativeHome = "codex-relative-" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable("CODEX_HOME", relativeHome);
        try
        {
            var config = new AiAgentConfig
            {
                AgentId = { Value = "codex" },
                InstallScope = { Value = nameof(AgentInstallScope.Global) },
                ProjectRoot = { Value = Path.Combine(BeutlHomeIsolation.CurrentHome!, relativeHome) },
                InstallSkills = { Value = false },
                InstallSubagents = { Value = false },
                InstallMcp = { Value = true },
                StdioCommand = { Value = "beutl-mcp" },
            };
            using var viewModel = new AiAgentSettingsPageViewModel(config);
            Assert.Multiple(() =>
            {
                Assert.That(viewModel.CanInstallMcp.Value, Is.False);
                Assert.That(viewModel.ResolvedMcpConfigPath.Value, Does.Contain("CODEX_HOME"));
            });

            await viewModel.InstallAsync();

            Assert.That(viewModel.Status.Value, Does.Contain("CODEX_HOME"));
            Assert.That(viewModel.McpUnavailableMessage.Value, Is.EqualTo(viewModel.Status.Value));
            Assert.That(viewModel.InstalledFiles, Is.Empty);
            Assert.That(Directory.Exists(relativeHome), Is.False);

            var page = new AiAgentSettingsPage { DataContext = viewModel };
            var window = new Window { Content = page, Width = 800, Height = 1000 };
            try
            {
                window.Show();
                HeadlessTestHelpers.Render();
                var warning = page.GetVisualDescendants().OfType<FluentAvalonia.UI.Controls.FAInfoBar>()
                    .Single(bar => bar.Message == viewModel.McpUnavailableMessage.Value);
                warning.BringIntoView();
                HeadlessTestHelpers.Render();
                Assert.That(warning.IsOpen, Is.True);
            }
            finally
            {
                window.Close();
            }

            viewModel.SelectedScope.Value = viewModel.ScopeChoices.Single(s => s.Scope == AgentInstallScope.Project);
            Assert.That(viewModel.CanInstallMcp.Value, Is.True);
            Assert.That(viewModel.ResolvedMcpConfigPath.Value, Is.EqualTo(Path.Combine(config.ProjectRoot.Value, ".codex", "config.toml")));
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEX_HOME", previousHome);
        }
    }

    [AvaloniaTest]
    [NonParallelizable]
    [TestCase(true, false)]
    [TestCase(false, true)]
    public async Task Relative_codex_home_does_not_block_selected_assets(bool installSkills, bool installSubagents)
    {
        string temporaryDirectory = ".beutl-codex-review-test-" + Guid.NewGuid().ToString("N");
        string assetRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), temporaryDirectory);
        string? previousHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        Environment.SetEnvironmentVariable("CODEX_HOME", "relative-codex-home");
        try
        {
            var config = new AiAgentConfig
            {
                AgentId = { Value = "codex" },
                InstallScope = { Value = nameof(AgentInstallScope.Global) },
                SkillsDirectory = { Value = Path.Combine(temporaryDirectory, "skills") },
                SubagentsDirectory = { Value = Path.Combine(temporaryDirectory, "agents") },
                InstallSkills = { Value = installSkills },
                InstallSubagents = { Value = installSubagents },
                InstallMcp = { Value = true },
            };
            using var viewModel = new AiAgentSettingsPageViewModel(config);
            Assert.That(viewModel.CanInstallMcp.Value, Is.False);

            await viewModel.InstallAsync();

            Assert.That(viewModel.InstalledFiles, Is.Not.Empty, viewModel.Status.Value);
            Assert.That(Directory.EnumerateFiles(assetRoot, "*", SearchOption.AllDirectories), Is.Not.Empty);
            Assert.That(viewModel.InstalledFiles.Any(file => file.EndsWith("config.toml", StringComparison.Ordinal)), Is.False);
            Assert.That(viewModel.Status.Value, Does.StartWith(string.Format(SettingsStrings.AiAgents_InstallCompleted, viewModel.InstalledFiles.Count)));
            Assert.That(viewModel.Status.Value, Does.Contain(viewModel.McpUnavailableMessage.Value));
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEX_HOME", previousHome);
            if (Directory.Exists(assetRoot))
                Directory.Delete(assetRoot, recursive: true);
        }
    }

    [AvaloniaTest]
    [TestCase(AgentInstallScope.Global)]
    [TestCase(AgentInstallScope.Project)]
    public void Codex_mcp_is_available_in_both_scopes(AgentInstallScope scope)
    {
        var config = new AiAgentConfig { AgentId = { Value = "codex" }, InstallScope = { Value = scope.ToString() }, ProjectRoot = { Value = "/repo" } };
        using var viewModel = new AiAgentSettingsPageViewModel(config);

        string root = scope == AgentInstallScope.Project
            ? Path.Combine("/repo", ".codex")
            : Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } codexHome
                ? Path.GetFullPath(codexHome)
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        Assert.Multiple(() =>
        {
            Assert.That(viewModel.CanInstallMcpServer.Value, Is.True);
            Assert.That(viewModel.InstallMcp.Value, Is.True);
            Assert.That(viewModel.ResolvedMcpConfigPath.Value, Is.EqualTo(Path.Combine(root, "config.toml")));
        });
    }

    [AvaloniaTest]
    public void Cli_preview_shows_the_single_server_registration()
    {
        using var viewModel = new AiAgentSettingsPageViewModel(new AiAgentConfig());

        // Claude Code's user scope registers through its CLI: one entry, profile bound, no token.
        Assert.That(viewModel.ResolvedMcpConfigPath.Value, Does.Contain("beutl-agent").And.Contain("BEUTL_HOME=")
            .And.Not.Contain("beutl-live").And.Not.Contain("Bearer"));
        viewModel.InstallMcp.Value = false;
        Assert.That(viewModel.ResolvedMcpConfigPath.Value, Does.Not.Contain("mcp add"));
        viewModel.InstallMcp.Value = true;
        Assert.That(viewModel.ResolvedMcpConfigPath.Value, Does.Contain("mcp add")
            .And.Not.Contain(AgentToolkitOptionalGroups.EnvironmentVariable));

        // The server reads no settings, so the registration names the optional skills it is to serve.
        viewModel.EnableFilmCraftSkill.Value = true;
        Assert.That(viewModel.ResolvedMcpConfigPath.Value,
            Does.Contain($"{AgentToolkitOptionalGroups.EnvironmentVariable}={AgentToolkitOptionalGroups.FilmCraft}"));
    }

    [AvaloniaTest]
    public async Task Codex_settings_install_the_mcp_server_and_display_the_actual_config_path()
    {
        string root = Path.Combine(BeutlHomeIsolation.CurrentHome!, "codex-install-" + Guid.NewGuid().ToString("N"));
        var config = new AiAgentConfig
        {
            AgentId = { Value = "codex" },
            InstallScope = { Value = nameof(AgentInstallScope.Project) },
            ProjectRoot = { Value = root },
            McpConfigFileName = { Value = "legacy-mcp.json" },
            McpServersPropertyName = { Value = "mcpServers" },
            InstallSkills = { Value = false },
            InstallSubagents = { Value = false },
        };
        CultureInfo previousCulture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ja-JP");
        using var viewModel = new AiAgentSettingsPageViewModel(config);
        var page = new AiAgentSettingsPage { DataContext = viewModel };
        var window = new Window
        {
            Content = page,
            Width = 480,
            Height = 1000,
            RequestedThemeVariant = ThemeVariant.Dark,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            OptionsDisplayItem[] rows = page.GetVisualDescendants().OfType<OptionsDisplayItem>().ToArray();
            OptionsDisplayItem destinations = rows.Single(row => Equals(row.Header, SettingsStrings.AiAgents_Destinations));
            destinations.ContentTransition = null;
            destinations.IsExpanded = true;
            OptionsDisplayItem advanced = rows.Single(row => Equals(row.Header, SettingsStrings.AiAgents_Advanced));
            advanced.ContentTransition = null;
            advanced.IsExpanded = true;
            HeadlessTestHelpers.Render();

            OptionsDisplayItem[] overrides = page.GetVisualDescendants().OfType<OptionsDisplayItem>()
                .Where(row => row.ActionButton is TextBox
                              && (Equals(row.Header, SettingsStrings.AiAgents_McpConfigFileName)
                                  || Equals(row.Header, SettingsStrings.AiAgents_McpServersPropertyName)))
                .ToArray();
            Assert.That(overrides, Has.Length.EqualTo(2));
            Assert.That(overrides.All(row => !row.IsVisible), Is.True);

            // A single MCP row: the server decides per call between live and headless editing.
            OptionsDisplayItem mcpRow = rows.Single(row => Equals(row.Header, SettingsStrings.AiAgents_Mcp));
            var mcpToggle = (ToggleSwitch)mcpRow.ActionButton!;
            Assert.Multiple(() =>
            {
                Assert.That(mcpRow.IsEnabled, Is.True);
                Assert.That(mcpToggle.IsChecked, Is.True);
                Assert.That(rows.Any(row => Equals(row.Header, "Live MCP サーバー") || Equals(row.Header, "Stdio MCP サーバー")), Is.False);
            });

            Button uninstall = page.GetVisualDescendants().OfType<Button>()
                .Single(button => Equals(button.Content, ExtensionsStrings.Uninstall));
            Button install = page.GetVisualDescendants().OfType<Button>()
                .Single(button => Equals(button.Content, SettingsStrings.AiAgents_Install));
            Assert.That(install.IsEffectivelyVisible, Is.True);
            Assert.That(uninstall.IsVisible, Is.False);
            page.GetVisualDescendants().OfType<ScrollViewer>().First().ScrollToEnd();
            HeadlessTestHelpers.Render();
            HeadlessCapture.SaveIfRequested(page, nameof(AiAgentSettingsPageViewModelTests), "install-ja");

            await viewModel.InstallAsync();

            string path = viewModel.ResolvedMcpConfigPath.Value;
            Assert.That(path, Is.EqualTo(Path.Combine(root, ".codex", "config.toml")));
            Assert.That(File.Exists(path), Is.True, viewModel.Status.Value);
            string toml = await File.ReadAllTextAsync(path);
            var servers = (TomlTable)TomlSerializer.Deserialize<TomlTable>(toml)!["mcp_servers"];
            var server = (TomlTable)servers["beutl-agent"];
            Assert.Multiple(() =>
            {
                Assert.That(servers.Keys, Is.EqualTo(new[] { "beutl-agent" }));
                Assert.That(server["command"], Is.EqualTo(viewModel.McpCommand.Value));
                Assert.That(((TomlTable)server["env"])["BEUTL_HOME"], Is.EqualTo(BeutlEnvironment.GetHomeDirectoryPath()));
                Assert.That(((TomlTable)server["env"]).Keys, Is.EqualTo(new[] { "BEUTL_HOME" }));
                Assert.That(server.ContainsKey("url"), Is.False);
                Assert.That(toml, Does.Not.Contain("Bearer").And.Not.Contain("127.0.0.1"));
                Assert.That(viewModel.InstalledFiles, Has.Count.EqualTo(1));
                Assert.That(page.GetVisualDescendants().OfType<SelectableTextBlock>().Any(block => block.Text == path), Is.True);
            });

            HeadlessTestHelpers.Render();
            Assert.That(uninstall.IsEffectivelyVisible, Is.True);
            Assert.That(install.IsVisible, Is.False);
            uninstall.BringIntoView();
            HeadlessTestHelpers.Render();
            HeadlessCapture.SaveIfRequested(page, nameof(AiAgentSettingsPageViewModelTests), "uninstall-ja");

            await File.AppendAllTextAsync(path, "\n# keep this\n[mcp_servers.other]\ncommand = 'other'\n");
            viewModel.McpCommand.Value = "";
            uninstall.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            HeadlessTestHelpers.Render(4);
            var dialog = window.GetVisualDescendants().OfType<FAContentDialog>().Single();
            CheckBox choice = dialog.GetVisualDescendants().OfType<CheckBox>().Single();
            choice.IsChecked = false;
            Assert.That(dialog.IsPrimaryButtonEnabled, Is.False);
            choice.IsChecked = true;
            Assert.That(dialog.IsPrimaryButtonEnabled, Is.True);
            if (HeadlessCapture.IsRequested)
            {
                await Task.Delay(350);
                HeadlessTestHelpers.Render(4);
                HeadlessCapture.SaveIfRequested(page, nameof(AiAgentSettingsPageViewModelTests), "confirm-ja");
            }

            dialog.Hide(FAContentDialogResult.Primary);
            await HeadlessTestHelpers.WaitUntilAsync(() => !viewModel.IsInstalling.Value, TimeSpan.FromSeconds(5));
            HeadlessTestHelpers.Render();
            Assert.That(install.IsEffectivelyVisible, Is.True);
            Assert.That(uninstall.IsVisible, Is.False);
            Assert.That(File.ReadAllText(path), Does.Contain("# keep this").And.Contain("command = 'other'")
                .And.Not.Contain("beutl-agent"), viewModel.Status.Value);

            mcpRow.BringIntoView();
            HeadlessTestHelpers.Render();

            viewModel.SelectedAgent.Value = Choice(viewModel, AiAgentSettingsPageViewModel.CustomAgentId);
            HeadlessTestHelpers.Render();
            Assert.That(overrides.All(row => row.IsVisible), Is.True);
        }
        finally
        {
            window.Close();
            CultureInfo.CurrentUICulture = previousCulture;
        }
    }

    [AvaloniaTest]
    public void Agent_without_mcp_support_disables_mcp()
    {
        using var viewModel = new AiAgentSettingsPageViewModel(new AiAgentConfig());

        viewModel.SelectedAgent.Value = Choice(viewModel, "goose");

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.CanInstallMcp.Value, Is.False);
            Assert.That(viewModel.CanInstallMcpServer.Value, Is.False);
            Assert.That(viewModel.CanInstallSubagents.Value, Is.False);
            Assert.That(
                viewModel.ResolvedMcpConfigPath.Value,
                Is.EqualTo(Beutl.Language.SettingsStrings.AiAgents_NotSupported));
        });
    }

    [AvaloniaTest]
    public void Scope_change_switches_between_home_and_project_paths()
    {
        var config = new AiAgentConfig();
        using var viewModel = new AiAgentSettingsPageViewModel(config);
        viewModel.SelectedAgent.Value = Choice(viewModel, "codex");
        viewModel.ProjectRoot.Value = "/repo";

        viewModel.SelectedScope.Value = viewModel.ScopeChoices.Single(
            s => s.Scope == AgentInstallScope.Project);

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsProjectFolderVisible.Value, Is.True);
            Assert.That(
                viewModel.ResolvedSkillsPath.Value,
                Is.EqualTo(Path.Combine("/repo", ".agents", "skills")));
        });
    }

    [AvaloniaTest]
    public void Custom_agent_uses_manual_paths_and_hides_scope()
    {
        using var viewModel = new AiAgentSettingsPageViewModel(new AiAgentConfig());

        viewModel.SelectedAgent.Value = Choice(viewModel, AiAgentSettingsPageViewModel.CustomAgentId);
        viewModel.ProjectRoot.Value = "/anywhere";
        viewModel.SkillsDirectory.Value = "my-skills";

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsScopeSelectable.Value, Is.False);
            Assert.That(viewModel.IsProjectFolderVisible.Value, Is.True);
            Assert.That(viewModel.CanInstallSubagents.Value, Is.True);
            Assert.That(viewModel.CanInstallMcp.Value, Is.True);
            Assert.That(
                viewModel.ResolvedSkillsPath.Value,
                Is.EqualTo(Path.Combine("/anywhere", "my-skills")));
        });
    }

    private static Task<UninstallDestinations?> ConfirmAll(UninstallDestinations destinations)
        => Task.FromResult<UninstallDestinations?>(destinations);

    [AvaloniaTest]
    public async Task Uninstall_only_removes_selected_recorded_files_and_preserves_edits()
    {
        File.Delete(AgentToolkitInstallManifestStore.GetDefaultPath());
        string root = Path.Combine(BeutlHomeIsolation.CurrentHome!, Guid.NewGuid().ToString("N"));
        using var vm = new AiAgentSettingsPageViewModel(new AiAgentConfig());
        vm.SelectedAgent.Value = Choice(vm, AiAgentSettingsPageViewModel.CustomAgentId);
        vm.ProjectRoot.Value = root;
        vm.McpCommand.Value = "beutl-mcp";
        vm.McpServersPropertyName.Value = "amp.mcpServers";
        await vm.InstallAsync();

        string path = AgentToolkitInstallManifestStore.GetDefaultPath();
        var manifest = AgentToolkitInstallManifestStore.Load(path)!;
        string skills = FilePathComparison.ResolveCanonicalPath(vm.ResolvedSkillsPath.Value);
        string edited = manifest.Files.First(f => f.Path.StartsWith(skills, StringComparison.Ordinal)).Path;
        File.AppendAllText(edited, "user edit");
        string custom = Path.Combine(skills, "custom.md");
        File.WriteAllText(custom, "mine");
        string config = vm.ResolvedMcpConfigPath.Value;
        File.WriteAllText(config, """{"amp":{"mcpServers":{"beutl-agent":{},"beutl-live":{},"other":{}}}}""");

        await vm.UninstallAsync(_ => Task.FromResult<UninstallDestinations?>(null));
        Assert.That(manifest.Files.All(f => File.Exists(f.Path)), Is.True);
        vm.McpServersPropertyName.Value = "changed";
        await vm.UninstallAsync(d => ConfirmAll(d with { Skills = null, Subagents = null }));
        Assert.That(manifest.Files.All(f => File.Exists(f.Path)), Is.True);
        Assert.That(JsonNode.Parse(File.ReadAllText(config))!["amp"]!["mcpServers"]!.AsObject().Select(p => p.Key),
            Is.EqualTo(new[] { "other" }), vm.Status.Value);

        Assert.That(vm.IsInstalled.Value, Is.True);
        vm.ProjectRoot.Value = Path.Combine(root, "other");
        Assert.That(vm.IsInstalled.Value, Is.False);
        await vm.UninstallAsync(ConfirmAll);
        Assert.That(vm.Status.Value, Is.EqualTo(SettingsStrings.AiAgents_NothingInstalled));
        vm.ProjectRoot.Value = root;
        Assert.That(vm.IsInstalled.Value, Is.True);
        await vm.UninstallAsync(ConfirmAll);
        Assert.That(File.ReadAllText(edited), Does.EndWith("user edit"));
        Assert.That(File.ReadAllText(custom), Is.EqualTo("mine"));
        Assert.That(manifest.Files.Where(f => File.Exists(f.Path)).Select(f => f.Path), Is.EqualTo(new[] { edited }));
        Assert.That(vm.IsInstalled.Value, Is.False);
        Assert.That(vm.InstalledFiles, Does.Contain(edited));
        Assert.That(File.Exists(path), Is.False);
    }

    private static AiAgentSettingsPageViewModel SkillsOnly()
    {
        var vm = new AiAgentSettingsPageViewModel(new AiAgentConfig());
        vm.SelectedAgent.Value = Choice(vm, AiAgentSettingsPageViewModel.CustomAgentId);
        vm.ProjectRoot.Value = Path.Combine(BeutlHomeIsolation.CurrentHome!, Guid.NewGuid().ToString("N"));
        vm.InstallSubagents.Value = vm.InstallMcp.Value = false;
        return vm;
    }

    [AvaloniaTest]
    public async Task Uninstall_recognizes_a_directory_alias_but_not_a_retargeted_link()
    {
        using var vm = SkillsOnly();
        await vm.InstallAsync();
        string alias = Path.Combine(vm.ProjectRoot.Value, "shared");
        try
        {
            Directory.CreateSymbolicLink(alias, vm.ResolvedSkillsPath.Value);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Ignore("Symlink creation is unavailable.");
        }

        vm.SkillsDirectory.Value = "shared";
        Assert.That(vm.IsInstalled.Value, Is.True);
        await vm.UninstallAsync(ConfirmAll);
        Assert.That(vm.IsInstalled.Value, Is.False);
        await vm.InstallAsync();
        string original = Directory.EnumerateFiles(vm.ResolvedSkillsPath.Value, "SKILL.md", SearchOption.AllDirectories).First();
        string outside = Path.Combine(BeutlHomeIsolation.CurrentHome!, Guid.NewGuid().ToString("N"));
        string copy = Path.Combine(outside, Path.GetRelativePath(alias, original));
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        File.Copy(original, copy);
        Directory.Delete(alias);
        Directory.CreateSymbolicLink(alias, outside);
        await vm.UninstallAsync(ConfirmAll);
        Assert.That(File.Exists(copy), Is.True);
    }

    [AvaloniaTest]
    public async Task Uninstall_retries_files_in_a_directory_that_denied_access()
    {
        if (OperatingSystem.IsWindows())
            Assert.Ignore("Requires Unix directory permissions.");

        string path = AgentToolkitInstallManifestStore.GetDefaultPath();
        using var vm = SkillsOnly();
        await vm.InstallAsync();
        string file = Directory.EnumerateFiles(vm.ResolvedSkillsPath.Value, "SKILL.md", SearchOption.AllDirectories).First();
        string directory = Path.GetDirectoryName(file)!;
        UnixFileMode mode = File.GetUnixFileMode(directory);
        try
        {
            File.SetUnixFileMode(directory, UnixFileMode.None);
            if (File.Exists(file))
                Assert.Ignore("This process can bypass directory permissions.");

            await vm.UninstallAsync(ConfirmAll);
            Assert.That(vm.InstalledFiles, Is.Not.Empty, vm.Status.Value);
            Assert.That(vm.IsInstalled.Value, Is.True);
            using var other = SkillsOnly();
            await other.InstallAsync();
            Assert.That(AgentToolkitInstallManifestStore.Load(path)!.Files.Select(f => f.Path),
                Does.Contain(vm.InstalledFiles.First()));
        }
        finally
        {
            File.SetUnixFileMode(directory, mode);
        }

        Assert.That(File.Exists(file), Is.True);
        await vm.UninstallAsync(ConfirmAll);
        Assert.That(File.Exists(file), Is.False, vm.Status.Value);
    }

    [AvaloniaTest]
    public async Task Uninstall_preserves_an_install_completed_during_confirmation()
    {
        using var first = SkillsOnly();
        using var second = SkillsOnly();
        await first.InstallAsync();
        await first.UninstallAsync(async destinations =>
        {
            await second.InstallAsync();
            return destinations;
        });

        Assert.That(first.IsInstalled.Value, Is.False);
        first.ProjectRoot.Value = second.ProjectRoot.Value;
        Assert.That(first.IsInstalled.Value, Is.True);
    }

    [AvaloniaTest]
    [TestCase("skills", "skills/agents", true, null)]
    [TestCase("agents/skills", "agents", false, null)]
    [TestCase("shared", "shared", true, "toml")]
    [TestCase("skills", "skills/agents", true, "md")]
    public async Task Overlapping_destinations_preserve_the_unchecked_component(
        string skills, string agents, bool removeSkills, string? legacyExtension)
    {
        string path = AgentToolkitInstallManifestStore.GetDefaultPath();
        File.Delete(path);
        using var vm = new AiAgentSettingsPageViewModel(new AiAgentConfig());
        vm.SelectedAgent.Value = Choice(vm, AiAgentSettingsPageViewModel.CustomAgentId);
        vm.ProjectRoot.Value = Path.Combine(BeutlHomeIsolation.CurrentHome!, Guid.NewGuid().ToString("N"));
        vm.SkillsDirectory.Value = skills;
        vm.SubagentsDirectory.Value = agents;
        vm.InstallMcp.Value = false;
        await vm.InstallAsync();

        var manifest = AgentToolkitInstallManifestStore.Load(path)!;
        if (legacyExtension is not null)
        {
            string directory = Path.GetDirectoryName(manifest.Files.First(f => f.Kind == AgentToolkitAssetKind.Subagent).Path)!;
            string retired = Path.Combine(directory, $"beutl-agent-quality-reviewer.{legacyExtension}");
            File.WriteAllText(retired, "legacy");
            var record = new InstalledFileRecord(retired, AgentToolkitInstallManifestStore.ComputeContentHash("legacy"))
            {
                Kind = AgentToolkitAssetKind.Subagent,
            };
            manifest = manifest with { Files = [.. manifest.Files, record] };
        }

        var keep = removeSkills ? AgentToolkitAssetKind.Subagent : AgentToolkitAssetKind.Skill;
        string[] expected = manifest.Files.Where(f => f.Kind == keep).Select(f => f.Path).ToArray();
        Assert.That(expected, Is.Not.Empty);
        if (legacyExtension is not null)
            AgentToolkitInstallManifestStore.Save(path, manifest with
            {
                Files = manifest.Files.Select(f => f with { Kind = null }).ToArray(),
            });

        vm.InstallSkills.Value = removeSkills;
        vm.InstallSubagents.Value = !removeSkills;
        await vm.InstallAsync();
        Assert.That(manifest.Files.All(f => File.Exists(f.Path)), Is.True, vm.Status.Value);
        await vm.UninstallAsync(d => ConfirmAll(removeSkills ? d with { Subagents = null } : d with { Skills = null }));
        Assert.That(manifest.Files.Select(f => f.Path).Where(File.Exists), Is.EquivalentTo(expected), vm.Status.Value);
        Assert.That(AgentToolkitInstallManifestStore.Load(path)!.Files.Select(f => f.Path), Is.EquivalentTo(expected));
        UninstallDestinations? offered = null;
        await vm.UninstallAsync(d =>
        {
            offered = d;
            return ConfirmAll(d);
        });
        Assert.That(offered, Is.Not.Null);
        Assert.That(offered!.Skills is null, Is.EqualTo(removeSkills));
        Assert.That(offered.Subagents is null, Is.EqualTo(!removeSkills));
        Assert.That(expected.Any(File.Exists), Is.False);
        Assert.That(vm.IsInstalled.Value, Is.False);
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task Invalid_unused_destinations_do_not_hide_uninstall(bool mcpOnly)
    {
        using var vm = new AiAgentSettingsPageViewModel(new AiAgentConfig());
        vm.SelectedAgent.Value = Choice(vm, AiAgentSettingsPageViewModel.CustomAgentId);
        vm.ProjectRoot.Value = Path.Combine(BeutlHomeIsolation.CurrentHome!, Guid.NewGuid().ToString("N"));
        vm.InstallSkills.Value = !mcpOnly;
        vm.InstallSubagents.Value = false;
        vm.InstallMcp.Value = mcpOnly;
        vm.McpCommand.Value = "beutl-mcp";
        vm.SkillsDirectory.Value = mcpOnly ? "../unused" : "skills";
        vm.SubagentsDirectory.Value = "../unused";
        vm.McpConfigFileName.Value = mcpOnly ? "config.json" : "../unused";
        await vm.InstallAsync();
        Assert.That(vm.IsInstalled.Value, Is.True, vm.Status.Value);
        await vm.UninstallAsync(ConfirmAll);
        Assert.That(vm.IsInstalled.Value, Is.False, vm.Status.Value);
    }

    [AvaloniaTest]
    public async Task Legacy_json_registration_survives_a_changed_property_until_removed()
    {
        string path = AgentToolkitInstallManifestStore.GetDefaultPath();
        string root = FilePathComparison.ResolveCanonicalPath(
            Directory.CreateDirectory(Path.Combine(BeutlHomeIsolation.CurrentHome!, Guid.NewGuid().ToString("N"))).FullName);
        string config = Path.Combine(root, ".mcp.json");
        const string original = """{"amp":{"mcpServers":{"beutl-agent":{},"other":{}}}}""";
        File.WriteAllText(config, original);
        AgentToolkitInstallManifestStore.Save(path, new AgentToolkitInstallManifest(
            "old", [], 1, [new InstalledMcpTarget(config, true, 1)]));
        using var vm = new AiAgentSettingsPageViewModel(new AiAgentConfig());
        vm.SelectedAgent.Value = Choice(vm, AiAgentSettingsPageViewModel.CustomAgentId);
        vm.ProjectRoot.Value = root;
        await vm.UninstallAsync(ConfirmAll);
        Assert.That(File.ReadAllText(config), Is.EqualTo(original));
        Assert.That(vm.IsInstalled.Value, Is.True);
        Assert.That(vm.Status.Value, Does.Contain(config));

        vm.McpServersPropertyName.Value = "amp.mcpServers";
        await vm.UninstallAsync(ConfirmAll);
        Assert.That(File.ReadAllText(config), Does.Contain("other").And.Not.Contain("beutl-agent"));
        Assert.That(vm.IsInstalled.Value, Is.False);
    }

    [AvaloniaTest]
    public async Task Cli_removal_retries_legacy_failure_when_the_current_entry_is_already_gone()
    {
        string path = AgentToolkitInstallManifestStore.GetDefaultPath();
        AgentToolkitInstallManifestStore.Save(path, new AgentToolkitInstallManifest(
            "old", [], 1, [new InstalledMcpTarget("Claude Code (Global)", false, 1)]));
        var calls = new List<string>();
        using var vm = new AiAgentSettingsPageViewModel(new AiAgentConfig())
        {
            RunMcpCli = command =>
            {
                calls.Add(command.Arguments.Last());
                return Task.FromResult(calls.Count switch
                {
                    2 => new McpCliResult(false, 1, "access denied"),
                    3 => new McpCliResult(false, 1, "No MCP server named \"beutl-agent\" in user scope"),
                    _ => new McpCliResult(true, 0, ""),
                });
            },
        };

        await vm.UninstallAsync(ConfirmAll);
        Assert.That(vm.Status.Value, Does.Contain("access denied"));
        Assert.That(vm.IsInstalled.Value, Is.True);
        await vm.UninstallAsync(ConfirmAll);
        Assert.That(calls, Is.EqualTo(new[] { "beutl-agent", "beutl-live", "beutl-agent", "beutl-live" }));
        Assert.That(vm.IsInstalled.Value, Is.False);
    }

    [AvaloniaTest]
    public async Task Uninstall_keeps_commented_json_and_retries_after_manual_removal()
    {
        File.Delete(AgentToolkitInstallManifestStore.GetDefaultPath());
        using var vm = new AiAgentSettingsPageViewModel(new AiAgentConfig());
        vm.SelectedAgent.Value = Choice(vm, AiAgentSettingsPageViewModel.CustomAgentId);
        vm.ProjectRoot.Value = Path.Combine(BeutlHomeIsolation.CurrentHome!, Guid.NewGuid().ToString("N"));
        vm.InstallSkills.Value = vm.InstallSubagents.Value = false;
        vm.McpCommand.Value = "beutl-mcp";
        await vm.InstallAsync();
        string config = vm.ResolvedMcpConfigPath.Value;
        string original = "// keep\n" + File.ReadAllText(config);
        File.WriteAllText(config, original);
        await vm.UninstallAsync(ConfirmAll);
        Assert.That(File.ReadAllText(config), Is.EqualTo(original));
        Assert.That(vm.Status.Value, Does.Contain(FilePathComparison.ResolveCanonicalPath(config)));
        File.WriteAllText(config, "// keep\n{}");
        await vm.UninstallAsync(ConfirmAll);
        Assert.That(File.Exists(AgentToolkitInstallManifestStore.GetDefaultPath()), Is.False);
    }

    [AvaloniaTest]
    public async Task Install_writes_a_manifest_and_prunes_stale_unmodified_files()
    {
        string root = Path.Combine(BeutlHomeIsolation.CurrentHome!, "agent-install-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var config = new AiAgentConfig();
        using var viewModel = new AiAgentSettingsPageViewModel(config);
        viewModel.SelectedAgent.Value = Choice(viewModel, AiAgentSettingsPageViewModel.CustomAgentId);
        viewModel.ProjectRoot.Value = root;
        viewModel.InstallMcp.Value = false;

        await viewModel.InstallAsync();

        string manifestPath = AgentToolkitInstallManifestStore.GetDefaultPath();
        AgentToolkitInstallManifest? manifest = AgentToolkitInstallManifestStore.Load(manifestPath);
        Assert.That(manifest, Is.Not.Null, viewModel.Status.Value);
        Assert.That(manifest!.Files, Is.Not.Empty);
        Assert.That(manifest.McpLayout, Is.EqualTo(AgentToolkitInstallManifest.CurrentMcpLayout));

        // Simulate a skill the previous app version installed but the new
        // bundle no longer ships: unmodified → pruned on reinstall.
        string stalePath = Path.Combine(root, "skills", "beutl-agent-legacy", "SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(stalePath)!);
        File.WriteAllText(stalePath, "legacy");
        string editedPath = Path.Combine(root, "skills", "beutl-agent-edited", "SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(editedPath)!);
        File.WriteAllText(editedPath, "user edits");
        AgentToolkitInstallManifestStore.Save(manifestPath, manifest with
        {
            Files =
            [
                .. manifest.Files,
                new InstalledFileRecord(stalePath, AgentToolkitInstallManifestStore.ComputeContentHash("legacy")),
                new InstalledFileRecord(editedPath, AgentToolkitInstallManifestStore.ComputeContentHash("shipped")),
            ],
        });

        await viewModel.InstallAsync();

        AgentToolkitInstallManifest? updated = AgentToolkitInstallManifestStore.Load(manifestPath);
        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(stalePath), Is.False);
            Assert.That(File.Exists(editedPath), Is.True);
            Assert.That(viewModel.InstalledFiles, Does.Contain("removed: " + stalePath));
            Assert.That(updated!.Files.Select(f => f.Path), Does.Not.Contain(stalePath));
        });
    }

    // Off by default. While the setting is on, an install writes the film-craft skill and has the MCP entry name it; once
    // it is off again, the next install removes the unedited copy, as it removes any file the bundle no longer ships.
    [AvaloniaTest]
    public async Task Install_writes_the_film_craft_skill_only_while_its_setting_is_on()
    {
        string root = Path.Combine(BeutlHomeIsolation.CurrentHome!, "agent-film-craft-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var config = new AiAgentConfig();
        using var viewModel = new AiAgentSettingsPageViewModel(config);
        viewModel.SelectedAgent.Value = Choice(viewModel, AiAgentSettingsPageViewModel.CustomAgentId);
        viewModel.ProjectRoot.Value = root;
        viewModel.McpCommand.Value = "beutl-mcp";
        viewModel.InstallSubagents.Value = false;
        string skill = Path.Combine(root, "skills", "beutl-agent-film-craft");
        string mcpConfig = Path.Combine(root, ".mcp.json");

        JsonObject McpEnvironment() => JsonNode.Parse(File.ReadAllText(mcpConfig))!
            ["mcpServers"]!["beutl-agent"]!["env"]!.AsObject();

        // The startup check finds the bundle of what was installed current, the film-craft skill in it or not.
        bool UpdateAvailable() => AgentToolkitInstallManifestStore.IsUpdateAvailable(
            AgentToolkitInstallManifestStore.Load(AgentToolkitInstallManifestStore.GetDefaultPath()),
            BundledAgentToolkitAssets.Load());

        await viewModel.InstallAsync();
        bool installedByDefault = Directory.Exists(skill);
        bool namedByDefault = McpEnvironment().ContainsKey(AgentToolkitOptionalGroups.EnvironmentVariable);
        bool updateByDefault = UpdateAvailable();

        viewModel.EnableFilmCraftSkill.Value = true;
        await viewModel.InstallAsync();
        bool installedWhileOn = File.Exists(Path.Combine(skill, "SKILL.md"))
                                && File.Exists(Path.Combine(skill, "references", "types", "launch.md"));
        string? namedWhileOn = McpEnvironment()[AgentToolkitOptionalGroups.EnvironmentVariable]?.GetValue<string>();
        IReadOnlyList<string>? recordedWhileOn =
            AgentToolkitInstallManifestStore.Load(AgentToolkitInstallManifestStore.GetDefaultPath())!.OptionalGroups;
        bool updateWhileOn = UpdateAvailable();

        viewModel.EnableFilmCraftSkill.Value = false;
        await viewModel.InstallAsync();

        Assert.Multiple(() =>
        {
            Assert.That(installedByDefault, Is.False);
            Assert.That(namedByDefault, Is.False);
            Assert.That(updateByDefault, Is.False);
            Assert.That(installedWhileOn, Is.True, viewModel.Status.Value);
            Assert.That(namedWhileOn, Is.EqualTo(AgentToolkitOptionalGroups.FilmCraft));
            Assert.That(recordedWhileOn, Is.EqualTo(new[] { AgentToolkitOptionalGroups.FilmCraft }));
            Assert.That(updateWhileOn, Is.False);
            Assert.That(UpdateAvailable(), Is.False);
            Assert.That(config.EnableFilmCraftSkill.Value, Is.False);
            Assert.That(Directory.Exists(skill), Is.False);
            // The installer records the canonical path, which on macOS starts /private/var where the root starts /var.
            Assert.That(viewModel.InstalledFiles.Where(file => file.StartsWith("removed: ", StringComparison.Ordinal)),
                Has.Some.EndsWith(Path.Combine("skills", "beutl-agent-film-craft", "SKILL.md")));
            Assert.That(McpEnvironment().ContainsKey(AgentToolkitOptionalGroups.EnvironmentVariable), Is.False);
            Assert.That(File.Exists(Path.Combine(root, "skills", "beutl-agent-timeline-from-shotlist", "SKILL.md")), Is.True);
        });
    }

    // Writing the configuration back would drop the user's comments, so the page shows the entry to add.
    [AvaloniaTest]
    public async Task Install_shows_the_entry_to_add_when_the_mcp_config_has_comments()
    {
        string root = Path.Combine(BeutlHomeIsolation.CurrentHome!, "agent-comments-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string configPath = Path.Combine(root, ".mcp.json");
        const string original = "{\n  // keep me\n  \"mcpServers\": {}\n}\n";
        File.WriteAllText(configPath, original);
        using var viewModel = new AiAgentSettingsPageViewModel(new AiAgentConfig());
        viewModel.SelectedAgent.Value = Choice(viewModel, AiAgentSettingsPageViewModel.CustomAgentId);
        viewModel.ProjectRoot.Value = root;
        viewModel.McpCommand.Value = "beutl-mcp";
        viewModel.InstallSkills.Value = false;
        viewModel.InstallSubagents.Value = false;

        await viewModel.InstallAsync();

        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(configPath), Is.EqualTo(original));
            Assert.That(viewModel.ManualMcpSnippet.Value, Does.Contain("\"beutl-agent\"").And.Contain("beutl-mcp"));
            Assert.That(viewModel.Status.Value, Does.Contain(configPath));
            Assert.That(viewModel.InstalledFiles, Is.Empty);
        });

        var page = new AiAgentSettingsPage { DataContext = viewModel };
        var window = new Window
        {
            Content = page,
            Width = 800,
            Height = 900,
            RequestedThemeVariant = ThemeVariant.Dark,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            TextBox snippet = page.GetVisualDescendants().OfType<TextBox>()
                .Single(box => box.Text == viewModel.ManualMcpSnippet.Value);
            snippet.BringIntoView();
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(snippet.IsEffectivelyVisible, Is.True);
                Assert.That(snippet.IsReadOnly, Is.True);
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Reinstall_backs_up_an_edited_skill_and_lists_the_backup()
    {
        string root = Path.Combine(BeutlHomeIsolation.CurrentHome!, "agent-backup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var viewModel = new AiAgentSettingsPageViewModel(new AiAgentConfig());
        viewModel.SelectedAgent.Value = Choice(viewModel, AiAgentSettingsPageViewModel.CustomAgentId);
        viewModel.ProjectRoot.Value = root;
        viewModel.InstallMcp.Value = false;
        viewModel.InstallSubagents.Value = false;
        await viewModel.InstallAsync();
        string skillPath = Path.Combine(root, "skills", "beutl-agent-source-grounding", "SKILL.md");
        string bundled = File.ReadAllText(skillPath);
        File.WriteAllText(skillPath, "my notes");

        await viewModel.InstallAsync();

        string backup = viewModel.InstalledFiles.Single(file => file.StartsWith("backed up: ", StringComparison.Ordinal))
            ["backed up: ".Length..];
        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(backup), Is.EqualTo("my notes"));
            Assert.That(File.ReadAllText(skillPath), Is.EqualTo(bundled));
            Assert.That(viewModel.Status.Value, Does.Contain(string.Format(SettingsStrings.AiAgents_EditedFilesBackedUp, 1)));
        });
    }

    [AvaloniaTest]
    public async Task Manifest_keeps_the_old_mcp_layout_until_the_mcp_entry_is_replaced()
    {
        string root = Path.Combine(BeutlHomeIsolation.CurrentHome!, "agent-migrate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string manifestPath = AgentToolkitInstallManifestStore.GetDefaultPath();
        // Written by a version that installed the separate beutl-live entry: no layout recorded.
        AgentToolkitInstallManifestStore.Save(manifestPath, new AgentToolkitInstallManifest("stale", []));
        using var viewModel = new AiAgentSettingsPageViewModel(new AiAgentConfig());
        viewModel.SelectedAgent.Value = Choice(viewModel, AiAgentSettingsPageViewModel.CustomAgentId);
        viewModel.ProjectRoot.Value = root;
        viewModel.McpCommand.Value = "";

        // MCP is wanted but there is no launcher to write, so the agent config still has the old entries.
        await viewModel.InstallAsync();
        AgentToolkitInstallManifest? withoutLauncher = AgentToolkitInstallManifestStore.Load(manifestPath);

        viewModel.McpCommand.Value = "beutl-mcp";
        await viewModel.InstallAsync();
        AgentToolkitInstallManifest? replaced = AgentToolkitInstallManifestStore.Load(manifestPath);

        Assert.Multiple(() =>
        {
            Assert.That(withoutLauncher!.McpLayout, Is.EqualTo(0), viewModel.Status.Value);
            Assert.That(File.Exists(Path.Combine(root, ".mcp.json")), Is.True, viewModel.Status.Value);
            Assert.That(replaced!.McpLayout, Is.EqualTo(AgentToolkitInstallManifest.CurrentMcpLayout));
        });
    }

    [AvaloniaTest]
    public async Task The_mcp_layout_waits_for_every_target_the_manifest_knows_of()
    {
        // Canonical, as the installer records a path.
        string root = FilePathComparison.ResolveCanonicalPath(
            Directory.CreateDirectory(Path.Combine(BeutlHomeIsolation.CurrentHome!, "agent-targets-" + Guid.NewGuid().ToString("N"))).FullName);
        string otherRoot = Directory.CreateDirectory(Path.Combine(root, "other")).FullName;
        string selected = Path.Combine(root, ".mcp.json");
        string other = Path.Combine(otherRoot, ".mcp.json");
        File.WriteAllText(other, "{}");
        string manifestPath = AgentToolkitInstallManifestStore.GetDefaultPath();
        // An install from an earlier layout, into a target this reinstall does not select.
        AgentToolkitInstallManifestStore.Save(manifestPath, new AgentToolkitInstallManifest(
            "stale", [], 0, [new InstalledMcpTarget(other, IsConfigFile: true, 0)]));
        using var viewModel = new AiAgentSettingsPageViewModel(new AiAgentConfig());
        viewModel.SelectedAgent.Value = Choice(viewModel, AiAgentSettingsPageViewModel.CustomAgentId);
        viewModel.ProjectRoot.Value = root;
        viewModel.McpCommand.Value = "beutl-mcp";

        await viewModel.InstallAsync();
        AgentToolkitInstallManifest first = AgentToolkitInstallManifestStore.Load(manifestPath)!;
        string firstStatus = viewModel.Status.Value;
        string firstNotice = AiAgentSettingsPageViewModel.BuildUpdateNotice(first).Content;

        viewModel.ProjectRoot.Value = otherRoot;
        await viewModel.InstallAsync();
        AgentToolkitInstallManifest second = AgentToolkitInstallManifestStore.Load(manifestPath)!;

        Assert.Multiple(() =>
        {
            Assert.That(first.McpLayout, Is.EqualTo(0), "The other target still holds its old entry.");
            Assert.That(first.McpTargets, Is.EquivalentTo(new[]
            {
                new InstalledMcpTarget(selected, IsConfigFile: true, AgentToolkitInstallManifest.CurrentMcpLayout)
                {
                    ServersPropertyName = "mcpServers",
                    ConfigFormat = McpConfigFormat.Json,
                },
                new InstalledMcpTarget(other, IsConfigFile: true, 0),
            }));
            Assert.That(AgentToolkitInstallManifestStore.IsMcpLayoutOutdated(first), Is.True);
            Assert.That(firstStatus, Does.Contain(other), "The reinstall says which target it did not reach.");
            Assert.That(firstNotice, Does.Contain(other), "So does the notice at the next start.");
            Assert.That(firstNotice, Does.Not.Contain(selected));
            Assert.That(second.McpLayout, Is.EqualTo(AgentToolkitInstallManifest.CurrentMcpLayout));
            Assert.That(second.McpTargets!.Select(target => target.Layout),
                Is.All.EqualTo(AgentToolkitInstallManifest.CurrentMcpLayout));
            Assert.That(viewModel.Status.Value, Does.Not.Contain(other));
            Assert.That(AiAgentSettingsPageViewModel.BuildUpdateNotice(second).Content, Does.Not.Contain(other));
        });
    }

    [AvaloniaTest]
    public async Task A_target_whose_configuration_is_gone_does_not_hold_the_layout_back()
    {
        string root = FilePathComparison.ResolveCanonicalPath(
            Directory.CreateDirectory(Path.Combine(BeutlHomeIsolation.CurrentHome!, "agent-gone-" + Guid.NewGuid().ToString("N"))).FullName);
        string manifestPath = AgentToolkitInstallManifestStore.GetDefaultPath();
        string gone = Path.Combine(root, "gone", ".mcp.json");
        AgentToolkitInstallManifestStore.Save(manifestPath, new AgentToolkitInstallManifest(
            "stale", [], 0, [new InstalledMcpTarget(gone, IsConfigFile: true, 0)]));
        using var viewModel = new AiAgentSettingsPageViewModel(new AiAgentConfig());
        viewModel.SelectedAgent.Value = Choice(viewModel, AiAgentSettingsPageViewModel.CustomAgentId);
        viewModel.ProjectRoot.Value = root;
        viewModel.McpCommand.Value = "beutl-mcp";

        await viewModel.InstallAsync();
        AgentToolkitInstallManifest manifest = AgentToolkitInstallManifestStore.Load(manifestPath)!;

        Assert.Multiple(() =>
        {
            Assert.That(manifest.McpLayout, Is.EqualTo(AgentToolkitInstallManifest.CurrentMcpLayout));
            Assert.That(manifest.McpTargets!.Select(target => target.Location), Is.EqualTo(new[] { Path.Combine(root, ".mcp.json") }));
            Assert.That(viewModel.Status.Value, Does.Not.Contain(gone));
        });
    }

    [AvaloniaTest]
    public async Task A_reinstall_without_mcp_keeps_the_targets_and_their_layout()
    {
        string root = Path.Combine(BeutlHomeIsolation.CurrentHome!, "agent-no-mcp-keep-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string manifestPath = AgentToolkitInstallManifestStore.GetDefaultPath();
        var recorded = new InstalledMcpTarget("Claude Code (Global)", IsConfigFile: false, 0);
        AgentToolkitInstallManifestStore.Save(manifestPath, new AgentToolkitInstallManifest("stale", [], 0, [recorded]));
        using var viewModel = new AiAgentSettingsPageViewModel(new AiAgentConfig());
        viewModel.SelectedAgent.Value = Choice(viewModel, AiAgentSettingsPageViewModel.CustomAgentId);
        viewModel.ProjectRoot.Value = root;
        viewModel.InstallMcp.Value = false;

        await viewModel.InstallAsync();
        AgentToolkitInstallManifest manifest = AgentToolkitInstallManifestStore.Load(manifestPath)!;

        Assert.Multiple(() =>
        {
            Assert.That(manifest.McpLayout, Is.EqualTo(0));
            Assert.That(manifest.McpTargets, Is.EqualTo(new[] { recorded }));
            Assert.That(viewModel.Status.Value, Does.Contain(recorded.Location));
        });
    }

    [AvaloniaTest]
    public async Task Manifest_settles_the_mcp_layout_for_an_agent_that_cannot_take_an_mcp_entry()
    {
        string root = Path.Combine(BeutlHomeIsolation.CurrentHome!, "agent-no-mcp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string manifestPath = AgentToolkitInstallManifestStore.GetDefaultPath();
        AgentToolkitInstallManifestStore.Save(manifestPath, new AgentToolkitInstallManifest("stale", []));
        var config = new AiAgentConfig
        {
            AgentId = { Value = "cline" },
            InstallScope = { Value = nameof(AgentInstallScope.Project) },
            ProjectRoot = { Value = root },
            InstallSubagents = { Value = false },
        };
        using var viewModel = new AiAgentSettingsPageViewModel(config);
        Assert.That(viewModel.CanInstallMcp.Value, Is.False);

        // Nothing to migrate for an agent without an MCP registry, so the notice must not persist.
        await viewModel.InstallAsync();

        Assert.That(AgentToolkitInstallManifestStore.Load(manifestPath)!.McpLayout,
            Is.EqualTo(AgentToolkitInstallManifest.CurrentMcpLayout), viewModel.Status.Value);
    }

    [AvaloniaTest]
    public void Edits_write_through_to_config_and_restore_in_a_new_view_model()
    {
        var config = new AiAgentConfig();
        using (var viewModel = new AiAgentSettingsPageViewModel(config))
        {
            viewModel.SelectedAgent.Value = Choice(viewModel, "cursor");
            viewModel.SelectedScope.Value = viewModel.ScopeChoices.Single(
                s => s.Scope == AgentInstallScope.Project);
            viewModel.ProjectRoot.Value = "/repo";
            viewModel.InstallMcp.Value = false;
            viewModel.McpConfigFileName.Value = "custom-mcp.json";
            viewModel.FollowLiveMcpEdits.Value = true;
            viewModel.EnableFilmCraftSkill.Value = true;
        }

        Assert.Multiple(() =>
        {
            Assert.That(config.AgentId.Value, Is.EqualTo("cursor"));
            Assert.That(config.InstallScope.Value, Is.EqualTo(nameof(AgentInstallScope.Project)));
            Assert.That(config.ProjectRoot.Value, Is.EqualTo("/repo"));
            Assert.That(config.InstallMcp.Value, Is.False);
            Assert.That(config.McpConfigFileName.Value, Is.EqualTo("custom-mcp.json"));
            Assert.That(config.FollowLiveMcpEdits.Value, Is.True);
            Assert.That(config.EnableFilmCraftSkill.Value, Is.True);
        });

        using var restored = new AiAgentSettingsPageViewModel(config);
        Assert.Multiple(() =>
        {
            Assert.That(restored.SelectedAgent.Value.Id, Is.EqualTo("cursor"));
            Assert.That(restored.SelectedScope.Value.Scope, Is.EqualTo(AgentInstallScope.Project));
            Assert.That(restored.ProjectRoot.Value, Is.EqualTo("/repo"));
            Assert.That(restored.InstallMcp.Value, Is.False);
            Assert.That(restored.FollowLiveMcpEdits.Value, Is.True);
            Assert.That(restored.EnableFilmCraftSkill.Value, Is.True);
            Assert.That(
                restored.ResolvedMcpConfigPath.Value,
                Is.EqualTo(Path.Combine("/repo", "custom-mcp.json")));
        });
    }

    [AvaloniaTest]
    public void Customized_mcp_command_survives_reopening()
    {
        var config = new AiAgentConfig();
        using (var viewModel = new AiAgentSettingsPageViewModel(config))
        {
            viewModel.McpCommand.Value = "/custom/beutl-agent";
            viewModel.McpArguments.Value = "mcp\n--flag";
        }

        Assert.Multiple(() =>
        {
            Assert.That(config.StdioCommand.Value, Is.EqualTo("/custom/beutl-agent"));
            Assert.That(config.StdioArguments.Value, Is.EqualTo("mcp\n--flag"));
        });

        // A fresh view model (reopen, or the reinstall update-prompt path) must keep the override
        // instead of reverting to the detected launcher.
        using var restored = new AiAgentSettingsPageViewModel(config);
        Assert.Multiple(() =>
        {
            Assert.That(restored.McpCommand.Value, Is.EqualTo("/custom/beutl-agent"));
            Assert.That(restored.McpArguments.Value, Is.EqualTo("mcp\n--flag"));
        });
    }
}
