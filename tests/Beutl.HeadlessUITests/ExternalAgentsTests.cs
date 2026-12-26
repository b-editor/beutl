using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.AgentToolkit.Installation;
using Beutl.Configuration;
using Beutl.Language;
using Beutl.Pages.SettingsPages;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels.SettingsPages;
using Beutl.Views;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

// The external agents of the settings page and the notice at startup, with a home of their own: an install for every
// project would go to this user's.
[TestFixture]
public sealed class ExternalAgentsTests
{
    private string _root = null!;
    private string _home = null!;

    [SetUp]
    public void SetUp()
    {
        // Canonical, as the installer records a path.
        _root = FilePathComparison.ResolveCanonicalPath(
            Directory
                .CreateDirectory(
                    Path.Combine(BeutlHomeIsolation.CurrentHome!, "external-agents-" + Guid.NewGuid().ToString("N"))
                )
                .FullName
        );
        _home = Directory.CreateDirectory(Path.Combine(_root, "home")).FullName;
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_root, recursive: true);

    private AgentToolkitInstallationManager Manager(string version = "v1") =>
        new()
        {
            ManifestPath = Path.Combine(_root, "manifest.json"),
            UserProfile = _home,
            Assets =
            [
                new AgentToolkitAsset(AgentToolkitAssetKind.Skill, "edit/SKILL.md", version),
                new AgentToolkitAsset(
                    AgentToolkitAssetKind.Subagent,
                    "builder.md",
                    $"---\nname: builder\ndescription: Builds.\n---\n{version}"
                ),
            ],
            RunMcpCli = _ => Task.FromResult(new McpCliResult(true, 0, "")),
        };

    private async Task InstallAsync(string agentId, string? project = null)
    {
        AgentToolkitInstallationManager manager = Manager();
        await manager.InstallAsync(
            new AgentToolkitInstallRequest(
                manager.Resolve(
                    agentId,
                    project is null ? AgentInstallScope.Global : AgentInstallScope.Project,
                    project ?? ""
                )
            )
            {
                McpServer = new AgentToolkitMcpServerCommand("beutl-mcp", []),
            }
        );
    }

    private string Project(string name = "project") => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    private static AiAgentConfig Config() => new() { StdioCommand = { Value = "beutl-mcp" } };

    // found are the agents whose CLI is on this PC, whatever it really has.
    private async Task<AiAgentSettingsPageViewModel> OpenAsync(string version, params string[] found)
    {
        var viewModel = new AiAgentSettingsPageViewModel(
            Config(),
            refreshAgentProviders: null,
            probesProviders: true,
            installations: Manager(version)
        );
        await viewModel.RuntimeSettings.PendingProbe;
        await viewModel.PendingExternalAgents;
        viewModel.RuntimeSettings.FoundAgents.Value = found.ToHashSet();
        return viewModel;
    }

    private string Skill(string folder = ".cursor") =>
        File.ReadAllText(Path.Combine(_home, folder, "skills", "edit", "SKILL.md"));

    [AvaloniaTest]
    public async Task An_agent_found_on_this_pc_is_installed_from_its_row()
    {
        using AiAgentSettingsPageViewModel viewModel = await OpenAsync("v1", "cursor");
        ExternalAgentRow row = viewModel.ExternalAgents.Single();
        (bool canInstall, string offered) = (row.CanInstall, row.Detail);

        await viewModel.UpdateAsync(row);

        Assert.Multiple(() =>
        {
            Assert.That(canInstall, Is.True);
            Assert.That(
                offered,
                Is.EqualTo(
                    string.Format(
                        SettingsStrings.AiAgents_FoundOnThisComputer,
                        string.Join(
                            AgentStrings.SceneListSeparator,
                            SettingsStrings.AiAgents_Skills,
                            SettingsStrings.AiAgents_Mcp
                        )
                    )
                )
            );
            Assert.That(Skill(), Is.EqualTo("v1"));
            Assert.That(File.Exists(Path.Combine(_home, ".cursor", "mcp.json")), Is.True);
            // The same row says what is installed now.
            Assert.That(viewModel.ExternalAgents, Is.EqualTo(new[] { row }));
            Assert.That(
                (row.IsInstalled, row.IsUpToDate, row.CanInstall, row.HasMessage),
                Is.EqualTo((true, true, false, false))
            );
            Assert.That(row.Detail, Does.StartWith(SettingsStrings.AiAgents_Scope_Global));
        });
    }

