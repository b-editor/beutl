using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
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

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class AiAgentSettingsPageViewModelTests
{
    private static AgentChoiceItem Choice(AiAgentSettingsPageViewModel viewModel, string id)
    {
        return viewModel.AgentChoices.Single(a => a.Id == id);
    }

    // The row of what is installed for the form's agent in the project folder it names.
    private static ExternalAgentRow? InstalledRow(AiAgentSettingsPageViewModel viewModel) =>
        viewModel.ExternalAgents.SingleOrDefault(row =>
            row.Status is { } status
            && row.AgentId == viewModel.SelectedAgent.Value.Id
            && AgentToolkitInstallationFinder.IsSamePath(status.Installation.Root, viewModel.ProjectRoot.Value)
        );

    private static void OpenInstallForm(AiAgentSettingsPage page)
    {
        var form = page.FindControl<OptionsDisplayItem>("ExternalInstallTo")!;
        form.ContentTransition = null;
        form.IsExpanded = true;
        HeadlessTestHelpers.Render(3);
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
            Assert.That(viewModel.ResolvedSkillsPath.Value, Is.EqualTo(Path.Combine(home, ".claude", "skills")));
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

        viewModel.SelectedScope.Value = viewModel.ScopeChoices.Single(s => s.Scope == AgentInstallScope.Project);
        viewModel.ProjectRoot.Value = "/repo";

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.CanInstallMcp.Value, Is.True);
            Assert.That(viewModel.ResolvedMcpConfigPath.Value, Is.EqualTo(Path.Combine("/repo", ".mcp.json")));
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
            Assert.That(viewModel.ResolvedSubagentsPath.Value, Does.EndWith(Path.Combine(".codex", "agents")));
            Assert.That(viewModel.ResolvedSkillsPath.Value, Does.EndWith(Path.Combine(".agents", "skills")));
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
            string expected =
                scope == AgentInstallScope.Global
                    ? Path.Combine(codexHome, "config.toml")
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
            var window = new Window
            {
                Content = page,
                Width = 800,
                Height = 1000,
            };
            try
            {
                window.Show();
                HeadlessTestHelpers.Render();
                OpenInstallForm(page);
                var warning = page.FindControl<TextBlock>("InstallMcpUnavailable")!;
                Assert.That(warning.IsEffectivelyVisible, Is.True);
                Assert.That(warning.Text, Is.EqualTo(viewModel.McpUnavailableMessage.Value));
            }
            finally
            {
                window.Close();
            }

            viewModel.SelectedScope.Value = viewModel.ScopeChoices.Single(s => s.Scope == AgentInstallScope.Project);
            Assert.That(viewModel.CanInstallMcp.Value, Is.True);
            Assert.That(
                viewModel.ResolvedMcpConfigPath.Value,
                Is.EqualTo(Path.Combine(config.ProjectRoot.Value, ".codex", "config.toml"))
            );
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
        string assetRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            temporaryDirectory
        );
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
            Assert.That(
                viewModel.InstalledFiles.Any(file => file.EndsWith("config.toml", StringComparison.Ordinal)),
                Is.False
            );
            Assert.That(
                viewModel.Status.Value,
                Does.StartWith(string.Format(SettingsStrings.AiAgents_InstallCompleted, viewModel.InstalledFiles.Count))
            );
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
        var config = new AiAgentConfig
        {
            AgentId = { Value = "codex" },
            InstallScope = { Value = scope.ToString() },
            ProjectRoot = { Value = "/repo" },
        };
        using var viewModel = new AiAgentSettingsPageViewModel(config);

        string root =
            scope == AgentInstallScope.Project ? Path.Combine("/repo", ".codex")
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
        Assert.That(
            viewModel.ResolvedMcpConfigPath.Value,
            Does.Contain("beutl-agent")
                .And.Contain("BEUTL_HOME=")
                .And.Not.Contain("beutl-live")
                .And.Not.Contain("Bearer")
        );
        Assert.That(
            viewModel.McpDestination.Value,
            Is.EqualTo(string.Format(SettingsStrings.AiAgents_McpThroughCli, "claude mcp add"))
        );
        viewModel.InstallMcp.Value = false;
        Assert.That(viewModel.ResolvedMcpConfigPath.Value, Does.Not.Contain("mcp add"));
        viewModel.InstallMcp.Value = true;
        Assert.That(
            viewModel.ResolvedMcpConfigPath.Value,
            Does.Contain("mcp add").And.Not.Contain(AgentToolkitOptionalGroups.EnvironmentVariable)
        );

        // The server reads no settings, so the registration names the optional skills it is to serve.
        viewModel.EnableFilmCraftSkill.Value = true;
        Assert.That(
            viewModel.ResolvedMcpConfigPath.Value,
            Does.Contain($"{AgentToolkitOptionalGroups.EnvironmentVariable}={AgentToolkitOptionalGroups.FilmCraft}")
        );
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
            OpenInstallForm(page);
            page.FindControl<ToggleButton>("InstallAdvanced")!.IsChecked = true;
            HeadlessTestHelpers.Render(3);

            // Codex reads one file and one table, so neither is offered to change.
            TextBox[] overrides =
            [
                page.FindControl<TextBox>("InstallMcpConfigFile")!,
                page.FindControl<TextBox>("InstallMcpProperty")!,
            ];
            var mcp = page.FindControl<CheckBox>("InstallMcpBox")!;
            Button install = page.FindControl<Button>("InstallButton")!;
            Assert.Multiple(() =>
            {
                Assert.That(overrides.Any(box => box.IsEffectivelyVisible), Is.False);
                Assert.That(mcp.IsEffectivelyVisible, Is.True);
                Assert.That(mcp.IsChecked, Is.True);
                Assert.That(install.IsEffectivelyVisible, Is.True);
                Assert.That(InstalledRow(viewModel), Is.Null);
            });
            page.GetVisualDescendants().OfType<ScrollViewer>().First().ScrollToEnd();
            HeadlessTestHelpers.Render();
            HeadlessCapture.SaveIfRequested(page, nameof(AiAgentSettingsPageViewModelTests), "install-ja");

            await viewModel.InstallAsync();
            page.FindControl<ToggleButton>("InstalledFilesToggle")!.IsChecked = true;
            HeadlessTestHelpers.Render(3);

            string path = viewModel.ResolvedMcpConfigPath.Value;
            Assert.That(path, Is.EqualTo(Path.Combine(root, ".codex", "config.toml")));
            Assert.That(File.Exists(path), Is.True, viewModel.Status.Value);
            string toml = await File.ReadAllTextAsync(path);
            var servers = (TomlTable)TomlSerializer.Deserialize<TomlTable>(toml)!["mcp_servers"];
            var server = (TomlTable)servers["beutl-agent"];
            ExternalAgentRow row = InstalledRow(viewModel)!;
            Assert.Multiple(() =>
            {
                Assert.That(servers.Keys, Is.EqualTo(new[] { "beutl-agent" }));
                Assert.That(server["command"], Is.EqualTo(viewModel.McpCommand.Value));
                Assert.That(
                    ((TomlTable)server["env"])["BEUTL_HOME"],
                    Is.EqualTo(BeutlEnvironment.GetHomeDirectoryPath())
                );
                Assert.That(((TomlTable)server["env"]).Keys, Is.EqualTo(new[] { "BEUTL_HOME" }));
                Assert.That(server.ContainsKey("url"), Is.False);
                Assert.That(toml, Does.Not.Contain("Bearer").And.Not.Contain("127.0.0.1"));
                Assert.That(viewModel.InstalledFiles, Has.Count.EqualTo(1));
                Assert.That(
                    page.GetVisualDescendants()
                        .OfType<SelectableTextBlock>()
                        .Any(block =>
                            block.IsEffectivelyVisible
                            && block.Text == HomePathDisplay.Shorten(viewModel.InstalledFiles[0])
                        ),
                    Is.True
                );
                // The row says where, what and that it is current, and its menu has the rest.
                Assert.That(row.Name, Is.EqualTo("Codex"));
                Assert.That(
                    row.Detail,
                    Is.EqualTo($"{HomePathDisplay.Shorten(root)} · {SettingsStrings.AiAgents_Mcp}")
                );
                Assert.That(row.StateLabel, Is.EqualTo(SettingsStrings.AiAgents_ExternalUpToDate));
            });

            await File.AppendAllTextAsync(path, "\n# keep this\n[mcp_servers.other]\ncommand = 'other'\n");
            viewModel.McpCommand.Value = "";
            Button more = page.GetVisualDescendants()
                .OfType<Button>()
                .Single(button => button.Flyout is FAMenuFlyout && button.DataContext == row);
            more.BringIntoView();
            HeadlessTestHelpers.Render(3);
            // The row was just added, and is still moving to its place.
            more.Flyout!.ShowAt(more);
            HeadlessTestHelpers.Render(3);
            FAMenuFlyoutItem[] items =
            [
                .. ((FAMenuFlyout)more.Flyout!).Items.OfType<FAMenuFlyoutItem>().Where(item => item.IsVisible),
            ];
            Assert.That(
                items.Select(item => item.Text),
                Is.EqualTo(
                    new[]
                    {
                        SettingsStrings.AiAgents_Reinstall,
                        Strings.OpenFolder,
                        SettingsStrings.AiAgents_ExternalUninstall,
                    }
                )
            );
            HeadlessCapture.SaveIfRequested(window, nameof(AiAgentSettingsPageViewModelTests), "uninstall-ja");
            HeadlessTestHelpers.Click(items[2], move: true, ticks: 3);
            await HeadlessTestHelpers.WaitUntilAsync(() =>
                window.GetVisualDescendants().OfType<FAContentDialog>().Any()
            );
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
            await HeadlessTestHelpers.WaitUntilAsync(() => InstalledRow(viewModel) is null, TimeSpan.FromSeconds(5));
            HeadlessTestHelpers.Render();
            Assert.That(
                File.ReadAllText(path),
                Does.Contain("# keep this").And.Contain("command = 'other'").And.Not.Contain("beutl-agent"),
                viewModel.ExternalAgentsStatus.Value
            );

            viewModel.SelectedAgent.Value = Choice(viewModel, AiAgentSettingsPageViewModel.CustomAgentId);
            HeadlessTestHelpers.Render();
            Assert.That(overrides.All(box => box.IsEffectivelyVisible), Is.True);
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
                Is.EqualTo(Beutl.Language.SettingsStrings.AiAgents_NotSupported)
            );
        });
    }

    [AvaloniaTest]
    public void Scope_change_switches_between_home_and_project_paths()
    {
        var config = new AiAgentConfig();
        using var viewModel = new AiAgentSettingsPageViewModel(config);
        viewModel.SelectedAgent.Value = Choice(viewModel, "codex");
        viewModel.ProjectRoot.Value = "/repo";

        viewModel.SelectedScope.Value = viewModel.ScopeChoices.Single(s => s.Scope == AgentInstallScope.Project);

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsProjectFolderVisible.Value, Is.True);
            Assert.That(viewModel.ResolvedSkillsPath.Value, Is.EqualTo(Path.Combine("/repo", ".agents", "skills")));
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
            Assert.That(viewModel.ResolvedSkillsPath.Value, Is.EqualTo(Path.Combine("/anywhere", "my-skills")));
        });
    }

    private static Task<AgentToolkitDestinations?> ConfirmAll(AgentToolkitDestinations destinations) =>
        Task.FromResult<AgentToolkitDestinations?>(destinations);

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

        ExternalAgentRow row = InstalledRow(vm)!;
        await vm.UninstallAsync(row, _ => Task.FromResult<AgentToolkitDestinations?>(null));
        Assert.That(manifest.Files.All(f => File.Exists(f.Path)), Is.True);
        vm.McpServersPropertyName.Value = "changed";
        await vm.UninstallAsync(row, d => ConfirmAll(d with { Skills = null, Subagents = null }));
        Assert.That(manifest.Files.All(f => File.Exists(f.Path)), Is.True);
        Assert.That(
            JsonNode.Parse(File.ReadAllText(config))!["amp"]!["mcpServers"]!.AsObject().Select(p => p.Key),
            Is.EqualTo(new[] { "other" }),
            row.Message
        );

        // The row stays for what is left.
        Assert.That(InstalledRow(vm), Is.SameAs(row));
        Assert.That(row.Status!.HasMcp, Is.False);
        await vm.UninstallAsync(row, ConfirmAll);
        Assert.That(File.ReadAllText(edited), Does.EndWith("user edit"));
        Assert.That(File.ReadAllText(custom), Is.EqualTo("mine"));
        Assert.That(manifest.Files.Where(f => File.Exists(f.Path)).Select(f => f.Path), Is.EqualTo(new[] { edited }));
        Assert.That(InstalledRow(vm), Is.Null);
        Assert.That(vm.ExternalAgentsStatus.Value, Does.Contain(edited));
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

        // It is one installation, whichever name its folder goes by.
        vm.SkillsDirectory.Value = "shared";
        await vm.InstallAsync();
        await vm.UninstallAsync(InstalledRow(vm)!, ConfirmAll);
        Assert.That(InstalledRow(vm), Is.Null);
        await vm.InstallAsync();
        ExternalAgentRow row = InstalledRow(vm)!;
        string original = Directory
            .EnumerateFiles(vm.ResolvedSkillsPath.Value, "SKILL.md", SearchOption.AllDirectories)
            .First();
        string outside = Path.Combine(BeutlHomeIsolation.CurrentHome!, Guid.NewGuid().ToString("N"));
        string copy = Path.Combine(outside, Path.GetRelativePath(alias, original));
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        File.Copy(original, copy);
        Directory.Delete(alias);
        Directory.CreateSymbolicLink(alias, outside);
        await vm.UninstallAsync(row, ConfirmAll);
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
        string file = Directory
            .EnumerateFiles(vm.ResolvedSkillsPath.Value, "SKILL.md", SearchOption.AllDirectories)
            .First();
        string directory = Path.GetDirectoryName(file)!;
        ExternalAgentRow row = InstalledRow(vm)!;
        UnixFileMode mode = File.GetUnixFileMode(directory);
        try
        {
            File.SetUnixFileMode(directory, UnixFileMode.None);
            if (File.Exists(file))
                Assert.Ignore("This process can bypass directory permissions.");

            await vm.UninstallAsync(row, ConfirmAll);
            // The line that counts them comes before the files that were kept.
            string kept = vm.ExternalAgentsStatus.Value.Split(Environment.NewLine)[1];
            Assert.That(InstalledRow(vm), Is.SameAs(row));
            using var other = SkillsOnly();
            await other.InstallAsync();
            Assert.That(AgentToolkitInstallManifestStore.Load(path)!.Files.Select(f => f.Path), Does.Contain(kept));
        }
        finally
        {
            File.SetUnixFileMode(directory, mode);
        }

        Assert.That(File.Exists(file), Is.True);
        await vm.UninstallAsync(row, ConfirmAll);
        Assert.That(File.Exists(file), Is.False, vm.ExternalAgentsStatus.Value);
    }

    [AvaloniaTest]
    public async Task Uninstall_preserves_an_install_completed_during_confirmation()
    {
        using var first = SkillsOnly();
        using var second = SkillsOnly();
        await first.InstallAsync();
        await first.UninstallAsync(InstalledRow(first)!, async destinations =>
        {
            await second.InstallAsync();
            return destinations;
        });

        Assert.That(InstalledRow(first), Is.Null);
        first.ProjectRoot.Value = second.ProjectRoot.Value;
        Assert.That(InstalledRow(first), Is.Not.Null);
    }

    [AvaloniaTest]
    [TestCase("skills", "skills/agents", true, null)]
    [TestCase("agents/skills", "agents", false, null)]
    [TestCase("shared", "shared", true, "toml")]
    [TestCase("skills", "skills/agents", true, "md")]
    public async Task Overlapping_destinations_preserve_the_unchecked_component(
        string skills,
        string agents,
        bool removeSkills,
        string? legacyExtension
    )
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
            string directory = Path.GetDirectoryName(
                manifest.Files.First(f => f.Kind == AgentToolkitAssetKind.Subagent).Path
            )!;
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
            AgentToolkitInstallManifestStore.Save(
                path,
                manifest with
                {
                    Files = manifest.Files.Select(f => f with { Kind = null }).ToArray(),
                }
            );

        vm.InstallSkills.Value = removeSkills;
        vm.InstallSubagents.Value = !removeSkills;
        await vm.InstallAsync();
        Assert.That(manifest.Files.All(f => File.Exists(f.Path)), Is.True, vm.Status.Value);
        ExternalAgentRow row = InstalledRow(vm)!;
        await vm.UninstallAsync(row, d =>
            ConfirmAll(removeSkills ? d with { Subagents = null } : d with { Skills = null })
        );
        Assert.That(
            manifest.Files.Select(f => f.Path).Where(File.Exists),
            Is.EquivalentTo(expected),
            vm.ExternalAgentsStatus.Value
        );
        Assert.That(AgentToolkitInstallManifestStore.Load(path)!.Files.Select(f => f.Path), Is.EquivalentTo(expected));
        AgentToolkitDestinations? offered = null;
        await vm.UninstallAsync(row, d =>
        {
            offered = d;
            return ConfirmAll(d);
        });
        Assert.That(offered, Is.Not.Null);
        Assert.That(offered!.Skills is null, Is.EqualTo(removeSkills));
        Assert.That(offered.Subagents is null, Is.EqualTo(!removeSkills));
        Assert.That(expected.Any(File.Exists), Is.False);
        Assert.That(InstalledRow(vm), Is.Null);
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
        Assert.That(InstalledRow(vm), Is.Not.Null, vm.Status.Value);
        await vm.UninstallAsync(InstalledRow(vm)!, ConfirmAll);
        Assert.That(InstalledRow(vm), Is.Null, vm.ExternalAgentsStatus.Value);
    }

    [AvaloniaTest]
    public async Task Legacy_json_registration_survives_a_changed_property_until_removed()
    {
        string path = AgentToolkitInstallManifestStore.GetDefaultPath();
        string root = FilePathComparison.ResolveCanonicalPath(
            Directory
                .CreateDirectory(Path.Combine(BeutlHomeIsolation.CurrentHome!, Guid.NewGuid().ToString("N")))
                .FullName
        );
        string config = Path.Combine(root, ".mcp.json");
        const string original = """{"amp":{"mcpServers":{"beutl-agent":{},"other":{}}}}""";
        File.WriteAllText(config, original);
        AgentToolkitInstallManifestStore.Save(
            path,
            new AgentToolkitInstallManifest("old", [], 1, [new InstalledMcpTarget(config, true, 1)])
        );
        using var vm = new AiAgentSettingsPageViewModel(new AiAgentConfig());
        await vm.PendingExternalAgents;
        ExternalAgentRow row = vm.ExternalAgents.Single(row => row.IsInstalled);
        await vm.UninstallAsync(row, ConfirmAll);
        Assert.That(File.ReadAllText(config), Is.EqualTo(original));
        Assert.That(row.IsInstalled, Is.True);
        Assert.That(row.NeedsAttention, Is.True);
        Assert.That(row.Message, Does.Contain(config));

        vm.McpServersPropertyName.Value = "amp.mcpServers";
        await vm.UninstallAsync(row, ConfirmAll);
        Assert.That(File.ReadAllText(config), Does.Contain("other").And.Not.Contain("beutl-agent"));
        Assert.That(vm.ExternalAgents.Any(row => row.IsInstalled), Is.False);
    }

    [AvaloniaTest]
    public async Task Cli_removal_retries_legacy_failure_when_the_current_entry_is_already_gone()
    {
        string path = AgentToolkitInstallManifestStore.GetDefaultPath();
        AgentToolkitInstallManifestStore.Save(
            path,
            new AgentToolkitInstallManifest("old", [], 1, [new InstalledMcpTarget("Claude Code (Global)", false, 1)])
        );
        var calls = new List<string>();
        using var vm = new AiAgentSettingsPageViewModel(new AiAgentConfig())
        {
            RunMcpCli = command =>
            {
                calls.Add(command.Arguments.Last());
                return Task.FromResult(
                    calls.Count switch
                    {
                        2 => new McpCliResult(false, 1, "access denied"),
                        3 => new McpCliResult(false, 1, "No MCP server named \"beutl-agent\" in user scope"),
                        _ => new McpCliResult(true, 0, ""),
                    }
                );
            },
        };

        await vm.PendingExternalAgents;
        ExternalAgentRow row = vm.ExternalAgents.Single(row => row.IsInstalled);
        await vm.UninstallAsync(row, ConfirmAll);
        Assert.That(row.Message, Does.Contain("access denied"));
        Assert.That(row.IsInstalled, Is.True);
        await vm.UninstallAsync(row, ConfirmAll);
        Assert.That(calls, Is.EqualTo(new[] { "beutl-agent", "beutl-live", "beutl-agent", "beutl-live" }));
        Assert.That(vm.ExternalAgents.Any(row => row.IsInstalled), Is.False);
    }

    // An app started from the Dock does not find the CLI by its name (#6238).
    [AvaloniaTest]
    public async Task Claude_code_is_registered_and_removed_with_the_executable_that_beutl_uses()
    {
        File.Delete(AgentToolkitInstallManifestStore.GetDefaultPath());
        string directory = Directory
            .CreateDirectory(
                Path.Combine(BeutlHomeIsolation.CurrentHome!, "claude code " + Guid.NewGuid().ToString("N"))
            )
            .FullName;
        string claude = Path.Combine(directory, OperatingSystem.IsWindows() ? "claude.cmd" : "claude");
        File.WriteAllText(claude, OperatingSystem.IsWindows() ? "@exit /b 0" : "#!/bin/sh\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(claude, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var commands = new List<McpCliCommand>();
        using var vm = new AiAgentSettingsPageViewModel(
            new AiAgentConfig { ClaudeCodeExecutablePath = { Value = claude } }
        )
        {
            RunMcpCli = command =>
            {
                commands.Add(command);
                return Task.FromResult(new McpCliResult(true, 0, ""));
            },
        };
        vm.McpCommand.Value = "beutl-mcp";
        vm.InstallSkills.Value = vm.InstallSubagents.Value = false;

        await vm.InstallAsync();
        await vm.UninstallAsync(vm.ExternalAgents.Single(row => row.IsInstalled), ConfirmAll);

        Assert.Multiple(() =>
        {
            Assert.That(
                commands.Select(command => command.Arguments[1]),
                Is.EqualTo(new[] { "remove", "remove", "add", "remove", "remove" })
            );
            Assert.That(commands.Select(command => command.Executable), Has.All.EqualTo(claude));
            // A CLI from npm finds the Node.js beside it only this way.
            Assert.That(
                commands.Select(command => command.SearchPath?.Split(Path.PathSeparator)[0]),
                Has.All.EqualTo(directory)
            );
        });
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
        ExternalAgentRow row = InstalledRow(vm)!;
        await vm.UninstallAsync(row, ConfirmAll);
        Assert.That(File.ReadAllText(config), Is.EqualTo(original));
        Assert.That(row.Message, Does.Contain(FilePathComparison.ResolveCanonicalPath(config)));
        File.WriteAllText(config, "// keep\n{}");
        await vm.UninstallAsync(row, ConfirmAll);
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
        AgentToolkitInstallManifestStore.Save(
            manifestPath,
            manifest with
            {
                Files =
                [
                    .. manifest.Files,
                    new InstalledFileRecord(stalePath, AgentToolkitInstallManifestStore.ComputeContentHash("legacy")),
                    new InstalledFileRecord(editedPath, AgentToolkitInstallManifestStore.ComputeContentHash("shipped")),
                ],
            }
        );

        await viewModel.InstallAsync();

        AgentToolkitInstallManifest? updated = AgentToolkitInstallManifestStore.Load(manifestPath);
        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(stalePath), Is.False);
            Assert.That(File.Exists(editedPath), Is.True);
            Assert.That(
                viewModel.InstalledFiles,
                Does.Contain("removed: " + FilePathComparison.ResolveCanonicalPath(stalePath))
            );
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

        JsonObject McpEnvironment() =>
            JsonNode.Parse(File.ReadAllText(mcpConfig))!["mcpServers"]!["beutl-agent"]!["env"]!.AsObject();

        bool UpdateAvailable() => InstalledRow(viewModel)!.CanUpdate;

        await viewModel.InstallAsync();
        bool installedByDefault = Directory.Exists(skill);
        bool namedByDefault = McpEnvironment().ContainsKey(AgentToolkitOptionalGroups.EnvironmentVariable);
        bool updateByDefault = UpdateAvailable();

        viewModel.EnableFilmCraftSkill.Value = true;
        await viewModel.PendingExternalAgents;
        bool updateOnceOn = UpdateAvailable();
        // The user turned it on, and nothing became old, so the notice at the next start does not ask.
        IReadOnlyList<string> noticed = await new ExternalAgentUpdater(config).FindAsync();
        await viewModel.InstallAsync();
        bool installedWhileOn =
            File.Exists(Path.Combine(skill, "SKILL.md"))
            && File.Exists(Path.Combine(skill, "references", "types", "launch.md"));
        string? namedWhileOn = McpEnvironment()[AgentToolkitOptionalGroups.EnvironmentVariable]?.GetValue<string>();
        IReadOnlyList<string>? recordedWhileOn = AgentToolkitInstallManifestStore
            .Load(AgentToolkitInstallManifestStore.GetDefaultPath())!
            .OptionalGroups;
        bool updateWhileOn = UpdateAvailable();

        viewModel.EnableFilmCraftSkill.Value = false;
        await viewModel.InstallAsync();

        Assert.Multiple(() =>
        {
            Assert.That(installedByDefault, Is.False);
            Assert.That(namedByDefault, Is.False);
            Assert.That(updateByDefault, Is.False);
            Assert.That(updateOnceOn, Is.True);
            Assert.That(noticed, Is.Empty);
            Assert.That(installedWhileOn, Is.True, viewModel.Status.Value);
            Assert.That(namedWhileOn, Is.EqualTo(AgentToolkitOptionalGroups.FilmCraft));
            Assert.That(recordedWhileOn, Is.EqualTo(new[] { AgentToolkitOptionalGroups.FilmCraft }));
            Assert.That(updateWhileOn, Is.False);
            Assert.That(UpdateAvailable(), Is.False);
            Assert.That(config.EnableFilmCraftSkill.Value, Is.False);
            Assert.That(Directory.Exists(skill), Is.False);
            // The installer records the canonical path, which on macOS starts /private/var where the root starts /var.
            Assert.That(
                viewModel.InstalledFiles.Where(file => file.StartsWith("removed: ", StringComparison.Ordinal)),
                Has.Some.EndsWith(Path.Combine("skills", "beutl-agent-film-craft", "SKILL.md"))
            );
            Assert.That(McpEnvironment().ContainsKey(AgentToolkitOptionalGroups.EnvironmentVariable), Is.False);
            Assert.That(
                File.Exists(Path.Combine(root, "skills", "beutl-agent-timeline-from-shotlist", "SKILL.md")),
                Is.True
            );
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
            OpenInstallForm(page);
            TextBox snippet = page.GetVisualDescendants()
                .OfType<TextBox>()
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

        string backup = viewModel.InstalledFiles.Single(file =>
            file.StartsWith("backed up: ", StringComparison.Ordinal)
        )["backed up: ".Length..];
        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(backup), Is.EqualTo("my notes"));
            Assert.That(File.ReadAllText(skillPath), Is.EqualTo(bundled));
            Assert.That(
                viewModel.Status.Value,
                Does.Contain(string.Format(SettingsStrings.AiAgents_EditedFilesBackedUp, 1))
            );
        });
    }

    [AvaloniaTest]
    public void Edits_write_through_to_config_and_restore_in_a_new_view_model()
    {
        var config = new AiAgentConfig();
        using (var viewModel = new AiAgentSettingsPageViewModel(config))
        {
            viewModel.SelectedAgent.Value = Choice(viewModel, "cursor");
            viewModel.SelectedScope.Value = viewModel.ScopeChoices.Single(s => s.Scope == AgentInstallScope.Project);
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
            Assert.That(restored.ResolvedMcpConfigPath.Value, Is.EqualTo(Path.Combine("/repo", "custom-mcp.json")));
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
