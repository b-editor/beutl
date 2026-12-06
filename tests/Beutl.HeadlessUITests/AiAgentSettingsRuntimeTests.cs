using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.AgentHost;
using Beutl.Agents;
using Beutl.Configuration;
using Beutl.Controls;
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
            CodexExecutablePath = { Value = Environment.ProcessPath! }
        };
        using var viewModel = new AiAgentSettingsPageViewModel(config);
        var settings = viewModel.RuntimeSettings;
        settings.NewProviderId.Value = "editing-agent";
        settings.NewProviderName.Value = "Editing agent";
        settings.NewProviderCommand.Value = "acp-edit";
        settings.NewProviderArguments.Value = "serve\n--stdio";
        settings.AddProvider.Execute();
        await settings.PendingProbe;

        var page = new AiAgentSettingsPage { DataContext = viewModel };
        var window = new Window { Content = page, Width = 780, Height = 860, RequestedThemeVariant = ThemeVariant.Dark };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            var provider = page.FindControl<ComboBox>("RuntimeDefaultProvider")!;
            var permission = page.FindControl<ComboBox>("RuntimeDefaultPermission")!;
            var model = page.FindControl<TextBox>("RuntimeDefaultModel")!;
            var sendKey = page.FindControl<ComboBox>("RuntimeComposerSendKey")!;
            var sendAction = page.FindControl<ComboBox>("RuntimeSendAction")!;
            Assert.That(((AgentRuntimeProviderOption)provider.SelectedItem!).Id, Is.Empty);
            Assert.That(permission.ItemCount, Is.EqualTo(4));
            Assert.That(((AgentComposerSendKeyOption)sendKey.SelectedItem!).Key, Is.EqualTo(AgentComposerSendKey.Enter));
            Assert.That(sendKey.ItemCount, Is.EqualTo(2));
            Assert.That(((AgentRuntimeSendOption)sendAction.SelectedItem!).Steer, Is.False);
            provider.SelectedItem = settings.ProviderChoices.Value.Single(option => option.Id == "editing-agent");
            permission.SelectedItem = settings.PermissionChoices.Single(option => option.Mode == AgentPermissionMode.Supervised);
            model.Text = "example-model";
            sendKey.SelectedItem = settings.ComposerSendKeys.Single(option => option.Key == AgentComposerSendKey.CtrlEnter);
            sendAction.SelectedItem = settings.SendActions.Single(option => option.Steer);
            HeadlessTestHelpers.Render(3);

            Assert.Multiple(() =>
            {
                Assert.That(config.DefaultRuntimeProviderId.Value, Is.EqualTo("editing-agent"));
                Assert.That(config.DefaultPermissionMode.Value, Is.EqualTo(nameof(AgentPermissionMode.Supervised)));
                Assert.That(config.DefaultModel.Value, Is.EqualTo("example-model"));
                Assert.That(config.ComposerSendKey.Value, Is.EqualTo(AgentComposerSendKey.CtrlEnter));
                Assert.That(config.SteerOnSend.Value, Is.True);
                Assert.That(page.GetVisualDescendants().OfType<OptionsDisplayItem>()
                    .Select(row => row.Header), Does.Contain(SettingsStrings.AiAgents_Scope));
            });
            AgentProviderRow codex = settings.ProviderRows.Single(row => row.Id == "codex");
            AgentProviderRow custom = settings.ProviderRows.Single(row => row.Id == "editing-agent");
            Assert.Multiple(() =>
            {
                // The badge says the state; the line under it says where the CLI is, or what would be run.
                Assert.That(codex.StateLabel, Is.EqualTo(SettingsStrings.AiAgents_RuntimeStateInstalled));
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

            ClickRowMenuItem(page, "editing-agent", SettingsStrings.AiAgents_RuntimeRemove);
            Assert.That(settings.CustomProviders.Value, Is.Empty);
            Assert.That(((AgentRuntimeProviderOption)provider.SelectedItem!).Id, Is.Empty);
        }
        finally
        {
            window.Close();
        }

        config.DefaultRuntimeProviderId.Value = "codex";
        using var restored = new AiAgentSettingsPageViewModel(config);
        Assert.Multiple(() =>
        {
            Assert.That(restored.RuntimeSettings.DefaultProvider.Value!.Id, Is.EqualTo("codex"));
            Assert.That(restored.RuntimeSettings.DefaultPermission.Value!.Mode, Is.EqualTo(AgentPermissionMode.Supervised));
            Assert.That(restored.RuntimeSettings.DefaultModel.Value, Is.EqualTo("example-model"));
            Assert.That(restored.RuntimeSettings.ComposerSendKey.Value!.Key, Is.EqualTo(AgentComposerSendKey.CtrlEnter));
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
        Assert.That(settings.ClaudeCodeStatus.Value, Is.EqualTo(string.Format(SettingsStrings.AiAgents_RuntimeAvailable, path)));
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
        File.WriteAllText(path, $"#!/bin/sh\n[ -f '{runtime}' ] || exit 1\nprintf '%s\\n' '2.1.332 (Claude Code)'\n");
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
            Assert.That(settings.ClaudeCodeStatus.Value,
                Is.EqualTo(string.Format(SettingsStrings.AiAgents_RuntimeAvailableVersion, "2.1.332", path)));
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
            Assert.That(settings.ProviderRows.Any(row => row.Kind == AgentProviderRowKind.Custom && row.Id == "gemini-cli"),
                Is.True);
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
            Assert.That(settings.ProviderRows.Concat(settings.InstallableProviderRows).Count(row => row.IsPreset),
                Is.EqualTo(AgentProviderPresets.All.Count));
        });

        var page = new AiAgentSettingsPage { DataContext = viewModel };
        var window = new Window { Content = page, Width = 780, Height = 860, RequestedThemeVariant = ThemeVariant.Dark };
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
            Button add = page.GetVisualDescendants().OfType<Button>()
                .First(button => Equals(button.Content, SettingsStrings.AiAgents_RuntimeProviderAdd)
                                 && button.DataContext is AgentProviderRow { Kind: AgentProviderRowKind.Preset, Id: "gemini-cli" });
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
                Assert.That(viewModel.RuntimeSettings.ProviderPresets.Value.Any(item => item.Id == "gemini-cli"), Is.False);
            });

            HeadlessTestHelpers.Render(3);
            page.GetVisualDescendants().OfType<Button>()
                .First(button => button.DataContext is AgentProviderRow { Kind: AgentProviderRowKind.Preset, Id: "mistral-vibe" })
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
        var window = new Window { Content = page, Width = 780, Height = 860, RequestedThemeVariant = ThemeVariant.Dark };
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
            Assert.That(VisibleItems(menu), Is.EqualTo(new[]
            {
                SettingsStrings.AiAgents_RuntimeChooseExecutable, SettingsStrings.AiAgents_RuntimeUseDetectedExecutable
            }));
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

    private static Button RowMenuButton(Control page, string id) => page.GetVisualDescendants().OfType<Button>()
        .Single(button => button.IsEffectivelyVisible && button.Flyout is FAMenuFlyout
                          && button.DataContext is AgentProviderRow row && row.Id == id);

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

    private static string[] VisibleItems(FAMenuFlyout menu) => menu.Items.OfType<FAMenuFlyoutItem>()
        .Where(item => item.IsVisible)
        .Select(item => item.Text ?? "")
        .ToArray();

    private static void ClickMenuItem(FAMenuFlyout menu, string text)
    {
        FAMenuFlyoutItem item = menu.Items.OfType<FAMenuFlyoutItem>().Single(item => item.Text == text);
        Assert.That(item.IsVisible && item.IsEnabled, Is.True);
        HeadlessTestHelpers.Click(item, move: true, ticks: 3);
        Assert.That(menu.IsOpen, Is.False);
    }

    private static void ClickRowMenuItem(Control page, string id, string text) => ClickMenuItem(OpenRowMenu(page, id), text);

    [AvaloniaTest]
    public async Task Custom_providers_validate_and_round_trip_arguments_and_existing_options()
    {
        const string original = """[{"id":"existing","displayName":"Existing","command":"acp","arguments":[],"environment":{"FLAG":"on"},"permissionModes":{"supervised":"interactive"}}]""";
        var config = new AiAgentConfig { CustomRuntimeProvidersJson = { Value = original } };
        using var viewModel = new AiAgentSettingsPageViewModel(config);
        var settings = viewModel.RuntimeSettings;
        settings.AddProvider.Execute();
        Assert.That(settings.NewProviderError.Value, Is.EqualTo(SettingsStrings.AiAgents_RuntimeRequiredFields));
        settings.NewProviderName.Value = " Local agent ";
        settings.NewProviderCommand.Value = Environment.ProcessPath!;
        settings.NewProviderArguments.Value = "serve\r\n\r\nfile with spaces\n--stdio";
        foreach (string duplicate in new[] { "codex", "claude", " existing " })
        {
            settings.NewProviderId.Value = duplicate;
            settings.AddProvider.Execute();
            Assert.That(settings.NewProviderError.Value, Is.EqualTo(SettingsStrings.AiAgents_RuntimeDuplicateId));
            Assert.That(config.CustomRuntimeProvidersJson.Value, Is.EqualTo(original));
        }

        settings.NewProviderId.Value = " local ";
        settings.AddProvider.Execute();
        await settings.PendingProbe;
        var saved = AgentRuntimeConfiguration.ReadCustomProviders(config.CustomRuntimeProvidersJson.Value);
        Assert.Multiple(() =>
        {
            Assert.That(settings.NewProviderError.Value, Is.Empty);
            Assert.That(saved[0]!.Environment!["FLAG"], Is.EqualTo("on"));
            Assert.That(saved[0]!.PermissionModes![AgentPermissionMode.Supervised], Is.EqualTo("interactive"));
            Assert.That(saved[1]!.Id, Is.EqualTo("local"));
            Assert.That(saved[1]!.DisplayName, Is.EqualTo("Local agent"));
            Assert.That(saved[1]!.Arguments, Is.EqualTo(new[] { "serve", "file with spaces", "--stdio" }));
            Assert.That(settings.CustomProviders.Value.Single(item => item.Id == "local").Status,
                Does.Contain(Environment.ProcessPath));
        });

        config.CustomRuntimeProvidersJson.Value = "{";
        settings.AddProvider.Execute();
        Assert.That(settings.CustomProvidersError.Value, Is.EqualTo(SettingsStrings.AiAgents_RuntimeInvalidProviders));
        Assert.That(config.CustomRuntimeProvidersJson.Value, Is.EqualTo("{"));
    }
}