    [AvaloniaTest]
    public async Task Every_outdated_installation_is_updated_at_once()
    {
        string project = Project();
        await InstallAsync("cursor");
        await InstallAsync("claude-code", project);
        using AiAgentSettingsPageViewModel viewModel = await OpenAsync("v2", "claude", "cursor", "opencode");
        // One that is installed anywhere is not offered again.
        string[] listed = [.. viewModel.ExternalAgents.Select(row => row.AgentId)];
        bool several = viewModel.HasSeveralUpdates.Value;

        await viewModel.UpdateAllAsync();

        Assert.Multiple(() =>
        {
            Assert.That(listed, Is.EqualTo(new[] { "claude-code", "cursor", "opencode" }));
            Assert.That(several, Is.True);
            Assert.That(viewModel.HasSeveralUpdates.Value, Is.False);
            Assert.That(
                viewModel.ExternalAgents.Where(row => row.IsInstalled).Select(row => row.IsUpToDate),
                Is.EqualTo(new[] { true, true })
            );
            Assert.That(Skill(), Is.EqualTo("v2"));
            Assert.That(
                File.ReadAllText(Path.Combine(project, ".claude", "skills", "edit", "SKILL.md")),
                Is.EqualTo("v2")
            );
        });
    }

    [AvaloniaTest]
    public async Task What_an_update_leaves_to_do_by_hand_stands_in_its_row_until_the_next_one()
    {
        await InstallAsync("cursor");
        string config = Path.Combine(_home, ".cursor", "mcp.json");
        File.WriteAllText(config, "{\n  // mine\n  \"mcpServers\": {}\n}\n");
        using AiAgentSettingsPageViewModel viewModel = await OpenAsync("v2");
        ExternalAgentRow row = viewModel.ExternalAgents.Single();

        await viewModel.UpdateAsync(row);
        (string state, string message, string snippet) = (row.StateLabel, row.Message, row.Snippet);
        File.WriteAllText(config, "{}");
        await viewModel.UpdateAsync(row);

        Assert.Multiple(() =>
        {
            Assert.That(state, Is.EqualTo(SettingsStrings.AiAgents_ExternalNeedsAttention));
            Assert.That(message, Does.Contain(config));
            Assert.That(snippet, Does.Contain("beutl-agent").And.Contain("beutl-mcp"));
            Assert.That(row.StateLabel, Is.EqualTo(SettingsStrings.AiAgents_ExternalUpToDate));
            Assert.That(row.HasMessage || row.HasSnippet, Is.False);
        });
    }

    [AvaloniaTest]
    public async Task A_project_that_was_moved_goes_on_from_its_row()
    {
        string project = Project(),
            moved = Path.Combine(_root, "moved");
        await InstallAsync("cursor", project);
        Directory.Move(project, moved);
        using AiAgentSettingsPageViewModel viewModel = await OpenAsync("v1");
        ExternalAgentRow row = viewModel.ExternalAgents.Single();
        string state = row.StateLabel;

        await viewModel.RelocateAsync(row, moved);

        Assert.Multiple(() =>
        {
            Assert.That(state, Is.EqualTo(SettingsStrings.AiAgents_ExternalFolderMissing));
            Assert.That(viewModel.ExternalAgents, Is.EqualTo(new[] { row }));
            Assert.That(row.IsUpToDate, Is.True);
            Assert.That(row.Detail, Does.Contain("moved"));
            Assert.That(Directory.Exists(project), Is.False);
        });
    }

