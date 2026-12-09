using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Beutl.Configuration;
using Beutl.Language;
using Beutl.Services.StartupTasks;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

// The prompt after a crash, and the projects it offers to open again (#5307).
[TestFixture, NonParallelizable]
public sealed class CrashRecoveryTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    // A project file that exists, which is all the prompt looks at.
    private static string WriteFile(string name)
    {
        string file = Path.Combine(TestShell.NewWorkspace($"crash-recovery-{Guid.NewGuid():N}"), name);
        File.WriteAllText(file, "{}");
        return file;
    }

    // Runs the prompt after a crash, answering it with what answer does to its boxes, and returns what it showed.
    private static async Task<(CrashRecoveryPromptTask Prompt, Prompt? Shown)> RunAsync(
        ViewConfig configuration, Action<Prompt>? answer = null, bool crashed = true)
    {
        Prompt? shown = null;
        var prompt = new CrashRecoveryPromptTask(configuration, () => crashed, dialog =>
        {
            shown = new Prompt(dialog);
            answer?.Invoke(shown);
            return Task.CompletedTask;
        });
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
            Assert.That(shown.RestoreTexts, Is.EqualTo(new[] { string.Format(MessageStrings.CrashRecoveryRestoreOption, "single.bep") }));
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

    // The boxes of the prompt: one for each project it offers, then the one for the restricted mode.
    private sealed class Prompt(FAContentDialog dialog)
    {
        private Panel Content => (Panel)dialog.Content!;

        public string? Description => Content.Children.OfType<TextBlock>().First().Text;

        public CheckBox RestrictedMode
            => Content.Children.OfType<CheckBox>().Single(box => Equals(box.Content, MessageStrings.CrashRecoveryRestrictedModeOption));

        public CheckBox[] Restore => [.. Content.Children.OfType<CheckBox>().Where(box => box != RestrictedMode)];

        public string?[] RestoreTexts => [.. Restore.Select(static box => box.Content as string)];
    }
}
