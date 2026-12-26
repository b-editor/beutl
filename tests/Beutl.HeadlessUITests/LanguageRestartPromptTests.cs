using System.Diagnostics;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Api.Services;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Language;
using Beutl.Pages.SettingsPages;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels.SettingsPages;
using NuGet.Packaging.Core;
using NuGet.Versioning;

namespace Beutl.HeadlessUITests;

[TestFixture]
[NonParallelizable]
public sealed class LanguageRestartPromptTests
{
    [AvaloniaTest, SetUICulture("en-US")]
    public void Changing_language_shows_inline_restart_prompt_in_the_selected_language()
    {
        CultureInfo english = CultureInfo.GetCultureInfo("en-US");
        CultureInfo japanese = CultureInfo.GetCultureInfo("ja-JP");
        var config = new ViewConfig { UICulture = { Value = english } };

        using var viewModel = new ViewSettingsPageViewModel(
            config,
            restartApp: () => Task.FromResult(true),
            promptsRestartOnLanguageChange: true,
            runningCulture: english
        );
        var page = new ViewSettingsPage { DataContext = viewModel };
        using var host = new ControlHost(
            new Window
            {
                Width = 900,
                Height = 700,
                Content = page,
                RequestedThemeVariant = ThemeVariant.Dark,
            }
        );

        OptionsDisplayItem restartItem = page.FindControl<OptionsDisplayItem>("LanguageRestartItem")!;
        Assert.That(restartItem.IsVisible, Is.False);

        viewModel.SelectedLanguage.Value = japanese;
        HeadlessTestHelpers.Render(3);
        HeadlessCapture.SaveIfRequested(host.Window, nameof(LanguageRestartPromptTests), "language-restart-inline");

        string expectedMessage;
        string expectedButton;
        CultureInfo previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = japanese;
            expectedMessage = string.Format(japanese, SettingsStrings.Language_RestartMessage, japanese.NativeName);
            expectedButton = Strings.Restart;
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }

        Button restartButton = page.GetVisualDescendants()
            .OfType<Button>()
            .Single(b => b.Name == "RestartForLanguageButton");

        Assert.Multiple(() =>
        {
            Assert.That(CultureInfo.CurrentUICulture, Is.EqualTo(english));
            Assert.That(config.UICulture.Value, Is.EqualTo(japanese));
            Assert.That(restartItem.IsVisible, Is.True);
            Assert.That(restartItem.Header, Is.EqualTo(expectedMessage));
            Assert.That(restartButton.Content, Is.EqualTo(expectedButton));
        });

        // Switching back to the running language hides the inline prompt.
        viewModel.SelectedLanguage.Value = english;
        HeadlessTestHelpers.Render(2);
        Assert.That(restartItem.IsVisible, Is.False);
    }

    [AvaloniaTest, SetUICulture("en-US")]
    public async Task Clicking_restart_button_closes_window_and_restarts()
    {
        CultureInfo english = CultureInfo.GetCultureInfo("en-US");
        CultureInfo japanese = CultureInfo.GetCultureInfo("ja-JP");
        var config = new ViewConfig { UICulture = { Value = english } };
        var events = new List<string>();

        using var viewModel = new ViewSettingsPageViewModel(
            config,
            restartApp: () =>
            {
                events.Add("restart");
                return Task.FromResult(true);
            },
            promptsRestartOnLanguageChange: true,
            runningCulture: english
        );
        var page = new ViewSettingsPage { DataContext = viewModel };
        using var host = new ControlHost(page, 900, 700);
        host.Window.Closed += (_, _) => events.Add("window-closed");

        viewModel.SelectedLanguage.Value = japanese;
        HeadlessTestHelpers.Render(2);

        Button restartButton = page.GetVisualDescendants()
            .OfType<Button>()
            .Single(b => b.Name == "RestartForLanguageButton");
        restartButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await HeadlessTestHelpers.WaitUntilAsync(() => events.Contains("restart"));

        Assert.That(events, Is.EqualTo(new[] { "window-closed", "restart" }));
    }

    [AvaloniaTest, SetUICulture("en-US")]
    public void Editing_another_environment_does_not_show_restart_prompt()
    {
        CultureInfo english = CultureInfo.GetCultureInfo("en-US");
        CultureInfo japanese = CultureInfo.GetCultureInfo("ja-JP");
        var config = new ViewConfig { UICulture = { Value = english } };

        using var viewModel = new ViewSettingsPageViewModel(
            config,
            restartApp: null,
            promptsRestartOnLanguageChange: false,
            runningCulture: english
        );

        viewModel.SelectedLanguage.Value = japanese;

        Assert.Multiple(() =>
        {
            Assert.That(config.UICulture.Value, Is.EqualTo(japanese));
            Assert.That(viewModel.IsLanguageRestartPromptVisible.Value, Is.False);
        });
    }

    [Test]
    public void Direct_relaunch_handoff_uses_relaunch_flag_when_no_package_changes_are_queued()
    {
        var queue = new PackageChangesQueue(
            Path.Combine(Path.GetTempPath(), "beutl-relaunch-" + Guid.NewGuid().ToString("N"), "packageChanges.json")
        );

        ProcessStartInfo? startInfo = AppRuntime.CreateHandoffStartInfo(
            queue,
            restart: true,
            "session",
            relaunchDirectly: true,
            processId: 12345
        );

        Assert.Multiple(() =>
        {
            Assert.That(startInfo, Is.Not.Null);
            Assert.That(startInfo!.ArgumentList, Does.Contain("--relaunch"));
            Assert.That(startInfo.ArgumentList, Is.SupersetOf(new[] { "--wait-pid", "12345" }));
            Assert.That(startInfo.ArgumentList, Does.Not.Contain("--restart"));
        });
    }

    [Test]
    public void Direct_relaunch_handoff_is_skipped_when_an_update_installer_already_started()
    {
        var queue = new PackageChangesQueue(
            Path.Combine(Path.GetTempPath(), "beutl-relaunch-" + Guid.NewGuid().ToString("N"), "packageChanges.json")
        );

        ProcessStartInfo? startInfo = AppRuntime.CreateHandoffStartInfo(
            queue,
            restart: true,
            "session",
            relaunchDirectly: true,
            processId: 12345,
            updateStarted: true
        );

        Assert.That(startInfo, Is.Null);
    }

    [Test]
    public void Direct_relaunch_handoff_falls_back_to_package_tools_when_package_changes_are_queued()
    {
        string directory = Path.Combine(Path.GetTempPath(), "beutl-relaunch-" + Guid.NewGuid().ToString("N"));
        var queue = new PackageChangesQueue(Path.Combine(directory, "packageChanges.json"));
        try
        {
            queue.UninstallQueue(new PackageIdentity("Beutl.RelaunchTest", NuGetVersion.Parse("1.0.0")));

            ProcessStartInfo? startInfo = AppRuntime.CreateHandoffStartInfo(
                queue,
                restart: true,
                "session",
                relaunchDirectly: true,
                processId: 12345
            );

            Assert.Multiple(() =>
            {
                Assert.That(startInfo, Is.Not.Null);
                Assert.That(startInfo!.ArgumentList, Does.Contain("--restart"));
                Assert.That(startInfo.ArgumentList, Does.Not.Contain("--relaunch"));
            });
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }
}