    // Shown with all the states a row can have at once, whose buttons share columns.
    [AvaloniaTest]
    public async Task The_page_offers_what_there_is_to_do_about_each_agent()
    {
        string project = Project();
        await InstallAsync("claude-code");
        await InstallAsync("cursor", project);
        Directory.Move(project, project + "-moved");
        using AiAgentSettingsPageViewModel viewModel = await OpenAsync("v2", "opencode");
        await viewModel.UpdateAsync(viewModel.ExternalAgents.Single(row => row.AgentId == "claude-code"));
        await InstallAsync("gemini-cli");
        await viewModel.RefreshExternalAgentsAsync();

        var page = new AiAgentSettingsPage { DataContext = viewModel };
        var window = new Window
        {
            Content = page,
            Width = 780,
            Height = 900,
            RequestedThemeVariant = ThemeVariant.Dark,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            var list = page.FindControl<ItemsControl>("ExternalAgentList")!;
            list.BringIntoView();
            HeadlessTestHelpers.Render(3);
            HeadlessCapture.SaveIfRequested(window, "ai-agent-settings", "external-agents");
            Assert.Multiple(() =>
            {
                Assert.That(Texts("claude-code"), Is.EqualTo(new[] { SettingsStrings.AiAgents_ExternalUpToDate }));
                Assert.That(Texts("cursor"), Is.EqualTo(new[] { SettingsStrings.AiAgents_ExternalFolderMissing }));
                Assert.That(
                    Texts("gemini-cli"),
                    Is.EqualTo(new[] { SettingsStrings.AiAgents_ExternalOutdated, ExtensionsStrings.Update })
                );
                Assert.That(Texts("opencode"), Is.EqualTo(new[] { SettingsStrings.AiAgents_Install }));
                Assert.That(
                    Menu("claude-code"),
                    Is.EqualTo(
                        new[]
                        {
                            SettingsStrings.AiAgents_Reinstall,
                            Strings.OpenFolder,
                            SettingsStrings.AiAgents_ExternalUninstall,
                        }
                    )
                );
                Assert.That(
                    Menu("cursor"),
                    Is.EqualTo(
                        new[] { SettingsStrings.AiAgents_ExternalRelocate, SettingsStrings.AiAgents_ExternalForget }
                    )
                );
                Assert.That(
                    Menu("gemini-cli"),
                    Is.EqualTo(new[] { Strings.OpenFolder, SettingsStrings.AiAgents_ExternalUninstall })
                );
                // One update has its own button.
                Assert.That(page.FindControl<Button>("UpdateAllExternalAgents")!.IsVisible, Is.False);
            });

            ExternalAgentRow outdated = viewModel.ExternalAgents.Single(row => row.AgentId == "gemini-cli");
            HeadlessTestHelpers.Click(
                Buttons("gemini-cli").Single(button => Equals(button.Content, ExtensionsStrings.Update))
            );
            await HeadlessTestHelpers.WaitUntilAsync(() => outdated.IsUpToDate && !outdated.IsBusy);
            Assert.That(Skill(".gemini"), Is.EqualTo("v2"));

            IEnumerable<Button> Buttons(string agent) =>
                list.GetVisualDescendants()
                    .OfType<Button>()
                    .Where(button =>
                        button.IsEffectivelyVisible
                        && button.DataContext is ExternalAgentRow row
                        && row.AgentId == agent
                    );

            // What stands at the right end of the row.
            string?[] Texts(string agent)
            {
                Panel actions = Buttons(agent)
                    .First()
                    .GetVisualAncestors()
                    .OfType<Panel>()
                    .First(panel => panel.GetType() == typeof(Panel));
                return
                [
                    .. actions
                        .GetVisualDescendants()
                        .OfType<TextBlock>()
                        .Where(text => text.IsEffectivelyVisible)
                        .Select(text => text.Text),
                ];
            }

            string?[] Menu(string agent)
            {
                Button more = Buttons(agent).Single(button => button.Flyout is FAMenuFlyout);
                HeadlessTestHelpers.Click(more);
                HeadlessTestHelpers.Render(3);
                var menu = (FAMenuFlyout)more.Flyout!;
                string?[] items =
                [
                    .. menu.Items.OfType<FAMenuFlyoutItem>().Where(item => item.IsVisible).Select(item => item.Text),
                ];
                menu.Hide();
                HeadlessTestHelpers.Render(3);
                return items;
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task The_notice_at_startup_names_the_outdated_agents_and_updates_them()
    {
        await InstallAsync("cursor");
        await InstallAsync("claude-code", Project());
        await InstallAsync("claude-code", Project("other"));
        IReadOnlyList<string> current = await new ExternalAgentUpdater(Config(), Manager()).FindAsync();
        AgentToolkitInstallationManager newer = Manager("v2");
        var updater = new ExternalAgentUpdater(Config(), newer);

        IReadOnlyList<string> names = await updater.FindAsync();
        // The notice can stand for a while: what is removed until then stays so.
        await newer.UninstallAsync(
            newer
                .List(AgentToolkitOptionalGroups.None)
                .Single(status => status.Installation.AgentId == "cursor")
                .Installation,
            destinations => Task.FromResult<AgentToolkitDestinations?>(destinations)
        );
        (string Message, bool NeedsAttention) result = await updater.UpdateAsync();
        (string Message, bool NeedsAttention) again = await updater.UpdateAsync();

        Assert.Multiple(() =>
        {
            Assert.That(current, Is.Empty);
            Assert.That(names, Is.EquivalentTo(new[] { "Cursor", "Claude Code" }));
            Assert.That(
                result,
                Is.EqualTo((string.Format(SettingsStrings.AiAgents_UpdateCompleted, "Claude Code"), false))
            );
            Assert.That(File.Exists(Path.Combine(_home, ".cursor", "skills", "edit", "SKILL.md")), Is.False);
            Assert.That(
                newer.List(AgentToolkitOptionalGroups.None).Select(status => status.State),
                Is.EqualTo(new[] { AgentToolkitInstallationState.UpToDate, AgentToolkitInstallationState.UpToDate })
            );
            Assert.That(again, Is.EqualTo((SettingsStrings.AiAgents_ExternalUpToDate, false)));
        });
    }

    // From the window that opens first to the files, with what Beutl ships and its own record.
    [AvaloniaTest]
    public async Task The_first_window_offers_the_update_and_its_button_installs_it()
    {
        // An app in which no window has opened yet: only the first one of an app shows the notices.
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        string record = AgentToolkitInstallManifestStore.GetDefaultPath();
        File.Delete(record);
        var installations = new AgentToolkitInstallationManager();
        await installations.InstallAsync(
            new AgentToolkitInstallRequest(installations.Resolve("cursor", AgentInstallScope.Project, Project()))
            {
                InstallMcp = false,
            }
        );
        AgentToolkitInstallManifest installed = AgentToolkitInstallManifestStore.Load(record)!;
        AgentToolkitInstallManifestStore.Save(
            record,
            installed with
            {
                Installations =
                [
                    .. installed.Installations!.Select(cursor =>
                        cursor with
                        {
                            Skills = cursor.Skills! with { Hash = "older" },
                        }
                    ),
                ],
            }
        );
        var view = new MainView { DataContext = windows.First };
        var window = new Window
        {
            Width = 1000,
            Height = 600,
            Content = view,
            RequestedThemeVariant = ThemeVariant.Dark,
        };
        using var notifications = new NotificationCapture(
            TestShell.Notifications,
            new NotificationService(new NotificationServiceHandler(() => view)).Show
        );
        try
        {
            window.Show();
            Notification notice = await ShownAsync(SettingsStrings.AiAgents_UpdateAvailable_Title);
            NotificationAction update = notice.Actions!.Single();
            update.Callback();
            Notification result = await ShownAsync(SettingsStrings.AiAgents_ExternalAgents);

            Assert.Multiple(() =>
            {
                Assert.That(
                    notice.Message,
                    Is.EqualTo(string.Format(SettingsStrings.AiAgents_UpdateAvailable_Content, "Cursor"))
                );
                Assert.That(update.Text, Is.EqualTo(ExtensionsStrings.Update));
                Assert.That(result.Type, Is.EqualTo(NotificationType.Success));
                Assert.That(
                    result.Message,
                    Is.EqualTo(string.Format(SettingsStrings.AiAgents_UpdateCompleted, "Cursor"))
                );
                Assert.That(
                    installations.List(AgentToolkitOptionalGroups.None).Single().State,
                    Is.EqualTo(AgentToolkitInstallationState.UpToDate)
                );
            });
        }
        finally
        {
            view.DataContext = null;
            window.Close();
            File.Delete(record);
        }

        async Task<Notification> ShownAsync(string title)
        {
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                return view
                    .NotificationPanel.Children.OfType<FAInfoBar>()
                    .Any(bar => bar.Title == title && bar.Opacity > 0.99);
            });
            HeadlessCapture.SaveIfRequested(window, "ai-agent-settings", "startup-" + notifications.All.Count);
            return notifications.All.Single(shown => shown.Title == title);
        }
    }

    [AvaloniaTest]
    public async Task An_update_that_fails_at_startup_leaves_the_others_to_be_updated()
    {
        await InstallAsync("cursor");
        await InstallAsync("gemini-cli");
        // The skill's file cannot be replaced.
        string skill = Path.Combine(_home, ".cursor", "skills", "edit", "SKILL.md");
        File.Delete(skill);
        Directory.CreateDirectory(Path.Combine(skill, "in-the-way"));

        (string message, bool needsAttention) = await new ExternalAgentUpdater(Config(), Manager("v2")).UpdateAsync();

        Assert.Multiple(() =>
        {
            Assert.That(needsAttention, Is.True);
            Assert.That(
                message,
                Does.StartWith(string.Format(SettingsStrings.AiAgents_UpdateCompleted, "Gemini CLI"))
                    .And.Contain("Cursor: ")
            );
            Assert.That(Skill(".gemini"), Is.EqualTo("v2"));
        });
    }

    // A copy of the home folder on another drive is not the home folder.
    [Test]
    public void The_home_folder_is_shortened_only_where_a_path_starts()
    {
        if (OperatingSystem.IsWindows())
            Assert.Ignore("Windows has no short name for the home folder.");

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.That(
            HomePathDisplay.Shorten($"{home}/a, '{home}/b' · {home}/c and /mnt/copy{home}/d"),
            Is.EqualTo($"~/a, '~/b' · ~/c and /mnt/copy{home}/d")
        );
    }
}
