using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Beutl.Configuration;
using Beutl.Language;
using Beutl.Services;
using Beutl.Services.StartupTasks;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.Logging.Abstractions;

namespace Beutl.HeadlessUITests;

// The prompt after a crash, and the projects it offers to open again (#5307).
[TestFixture, NonParallelizable]
public sealed class CrashRecoveryTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    private string[] _oldWindowProjects = [];
    private string? _oldLastOpened;

    private static ViewConfig ViewConfig => TestShell.Configuration.ViewConfig;

    // A test writes the list of the windows' projects as a crash leaves it, which the windows it opens keep.
    [SetUp]
    public void KeepSettings() =>
        (_oldWindowProjects, _oldLastOpened) = (
            [.. ViewConfig.WindowProjectFiles],
            ViewConfig.LastOpenedProjectFile.Value
        );

    [TearDown]
    public void PutSettingsBack()
    {
        ViewConfig.WindowProjectFiles.Replace(_oldWindowProjects);
        ViewConfig.LastOpenedProjectFile.Value = _oldLastOpened;
    }

    // A project file that exists, which is all the prompt looks at.
    internal static string WriteFile(string name)
    {
        string file = Path.Combine(TestShell.NewWorkspace($"crash-recovery-{Guid.NewGuid():N}"), name);
        File.WriteAllText(file, "{}");
        return file;
    }

    // Runs the prompt after a crash, answering it with what answer does to its boxes, and returns what it showed.
    private static async Task<(CrashRecoveryPromptTask Prompt, Prompt? Shown)> RunAsync(
        ViewConfig configuration,
        Action<Prompt>? answer = null,
        bool crashed = true
    )
    {
        Prompt? shown = null;
        var prompt = new CrashRecoveryPromptTask(
            configuration,
            () => crashed,
            dialog =>
            {
                shown = new Prompt(dialog);
                answer?.Invoke(shown);
                return Task.CompletedTask;
            }
        );
        await prompt.Task.WaitAsync(s_timeout);
        return (prompt, shown);
    }

    [AvaloniaTest]
    public async Task Without_a_crash_nothing_is_asked()
    {
        var configuration = new ViewConfig { LastOpenedProjectFile = { Value = WriteFile("quiet.bep") } };

        (CrashRecoveryPromptTask prompt, Prompt? shown) = await RunAsync(configuration, crashed: false);

        Assert.Multiple(() =>
        {
            Assert.That(shown, Is.Null);
            Assert.That(prompt.RestoreLastProject, Is.False);
            Assert.That(prompt.IsRestrictedMode, Is.False);
        });
    }

    // With one window the prompt is what it was before there were several.
    [AvaloniaTest]
    public async Task The_one_project_remembered_is_offered_and_kept_as_before()
    {
        string file = WriteFile("single.bep");
        var configuration = new ViewConfig { LastOpenedProjectFile = { Value = file } };

        (CrashRecoveryPromptTask prompt, Prompt? shown) = await RunAsync(configuration);

        Assert.Multiple(() =>
        {
            Assert.That(shown!.Description, Is.EqualTo(MessageStrings.CrashRecoveryDescription));
            Assert.That(
                shown.RestoreTexts,
                Is.EqualTo(new[] { string.Format(MessageStrings.CrashRecoveryRestoreOption, "single.bep") })
            );
            Assert.That(shown.Restore.Single().IsChecked, Is.True);
            Assert.That(shown.RestrictedMode.IsChecked, Is.False);
            Assert.That(prompt.RestoreLastProject, Is.True);
            Assert.That(prompt.LastProjectFile, Is.EqualTo(file));
            Assert.That(configuration.LastOpenedProjectFile.Value, Is.EqualTo(file));
        });
    }

    [AvaloniaTest]
    public async Task Declining_the_one_project_forgets_it()
    {
        string file = WriteFile("declined.bep");
        var configuration = new ViewConfig { LastOpenedProjectFile = { Value = file } };

        (CrashRecoveryPromptTask prompt, _) = await RunAsync(configuration, shown =>
        {
            shown.Restore.Single().IsChecked = false;
            shown.RestrictedMode.IsChecked = true;
        });

        Assert.Multiple(() =>
        {
            Assert.That(prompt.RestoreLastProject, Is.False);
            Assert.That(prompt.IsRestrictedMode, Is.True);
            Assert.That(configuration.LastOpenedProjectFile.Value, Is.Null);
        });
    }

    // The prompt still offers the restricted mode, which does not depend on a project.
    [AvaloniaTest]
    public async Task A_project_that_is_gone_is_not_offered()
    {
        string file = Path.Combine(TestShell.NewWorkspace($"crash-recovery-{Guid.NewGuid():N}"), "gone.bep");
        var configuration = new ViewConfig { LastOpenedProjectFile = { Value = file } };

        (CrashRecoveryPromptTask prompt, Prompt? shown) = await RunAsync(configuration);

        Assert.Multiple(() =>
        {
            Assert.That(shown!.Restore, Is.Empty);
            Assert.That(prompt.RestoreLastProject, Is.False);
            Assert.That(prompt.LastProjectFile, Is.Null);
        });
    }

    // A crash ends every window. The next start offers each project that a window showed, and opens the first in the window
    // that is there and each other one in a window of its own beside it.
    [AvaloniaTest]
    public async Task After_a_crash_with_two_windows_each_project_comes_back_in_a_window_of_its_own()
    {
        string first = TwoMainWindows.WriteProject("crash-first"),
            second = TwoMainWindows.WriteProject("crash-second");
        string[] remembered;
        await using (ShownMainWindows before = await ShownMainWindows.StartAsync(2))
        {
            await TwoMainWindows.OpenProjectAsync(before[0], first);
            await TwoMainWindows.OpenProjectAsync(before[1], second);
            // The window opened last is the one the user was in last.
            Assert.That(ViewConfig.WindowProjectFiles, Is.EqualTo(new[] { first, second }));
            // What the handler of an unhandled exception saves before the process ends.
            remembered = [.. ViewConfig.WindowProjectFiles];
        }

        ViewConfig.WindowProjectFiles.Replace(remembered);
        await using ShownMainWindows after = await ShownMainWindows.StartAsync(1);
        Assert.That(ViewConfig.WindowProjectFiles, Is.EqualTo(remembered), "Opening a window forgets nothing.");

        (CrashRecoveryPromptTask prompt, Prompt? shown) = await RunAsync(ViewConfig);
        Assert.Multiple(() =>
        {
            Assert.That(
                shown!.RestoreTexts,
                Is.EqualTo(
                    new[]
                    {
                        string.Format(MessageStrings.CrashRecoveryRestoreOption, "crash-first.bep"),
                        string.Format(MessageStrings.CrashRecoveryRestoreOption, "crash-second.bep"),
                    }
                )
            );
            Assert.That(prompt.ProjectFilesToRestore, Is.EqualTo(remembered));
            Assert.That(prompt.LastProjectFile, Is.EqualTo(first));
        });

        MainViewModel existing = after[0];
        string[]? whileRestoring = null;
        await RestoreLastProjectTask
            .RestoreAsync(
                prompt.ProjectFilesToRestore,
                existing.ProjectService,
                () => after.Runtime.IsOpen(existing),
                // What the startup of the application is given. The first project is open by then, and the second one waits.
                () =>
                {
                    whileRestoring = [.. ViewConfig.WindowProjectFiles];
                    return after.Runtime.OpenWindowBeside(existing) is { } opened
                        ? after.Adopt(opened).ProjectService
                        : null;
                },
                NullLogger.Instance
            )
            .WaitAsync(s_timeout);
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(after.Runtime.LastUsedWindow, Is.Not.SameAs(existing));
            MainViewModel opened = after.Runtime.LastUsedWindow!;
            Assert.That(after.Windows.Find(opened), Is.Not.Null.And.Not.SameAs(after.Windows.Find(existing)));
            Assert.That(FileOf(existing), Is.EqualTo(first));
            Assert.That(FileOf(opened), Is.EqualTo(second));
            Assert.That(existing.ProjectService.Sessions.Sessions, Has.Count.EqualTo(1));
            Assert.That(opened.ProjectService.Sessions.Sessions, Has.Count.EqualTo(1));
            Assert.That(ViewConfig.WindowProjectFiles, Is.EqualTo(remembered));
            Assert.That(whileRestoring, Is.EqualTo(remembered), "A crash while the second one opens would lose it.");
        });
    }

    // A closed window's project is not offered after a crash, and an ordinary end of Beutl leaves nothing to offer.
    [AvaloniaTest]
    public async Task Closing_a_window_forgets_its_project_and_closing_the_last_one_forgets_them_all()
    {
        string first = TwoMainWindows.WriteProject("closed-first"),
            second = TwoMainWindows.WriteProject("closed-second");
        string background = TwoMainWindows.WriteProject("closed-background");
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2);
        MainViewModel kept = windows[0],
            closed = windows[1];
        await TwoMainWindows.OpenProjectAsync(kept, first);
        // A project in the background of a window is not one it shows.
        await TwoMainWindows.OpenProjectAsync(closed, background);
        await TwoMainWindows.OpenProjectAsync(closed, second);
        Assert.That(ViewConfig.WindowProjectFiles, Is.EqualTo(new[] { first, second }));

        await windows.CloseAsync(closed);
        Assert.That(ViewConfig.WindowProjectFiles, Is.EqualTo(new[] { first }));

        await windows.CloseAsync(kept);
        await windows.WaitForAsync("exit");
        Assert.That(ViewConfig.WindowProjectFiles, Is.Empty);
    }

    [AvaloniaTest]
    public async Task A_shown_project_that_is_renamed_is_remembered_under_its_new_name()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        string kept = TwoMainWindows.WriteProject("rename-kept"),
            renamed = TwoMainWindows.WriteProject("rename-before");
        await TwoMainWindows.OpenProjectAsync(windows.First, kept);
        await TwoMainWindows.OpenProjectAsync(windows.Second, renamed);
        Assert.That(ViewConfig.WindowProjectFiles, Is.EquivalentTo(new[] { kept, renamed }));

        windows.Second.ProjectDiskRename.ConfirmAsync = dialog =>
        {
            ((Panel)dialog.Content!).Children.OfType<TextBox>().Single().Text = "rename-after";
            return Task.FromResult(FAContentDialogResult.Primary);
        };
        string? newFile = await windows.Second.ProjectDiskRename.RenameAsync(renamed).WaitAsync(s_timeout);
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(newFile, Is.Not.Null);
            Assert.That(FileOf(windows.Second), Is.EqualTo(newFile));
            Assert.That(ViewConfig.WindowProjectFiles, Is.EquivalentTo(new[] { kept, newFile }));
        });
    }

    // As LastOpenedProjectFile is, a project remembered from before a crash is followed while no window shows it yet.
    [AvaloniaTest]
    public async Task A_remembered_project_that_is_renamed_while_closed_is_remembered_under_its_new_name()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        string other = TwoMainWindows.WriteProject("closed-other"),
            renamed = TwoMainWindows.WriteProject("closed-before");
        ViewConfig.WindowProjectFiles.Replace([renamed, other]);

        windows.First.ProjectDiskRename.ConfirmAsync = dialog =>
        {
            ((Panel)dialog.Content!).Children.OfType<TextBox>().Single().Text = "closed-after";
            return Task.FromResult(FAContentDialogResult.Primary);
        };
        string? newFile = await windows.First.ProjectDiskRename.RenameAsync(renamed).WaitAsync(s_timeout);

        Assert.That(newFile, Is.Not.Null);
        Assert.That(ViewConfig.WindowProjectFiles, Is.EqualTo(new[] { newFile, other }));
    }

    [AvaloniaTest]
    public async Task A_shown_project_that_is_deleted_is_forgotten()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        string kept = TwoMainWindows.WriteProject("delete-kept"),
            deleted = TwoMainWindows.WriteProject("delete-gone");
        await TwoMainWindows.OpenProjectAsync(windows.First, kept);
        ProjectSession session = await TwoMainWindows.OpenProjectAsync(windows.Second, deleted);

        ProjectService projects = windows.Second.ProjectService;
        windows.Second.ProjectDiskDeletion.ConfirmAsync = _ => Task.FromResult(FAContentDialogResult.Primary);
        await windows
            .Second.ProjectDiskDeletion.DeleteAsync(deleted, () =>
                projects.TryCloseProjectAsync(session.Project, ProjectService.ProjectCloseIntent.DiscardChanges)
            )
            .WaitAsync(s_timeout);
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(deleted), Is.False);
            Assert.That(ViewConfig.WindowProjectFiles, Is.EqualTo(new[] { kept }));
        });
    }

    // With none of the projects of the windows left, the one project remembered as before is offered, if it is there.
    [AvaloniaTest]
    public async Task Projects_that_are_gone_are_not_offered()
    {
        string kept = WriteFile("kept.bep"),
            gone = Path.Combine(Path.GetDirectoryName(kept)!, "gone.bep");
        var configuration = new ViewConfig
        {
            WindowProjectFiles = { gone, kept },
            LastOpenedProjectFile = { Value = gone },
        };
        (CrashRecoveryPromptTask prompt, Prompt? shown) = await RunAsync(configuration);
        Assert.Multiple(() =>
        {
            Assert.That(
                shown!.RestoreTexts,
                Is.EqualTo(new[] { string.Format(MessageStrings.CrashRecoveryRestoreOption, "kept.bep") })
            );
            Assert.That(prompt.ProjectFilesToRestore, Is.EqualTo(new[] { kept }));
        });

        configuration = new ViewConfig { WindowProjectFiles = { gone }, LastOpenedProjectFile = { Value = kept } };
        (prompt, _) = await RunAsync(configuration);
        Assert.That(prompt.ProjectFilesToRestore, Is.EqualTo(new[] { kept }), "The one project remembered as before.");

        configuration = new ViewConfig { WindowProjectFiles = { gone }, LastOpenedProjectFile = { Value = gone } };
        (prompt, shown) = await RunAsync(configuration);
        Assert.Multiple(() =>
        {
            Assert.That(shown!.Restore, Is.Empty);
            Assert.That(prompt.RestoreLastProject, Is.False);
            Assert.That(prompt.ProjectFilesToRestore, Is.Empty);
        });
    }

    // A project left out of the prompt opens in no window and is not offered after the next crash.
    [AvaloniaTest]
    public async Task A_project_left_out_is_forgotten_and_the_others_come_back()
    {
        string first = WriteFile("first.bep"),
            second = WriteFile("second.bep");
        var configuration = new ViewConfig
        {
            WindowProjectFiles = { first, second },
            LastOpenedProjectFile = { Value = second },
        };

        (CrashRecoveryPromptTask prompt, _) = await RunAsync(configuration, shown =>
            shown.Restore[1].IsChecked = false
        );

        Assert.Multiple(() =>
        {
            Assert.That(prompt.RestoreLastProject, Is.True);
            Assert.That(prompt.ProjectFilesToRestore, Is.EqualTo(new[] { first }));
            Assert.That(configuration.WindowProjectFiles, Is.EqualTo(new[] { first }));
            Assert.That(configuration.LastOpenedProjectFile.Value, Is.Null);
        });
    }

    private static string? FileOf(MainViewModel window) => window.ProjectService.Sessions.ActiveSession.Value?.FilePath;

    // The boxes of the prompt: one for each project it offers, then the one for the restricted mode.
    private sealed class Prompt(FAContentDialog dialog)
    {
        private Panel Content => (Panel)dialog.Content!;

        public string? Description => Content.Children.OfType<TextBlock>().First().Text;

        public CheckBox RestrictedMode =>
            Content
                .Children.OfType<CheckBox>()
                .Single(box => Equals(box.Content, MessageStrings.CrashRecoveryRestrictedModeOption));

        public CheckBox[] Restore => [.. Content.Children.OfType<CheckBox>().Where(box => box != RestrictedMode)];

        public string?[] RestoreTexts => [.. Restore.Select(static box => box.Content as string)];
    }
}
