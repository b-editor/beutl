using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.AgentHost;
using Beutl.Agents;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Language;
using Beutl.Pages.SettingsPages;
using Beutl.Testing.Headless;
using Beutl.ViewModels.SettingsPages;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class AiAgentSettingsRuntimeTests
{
    [AvaloniaTest]
    public async Task Runtime_defaults_bind_to_settings_and_restore_when_reopened()
    {
        var config = new AiAgentConfig
        {
            ClaudeCodeExecutablePath = { Value = Path.Combine(BeutlHomeIsolation.CurrentHome!, "missing-claude") },
            CodexExecutablePath = { Value = Environment.ProcessPath! },
        };
        using var viewModel = new AiAgentSettingsPageViewModel(config);
        var settings = viewModel.RuntimeSettings;
        settings.NewProvider.Name.Value = "Editing agent";
        settings.NewProvider.Command.Value = "acp-edit";
        settings.NewProvider.Arguments.Value = "serve\n--stdio";
        settings.AddProvider.Execute();
        await settings.PendingProbe;

        var page = new AiAgentSettingsPage { DataContext = viewModel };
        var window = new Window
        {
            Content = page,
            Width = 780,
            Height = 860,
            RequestedThemeVariant = ThemeVariant.Dark,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            var permission = page.FindControl<ComboBox>("RuntimeDefaultPermission")!;
            var sendKey = page.FindControl<ComboBox>("RuntimeComposerSendKey")!;
            var sendAction = page.FindControl<ComboBox>("RuntimeSendAction")!;
            Assert.That(permission.ItemCount, Is.EqualTo(4));
            Assert.That(
                ((AgentComposerSendKeyOption)sendKey.SelectedItem!).Key,
                Is.EqualTo(AgentComposerSendKey.Enter)
            );
            Assert.That(sendKey.ItemCount, Is.EqualTo(2));
            Assert.That(((AgentRuntimeSendOption)sendAction.SelectedItem!).Steer, Is.False);
            permission.SelectedItem = settings.PermissionChoices.Single(option =>
                option.Mode == AgentPermissionMode.Supervised
            );
            sendKey.SelectedItem = settings.ComposerSendKeys.Single(option =>
                option.Key == AgentComposerSendKey.CtrlEnter
            );
            sendAction.SelectedItem = settings.SendActions.Single(option => option.Steer);
            Assert.That(config.SuggestNextMessage.Value, Is.False, "It takes a little of the user's plan.");
            page.FindControl<ToggleSwitch>("SuggestNextMessage")!.IsChecked = true;
            HeadlessTestHelpers.Render(3);

            Assert.Multiple(() =>
            {
                Assert.That(config.DefaultPermissionMode.Value, Is.EqualTo(nameof(AgentPermissionMode.Supervised)));
                Assert.That(config.ComposerSendKey.Value, Is.EqualTo(AgentComposerSendKey.CtrlEnter));
                Assert.That(config.SteerOnSend.Value, Is.True);
                Assert.That(config.SuggestNextMessage.Value, Is.True);
                // The rows say what the choice does.
                object?[] descriptions =
                [
                    .. page.GetVisualDescendants().OfType<OptionsDisplayItem>().Select(row => row.Description),
                ];
                Assert.That(
                    descriptions,
                    Does.Contain(((AgentPermissionChoiceItem)permission.SelectedItem!).Description)
                );
                Assert.That(descriptions, Does.Contain(SettingsStrings.AiAgents_SendKey_CommandDescription));
                Assert.That(descriptions, Does.Contain(SettingsStrings.AiAgents_SendWhileRunning_Steer));
            });
            AgentProviderRow codex = settings.ProviderRows.Single(row => row.Id == "codex");
            AgentProviderRow custom = settings.ProviderRows.Single(row => row.Id == "editing-agent");
            Assert.Multiple(() =>
            {
                // The badge says the state; the line under it says where the CLI is, or what would be run.
                Assert.That(codex.IsAvailable, Is.True);
                Assert.That(codex.Detail, Does.EndWith(Environment.ProcessPath));
                Assert.That(custom.StateLabel, Is.EqualTo(SettingsStrings.AiAgents_RuntimeStateNotInstalled));
                Assert.That(custom.Detail, Is.EqualTo("acp-edit serve --stdio"));
                Assert.That(custom.HasInstallCommand, Is.False);
            });
            HeadlessCapture.SaveIfRequested(page, "ai-agent-settings", "runtime");
            page.FindControl<ItemsControl>("RuntimeProviderList")!.BringIntoView();
            HeadlessTestHelpers.Render(3);
            HeadlessCapture.SaveIfRequested(page, "ai-agent-settings", "providers");
            var addProvider = page.FindControl<OptionsDisplayItem>("RuntimeAddProvider")!;
            addProvider.ContentTransition = null;
            addProvider.IsExpanded = true;
            HeadlessTestHelpers.Render(3);
            page.FindControl<StackPanel>("RuntimeAddByCommand")!.BringIntoView();
            HeadlessTestHelpers.Render(3);
            HeadlessCapture.SaveIfRequested(page, "ai-agent-settings", "custom-provider-form");

            // The defaults go with the provider they were of.
            config.DefaultRuntimeProviderId.Value = "editing-agent";
            config.DefaultModel.Value = "example-model";
            config.DefaultReasoningEffort.Value = "high";
            ClickRowMenuItem(page, "editing-agent", SettingsStrings.AiAgents_RuntimeRemove);
            Assert.That(settings.CustomProviders.Value, Is.Empty);
            Assert.That(
                (config.DefaultRuntimeProviderId.Value, config.DefaultModel.Value, config.DefaultReasoningEffort.Value),
                Is.EqualTo(("", "", ""))
            );
        }
        finally
        {
            window.Close();
        }

        config.DefaultRuntimeProviderId.Value = "codex";
        config.DefaultModel.Value = "example-model";
        using var restored = new AiAgentSettingsPageViewModel(config);
        Assert.Multiple(() =>
        {
            Assert.That(restored.RuntimeSettings.DefaultModel.Brand, Is.EqualTo(AgentProviderBrand.Codex));
            Assert.That(restored.RuntimeSettings.DefaultModel.Label, Is.EqualTo("example-model"));
            Assert.That(
                restored.RuntimeSettings.DefaultPermission.Value!.Mode,
                Is.EqualTo(AgentPermissionMode.Supervised)
            );
            Assert.That(
                restored.RuntimeSettings.ComposerSendKey.Value!.Key,
                Is.EqualTo(AgentComposerSendKey.CtrlEnter)
            );
            Assert.That(restored.RuntimeSettings.SendAction.Value!.Steer, Is.True);
        });
        config.ComposerSendKey.Value = AgentComposerSendKey.Enter;
        Assert.That(restored.RuntimeSettings.ComposerSendKey.Value!.Key, Is.EqualTo(AgentComposerSendKey.Enter));
    }

    [AvaloniaTest]
    public async Task Overrides_reprobe_on_edit_and_on_request()
    {
        var config = new AiAgentConfig();
        using var viewModel = new AiAgentSettingsPageViewModel(config);
        var settings = viewModel.RuntimeSettings;
        string path = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"new-agent-{Guid.NewGuid():N}.exe");
        settings.ClaudeCodeExecutablePath.Value = path;
        settings.CodexExecutablePath.Value = Environment.ProcessPath!;
        await settings.PendingProbe;
        Assert.Multiple(() =>
        {
            Assert.That(config.ClaudeCodeExecutablePath.Value, Is.EqualTo(path));
            Assert.That(config.CodexExecutablePath.Value, Is.EqualTo(Environment.ProcessPath));
            Assert.That(settings.ClaudeCodeStatus.Value, Is.EqualTo(SettingsStrings.AiAgents_RuntimeNotFound));
            Assert.That(settings.CodexStatus.Value, Does.Contain(Environment.ProcessPath));
        });

        File.WriteAllText(path, "");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        settings.RecheckProviders.Execute();
        await settings.PendingProbe;
        Assert.That(
            settings.ClaudeCodeStatus.Value,
            Is.EqualTo(string.Format(SettingsStrings.AiAgents_RuntimeAvailable, path))
        );
    }

    // Recheck probes the version again, which a runtime missing from the old PATH may have failed (#4941).
    [AvaloniaTest]
    [Platform(Exclude = "Win")]
    public async Task Recheck_probes_a_failed_version_again()
    {
        var config = new AiAgentConfig();
        using var viewModel = new AiAgentSettingsPageViewModel(config);
        var settings = viewModel.RuntimeSettings;
        string runtime = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"runtime-{Guid.NewGuid():N}");
        string path = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"versioned-agent-{Guid.NewGuid():N}");
        File.WriteAllText(path, $"#!/bin/sh\n[ -f '{runtime}' ] || exit 1\nprintf '%s\\n' '2.1.355 (Claude Code)'\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        settings.ClaudeCodeExecutablePath.Value = path;
        await settings.PendingProbe;
        string failed = settings.ClaudeCodeStatus.Value;

        File.WriteAllText(runtime, "");
        settings.RecheckProviders.Execute();
        await settings.PendingProbe;

        Assert.Multiple(() =>
        {
            Assert.That(failed, Is.EqualTo(string.Format(SettingsStrings.AiAgents_RuntimeAvailable, path)));
            Assert.That(
                settings.ClaudeCodeStatus.Value,
                Is.EqualTo(string.Format(SettingsStrings.AiAgents_RuntimeAvailableVersion, "2.1.355", path))
            );
        });
    }

    [AvaloniaTest]
    public async Task A_provider_preset_adds_an_acp_provider_in_one_click()
    {
        var config = new AiAgentConfig();
        using var viewModel = new AiAgentSettingsPageViewModel(config);
        var settings = viewModel.RuntimeSettings;
        AgentProviderPresetItem gemini = settings.ProviderPresets.Value.Single(item => item.Id == "gemini-cli");
        Assert.Multiple(() =>
        {
            Assert.That(gemini.DisplayName, Is.EqualTo("Gemini CLI"));
            Assert.That(gemini.CommandLine, Is.EqualTo("gemini --acp"));
            Assert.That(gemini.InstallCommand, Is.EqualTo("npm install -g @google/gemini-cli"));
            Assert.That(gemini.Brand, Is.EqualTo(AgentProviderBrand.Gemini));
        });

        settings.AddProviderPreset(gemini.Id);
        await settings.PendingProbe;
        var saved = AgentRuntimeConfiguration.ReadCustomProviders(config.CustomRuntimeProvidersJson.Value);
        Assert.Multiple(() =>
        {
            Assert.That(saved, Has.Length.EqualTo(1));
            Assert.That(saved[0]!.Id, Is.EqualTo("gemini-cli"));
            Assert.That(saved[0]!.Command, Is.EqualTo("gemini"));
            Assert.That(saved[0]!.Arguments, Is.EqualTo(new[] { "--acp" }));
            Assert.That(settings.ProviderPresets.Value.Any(item => item.Id == "gemini-cli"), Is.False);
            Assert.That(settings.CustomProviders.Value.Single().Brand, Is.EqualTo(AgentProviderBrand.Gemini));
            Assert.That(
                settings.ProviderRows.Any(row => row.Kind == AgentProviderRowKind.Custom && row.Id == "gemini-cli"),
                Is.True
            );
            Assert.That(settings.ProviderRows.Take(2).Select(row => row.Id), Is.EqualTo(new[] { "claude", "codex" }));
        });
    }

    [AvaloniaTest]
    public async Task A_preset_is_added_from_its_button_on_the_settings_page()
    {
        var config = new AiAgentConfig();
        using var viewModel = new AiAgentSettingsPageViewModel(config);
        var settings = viewModel.RuntimeSettings;
        await settings.PendingProbe;
        Assert.Multiple(() =>
        {
            // The list has what this PC can use; a preset whose CLI is not found waits under adding a provider.
            Assert.That(settings.ProviderRows.Where(row => row.IsPreset).All(row => row.IsAvailable), Is.True);
            Assert.That(settings.InstallableProviderRows.All(row => row.IsPreset && !row.IsAvailable), Is.True);
            Assert.That(
                settings.ProviderRows.Concat(settings.InstallableProviderRows).Count(row => row.IsPreset),
                Is.EqualTo(AgentProviderPresets.All.Count)
            );
        });

        var page = new AiAgentSettingsPage { DataContext = viewModel };
        var window = new Window
        {
            Content = page,
            Width = 780,
            Height = 860,
            RequestedThemeVariant = ThemeVariant.Dark,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            var addProvider = page.FindControl<OptionsDisplayItem>("RuntimeAddProvider")!;
            addProvider.ContentTransition = null;
            addProvider.IsExpanded = true;
            HeadlessTestHelpers.Render(3);
            page.FindControl<ItemsControl>("RuntimeProviderList")!.BringIntoView();
            HeadlessTestHelpers.Render(3);
            HeadlessCapture.SaveIfRequested(page, "ai-agent-settings", "provider-presets");

            // Gemini CLI is in either list, by whether this PC has it.
            Button add = page.GetVisualDescendants()
                .OfType<Button>()
                .First(button =>
                    Equals(button.Content, SettingsStrings.AiAgents_RuntimeProviderAdd)
                    && button.DataContext is AgentProviderRow { Kind: AgentProviderRowKind.Preset, Id: "gemini-cli" }
                );
            add.BringIntoView();
            HeadlessTestHelpers.Render(3);

            HeadlessTestHelpers.Click(add);
            await viewModel.RuntimeSettings.PendingProbe;
            var saved = AgentRuntimeConfiguration.ReadCustomProviders(config.CustomRuntimeProvidersJson.Value);
            Assert.Multiple(() =>
            {
                Assert.That(saved.Single()!.Id, Is.EqualTo("gemini-cli"));
                Assert.That(saved.Single()!.Command, Is.EqualTo("gemini"));
                Assert.That(saved.Single()!.Arguments, Is.EqualTo(new[] { "--acp" }));
                Assert.That(
                    viewModel.RuntimeSettings.ProviderPresets.Value.Any(item => item.Id == "gemini-cli"),
                    Is.False
                );
            });

            HeadlessTestHelpers.Render(3);
            page.GetVisualDescendants()
                .OfType<Button>()
                .First(button =>
                    button.DataContext is AgentProviderRow { Kind: AgentProviderRowKind.Preset, Id: "mistral-vibe" }
                )
                .BringIntoView();
            HeadlessTestHelpers.Render(3);
            HeadlessCapture.SaveIfRequested(page, "ai-agent-settings", "provider-presets-all");
            page.FindControl<StackPanel>("RuntimeAddByCommand")!.BringIntoView();
            HeadlessTestHelpers.Render(3);
            HeadlessCapture.SaveIfRequested(page, "ai-agent-settings", "add-by-command");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task A_builtin_executable_override_shows_in_its_row_and_resets_from_the_menu()
    {
        string missing = Path.Combine(BeutlHomeIsolation.CurrentHome!, "claude-custom");
        var config = new AiAgentConfig { ClaudeCodeExecutablePath = { Value = missing } };
        using var viewModel = new AiAgentSettingsPageViewModel(config);
        var settings = viewModel.RuntimeSettings;
        await settings.PendingProbe;
        var page = new AiAgentSettingsPage { DataContext = viewModel };
        var window = new Window
        {
            Content = page,
            Width = 780,
            Height = 860,
            RequestedThemeVariant = ThemeVariant.Dark,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            AgentProviderRow claude = settings.ProviderRows.Single(row => row.Id == "claude");
            Assert.Multiple(() =>
            {
                // A path the user chose that is not there is reported as missing, not as something to install.
                Assert.That(claude.StateLabel, Is.EqualTo(SettingsStrings.AiAgents_RuntimeNotFound));
                Assert.That(claude.Detail, Is.EqualTo(missing));
                Assert.That(claude.HasInstallCommand, Is.False);
            });

            FAMenuFlyout menu = OpenRowMenu(page, "claude");
            HeadlessCapture.SaveIfRequested(window, "ai-agent-settings", "provider-menu");
            Assert.That(
                VisibleItems(menu),
                Is.EqualTo(
                    new[]
                    {
                        SettingsStrings.AiAgents_RuntimeChooseExecutable,
                        SettingsStrings.AiAgents_RuntimeUseDetectedExecutable,
                    }
                )
            );
            ClickMenuItem(menu, SettingsStrings.AiAgents_RuntimeUseDetectedExecutable);
            await settings.PendingProbe;
            HeadlessTestHelpers.Render(3);

            Assert.Multiple(() =>
            {
                Assert.That(config.ClaudeCodeExecutablePath.Value, Is.Empty);
                Assert.That(claude.HasExecutableOverride, Is.False);
                Assert.That(claude.StateLabel, Is.Not.EqualTo(SettingsStrings.AiAgents_RuntimeNotFound));
            });
            menu = OpenRowMenu(page, "claude");
            Assert.That(VisibleItems(menu), Is.EqualTo(new[] { SettingsStrings.AiAgents_RuntimeChooseExecutable }));
            menu.Hide();
        }
        finally
        {
            window.Close();
        }
    }

    private static Button RowMenuButton(Control page, string id) =>
        page.GetVisualDescendants()
            .OfType<Button>()
            .Single(button =>
                button.IsEffectivelyVisible
                && button.Flyout is FAMenuFlyout
                && button.DataContext is AgentProviderRow row
                && row.Id == id
            );

    private static FAMenuFlyout OpenRowMenu(Control page, string id)
    {
        Button more = RowMenuButton(page, id);
        more.BringIntoView();
        HeadlessTestHelpers.Render(3);
        HeadlessTestHelpers.Click(more);
        HeadlessTestHelpers.Render(3);
        var menu = (FAMenuFlyout)more.Flyout!;
        Assert.That(menu.IsOpen, Is.True, $"The menu of {id} did not open.");
        return menu;
    }

    private static string[] VisibleItems(FAMenuFlyout menu) =>
        menu.Items.OfType<FAMenuFlyoutItem>().Where(item => item.IsVisible).Select(item => item.Text ?? "").ToArray();

    private static void ClickMenuItem(FAMenuFlyout menu, string text)
    {
        FAMenuFlyoutItem item = menu.Items.OfType<FAMenuFlyoutItem>().Single(item => item.Text == text);
        Assert.That(item.IsVisible && item.IsEnabled, Is.True);
        HeadlessTestHelpers.Click(item, move: true, ticks: 3);
        Assert.That(menu.IsOpen, Is.False);
    }

    private static void ClickRowMenuItem(Control page, string id, string text) =>
        ClickMenuItem(OpenRowMenu(page, id), text);

    [AvaloniaTest]
    public async Task Custom_providers_validate_and_round_trip_arguments_and_existing_options()
    {
        const string original =
            """[{"id":"existing","displayName":"Existing","command":"acp","arguments":[],"environment":{"FLAG":"on"},"permissionModes":{"supervised":"interactive"}}]""";
        var config = new AiAgentConfig { CustomRuntimeProvidersJson = { Value = original } };
        using var viewModel = new AiAgentSettingsPageViewModel(config);
        var settings = viewModel.RuntimeSettings;
        settings.AddProvider.Execute();
        Assert.That(settings.NewProvider.Error.Value, Is.EqualTo(SettingsStrings.AiAgents_RuntimeRequiredFields));
        Assert.That(config.CustomRuntimeProvidersJson.Value, Is.EqualTo(original));
        settings.NewProvider.Name.Value = " Local agent ";
        settings.NewProvider.Command.Value = Environment.ProcessPath!;
        settings.NewProvider.Arguments.Value = "serve\r\n\r\nfile with spaces\n--stdio";
        settings.AddProvider.Execute();
        await settings.PendingProbe;
        var saved = AgentRuntimeConfiguration.ReadCustomProviders(config.CustomRuntimeProvidersJson.Value);
        Assert.Multiple(() =>
        {
            Assert.That(settings.NewProvider.Error.Value, Is.Empty);
            Assert.That(settings.NewProvider.Command.Value, Is.Empty, "The form is ready for the next one.");
            Assert.That(saved[0]!.Environment!["FLAG"], Is.EqualTo("on"));
            Assert.That(saved[0]!.PermissionModes![AgentPermissionMode.Supervised], Is.EqualTo("interactive"));
            Assert.That(saved[1]!.Id, Is.EqualTo("local-agent"));
            Assert.That(saved[1]!.DisplayName, Is.EqualTo("Local agent"));
            Assert.That(saved[1]!.Arguments, Is.EqualTo(new[] { "serve", "file with spaces", "--stdio" }));
            Assert.That(
                settings.CustomProviders.Value.Single(item => item.Id == "local-agent").Status,
                Does.Contain(Environment.ProcessPath)
            );
        });

        config.CustomRuntimeProvidersJson.Value = "{";
        settings.NewProvider.Command.Value = "acp";
        settings.AddProvider.Execute();
        Assert.That(settings.CustomProvidersError.Value, Is.EqualTo(SettingsStrings.AiAgents_RuntimeInvalidProviders));
        Assert.That(config.CustomRuntimeProvidersJson.Value, Is.EqualTo("{"));
    }

    // Threads keep the ID of their provider, so it is made once, from the name, and is nobody else's.
    [AvaloniaTest]
    [TestCase("Codex", "acp", "codex-2")]
    [TestCase("Existing", "acp", "existing-2")]
    [TestCase("Gemini CLI", "acp", "gemini-cli-2")]
    [TestCase("Gemini CLI", "gemini", "gemini-cli")]
    [TestCase("編集", "/opt/tools/my-agent.exe", "my-agent")]
    [TestCase("", "/opt/tools/my-agent", "my-agent")]
    public void A_provider_added_by_command_gets_an_id_of_its_own(string name, string command, string expected)
    {
        var config = new AiAgentConfig
        {
            CustomRuntimeProvidersJson = { Value = """[{"id":"existing","displayName":"Existing","command":"acp"}]""" },
        };
        using var viewModel = new AiAgentSettingsPageViewModel(config);
        AgentProviderForm form = viewModel.RuntimeSettings.NewProvider;
        form.Name.Value = name;
        form.Command.Value = command;
        viewModel.RuntimeSettings.AddProvider.Execute();

        var added = AgentRuntimeConfiguration.ReadCustomProviders(config.CustomRuntimeProvidersJson.Value)[1]!;
        Assert.That(added.Id, Is.EqualTo(expected));
        Assert.That(added.DisplayName, Is.EqualTo(name.Length > 0 ? name : "my-agent"));
    }

    [AvaloniaTest]
    public async Task A_provider_added_by_command_is_edited_in_its_row()
    {
        const string original =
            """[{"id":"mine","displayName":"Mine","command":"acp-edit","arguments":["serve"],"environment":{"FLAG":"on"}}]""";
        var config = new AiAgentConfig { CustomRuntimeProvidersJson = { Value = original } };
        using var viewModel = new AiAgentSettingsPageViewModel(config);
        var settings = viewModel.RuntimeSettings;
        await settings.PendingProbe;
        var page = new AiAgentSettingsPage { DataContext = viewModel };
        var window = new Window
        {
            Content = page,
            Width = 780,
            Height = 1000,
            RequestedThemeVariant = ThemeVariant.Dark,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            AgentProviderRow row = settings.ProviderRows.Single(row => row.Id == "mine");
            Assert.That(
                VisibleItems(OpenRowMenu(page, "mine")),
                Is.EqualTo(new[] { SettingsStrings.AiAgents_RuntimeEdit, SettingsStrings.AiAgents_RuntimeRemove })
            );
            ClickMenuItem((FAMenuFlyout)RowMenuButton(page, "mine").Flyout!, SettingsStrings.AiAgents_RuntimeEdit);
            HeadlessTestHelpers.Render(3);
            Assert.That(
                (row.Form!.Name.Value, row.Form.Command.Value, row.Form.Arguments.Value),
                Is.EqualTo(("Mine", "acp-edit", "serve"))
            );

            row.Form.Command.Value = " ";
            HeadlessTestHelpers.Click(RowButton(page, row, Strings.Save));
            Assert.That(row.Form!.Error.Value, Is.EqualTo(SettingsStrings.AiAgents_RuntimeRequiredFields));
            Assert.That(config.CustomRuntimeProvidersJson.Value, Is.EqualTo(original));
            HeadlessTestHelpers.Click(RowButton(page, row, Strings.Cancel));
            Assert.That(row.IsEditing, Is.False);

            ClickRowMenuItem(page, "mine", SettingsStrings.AiAgents_RuntimeEdit);
            HeadlessTestHelpers.Render(3);
            row.Form!.Name.Value = "Renamed";
            row.Form.Command.Value = "acp-other";
            row.Form.Arguments.Value = "serve\n--stdio";
            HeadlessTestHelpers.Click(RowButton(page, row, Strings.Save));
            await settings.PendingProbe;

            var saved = AgentRuntimeConfiguration
                .ReadCustomProviders(config.CustomRuntimeProvidersJson.Value)
                .Single()!;
            Assert.Multiple(() =>
            {
                Assert.That((saved.Id, saved.DisplayName, saved.Command), Is.EqualTo(("mine", "Renamed", "acp-other")));
                Assert.That(saved.Arguments, Is.EqualTo(new[] { "serve", "--stdio" }));
                Assert.That(saved.Environment!["FLAG"], Is.EqualTo("on"), "What the form does not show stays.");
                Assert.That(row.IsEditing, Is.False);
                Assert.That(settings.ProviderRows, Does.Contain(row));
                Assert.That(row.DisplayName, Is.EqualTo("Renamed"));
            });
        }
        finally
        {
            window.Close();
        }

        static Button RowButton(Control page, AgentProviderRow row, string text)
        {
            Button button = page.GetVisualDescendants()
                .OfType<Button>()
                .Single(button =>
                    button.IsEffectivelyVisible && button.DataContext == row && Equals(button.Content, text)
                );
            button.BringIntoView();
            HeadlessTestHelpers.Render(3);
            return button;
        }
    }

    // The CLI is there and starts, but no turn would run before the user signs in or updates it.
    [AvaloniaTest]
    [Platform(Exclude = "Win")]
    public async Task A_cli_that_is_signed_out_or_too_old_shows_the_command_that_gets_it_ready()
    {
        string answer = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"signed-in-{Guid.NewGuid():N}");
        var config = new AiAgentConfig
        {
            ClaudeCodeExecutablePath =
            {
                Value = Cli("claude", "[ \"$1\" = auth ] && exit 1; echo '2.0.9 (Claude Code)'"),
            },
            CodexExecutablePath =
            {
                Value = Cli("codex", $"[ \"$1\" != login ] || [ -f '{answer}' ] || exit 1; echo 'codex-cli 9.9.9'"),
            },
        };
        using var viewModel = new AiAgentSettingsPageViewModel(config);
        var settings = viewModel.RuntimeSettings;
        await settings.PendingProbe;
        AgentProviderRow claude = settings.ProviderRows.Single(row => row.Id == "claude");
        AgentProviderRow codex = settings.ProviderRows.Single(row => row.Id == "codex");
        Assert.Multiple(() =>
        {
            // One that is too old is updated first, whether it is signed in or not.
            Assert.That(claude.StateLabel, Is.EqualTo(SettingsStrings.AiAgents_RuntimeStateOutdated));
            Assert.That(claude.TerminalCommand, Is.EqualTo("claude update"));
            Assert.That(codex.StateLabel, Is.EqualTo(SettingsStrings.AiAgents_RuntimeStateSignIn));
            Assert.That(codex.TerminalCommand, Is.EqualTo("codex login"));
            Assert.That(codex.NeedsAction && codex.IsAvailable, Is.True);
        });

        File.WriteAllText(answer, "");
        settings.RecheckProviders.Execute();
        await settings.PendingProbe;
        Assert.Multiple(() =>
        {
            Assert.That(codex.StateLabel, Is.EqualTo(AgentStrings.ProviderAvailable));
            Assert.That(codex.HasTerminalCommand, Is.False);
        });

        static string Cli(string name, string body)
        {
            string path = Path.Combine(
                Directory
                    .CreateDirectory(Path.Combine(BeutlHomeIsolation.CurrentHome!, $"cli-{Guid.NewGuid():N}"))
                    .FullName,
                name
            );
            File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return path;
        }
    }

    private static AgentProviderChoice Choice(AgentProviderDescriptor provider, bool isAvailable = true) =>
        new(provider, isAvailable, null, null);

    [AvaloniaTest]
    public async Task The_default_model_is_chosen_with_its_provider_and_effort()
    {
        var config = new AiAgentConfig();
        using var model = new AgentDefaultModelViewModel(config, runtime: null);
        AgentProviderChoice claude = Choice(AgentProviderDescriptor.ClaudeCode, isAvailable: false);
        AgentProviderChoice codex = Choice(AgentProviderDescriptor.Codex);

        await model.SetProvidersAsync(
            [claude with { IsAvailable = false }, codex with { IsAvailable = false }],
            isProbed: true
        );
        string nobody = model.Description;
        await model.SetProvidersAsync([claude, codex], isProbed: true);
        Assert.Multiple(() =>
        {
            Assert.That(nobody, Is.EqualTo(SettingsStrings.AiAgents_DefaultModel_NoProvider));
            Assert.That(model.Label, Is.EqualTo(SettingsStrings.AiAgents_RuntimeAuto));
            // It is the first provider that is there, not the first in the list.
            Assert.That(
                model.Description,
                Is.EqualTo(string.Format(SettingsStrings.AiAgents_DefaultModel_Automatic, "Codex"))
            );
            Assert.That(model.ModelRows[0].IsAutomatic && model.ModelRows[0].IsSelected, Is.True);
            Assert.That(model.ModelEfforts, Is.Empty);
            Assert.That(model.EffortHint, Is.EqualTo(SettingsStrings.AiAgents_DefaultModel_EffortHint));
        });

        await model.BrowseModelsAsync(claude);
        AgentModelRow opus = model.ModelRows.First(row => row.Model.Id == "opus");
        await model.ChooseModelAsync(opus);
        Assert.That((config.DefaultRuntimeProviderId.Value, config.DefaultModel.Value), Is.EqualTo(("claude", "opus")));
        await model.ChooseEffortAsync(model.ModelEfforts.First(row => row.Value == "high"));
        Assert.Multiple(() =>
        {
            Assert.That(config.DefaultReasoningEffort.Value, Is.EqualTo("high"));
            Assert.That(model.Label, Is.EqualTo(opus.Model.ShortName));
            Assert.That(model.ReasoningEffortLabel, Is.EqualTo(AgentStrings.EffortHigh));
            Assert.That(model.Brand, Is.EqualTo(AgentProviderBrand.ClaudeCode));
        });

        // The effort was the other model's. A model that is not in the list is chosen by its name.
        model.ModelSearch = "my-own-model";
        await model.ChooseModelAsync(model.ModelRows.Single());
        Assert.That((config.DefaultModel.Value, config.DefaultReasoningEffort.Value), Is.EqualTo(("my-own-model", "")));

        await model.OpenAsync();
        await model.ChooseModelAsync(model.ModelRows[0]);
        Assert.That(
            (config.DefaultRuntimeProviderId.Value, config.DefaultModel.Value, model.IsAutomatic),
            Is.EqualTo(("", "", true))
        );
    }

    [AvaloniaTest]
    public async Task An_edited_provider_is_asked_for_its_models_again()
    {
        var bridge = new AgentTabTestBridge
        {
            ModelCatalog = request =>
                [new AgentModelDescriptor(request.Arguments![0], request.Arguments[0], "", request.ProviderId, [])],
        };
        await using var runtime = new AgentRuntimeManager(
            bridge,
            new AgentThreadStore(BeutlHomeIsolation.CurrentHome!),
            new AgentBinaryLocator(probeVersions: false)
        );
        using var model = new AgentDefaultModelViewModel(new AiAgentConfig(), runtime);

        string[] first = await OpenWithAsync("first"),
            edited = await OpenWithAsync("edited");

        Assert.That((first, edited), Is.EqualTo((new[] { "first" }, new[] { "edited" })));

        async Task<string[]> OpenWithAsync(string argument)
        {
            var provider = new AgentProviderDescriptor(
                "local",
                AgentProviderKind.Acp,
                "Local agent",
                Environment.ProcessPath!,
                [argument]
            );
            await model.SetProvidersAsync([Choice(provider)], isProbed: true);
            await model.OpenAsync();
            // The rows that leave the model open have no ID.
            return [.. model.ModelRows.Select(row => row.Model.Id).Where(id => id.Length > 0)];
        }
    }

    [AvaloniaTest]
    public async Task The_model_button_opens_the_picker_of_the_agent_tab()
    {
        var config = new AiAgentConfig();
        using var viewModel = new AiAgentSettingsPageViewModel(config);
        var settings = viewModel.RuntimeSettings;
        await settings.PendingProbe;
        // Whatever this PC has.
        await settings.DefaultModel.SetProvidersAsync(
            [Choice(AgentProviderDescriptor.ClaudeCode), Choice(AgentProviderDescriptor.Codex)],
            isProbed: true
        );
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
            var button = page.FindControl<DropDownButton>("DefaultModel")!;
            button.BringIntoView();
            HeadlessTestHelpers.Render(3);
            HeadlessTestHelpers.Click(button);
            HeadlessTestHelpers.Render(3);
            var picker = page.FindControl<AgentModelPickerView>("DefaultModelPicker")!;
            Assert.Multiple(() =>
            {
                Assert.That(button.Flyout!.IsOpen, Is.True);
                Assert.That(picker.FindControl<TextBox>("ModelSearchBox")!.IsFocused, Is.True);
                // The page is where providers are set up, and it has the permission mode in a row of its own.
                Assert.That(picker.FindControl<Button>("SetUpProvidersButton")!.IsVisible, Is.False);
                Assert.That(picker.Footer, Is.Null);
            });
            HeadlessCapture.SaveIfRequested(window, "ai-agent-settings", "default-model");

            var rows = picker.FindControl<ListBox>("ModelRows")!;
            AgentModelRow sonnet = settings.DefaultModel.ModelRows.First(row => row.Model.Id == "sonnet");
            HeadlessTestHelpers.Click(rows.ContainerFromItem(sonnet)!, move: true, ticks: 3);
            Assert.That(
                (config.DefaultRuntimeProviderId.Value, config.DefaultModel.Value),
                Is.EqualTo(("claude", "sonnet"))
            );
            button.Flyout!.Hide();
            HeadlessTestHelpers.Render(3);
            Assert.That(
                button.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text),
                Does.Contain(sonnet.Model.ShortName)
            );
        }
        finally
        {
            window.Close();
        }
    }
}
