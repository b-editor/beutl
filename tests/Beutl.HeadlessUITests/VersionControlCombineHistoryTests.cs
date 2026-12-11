using System.Globalization;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Beutl.Editor.Components.VersionControl.Views;
using Beutl.Editor.VersionControl;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using static Beutl.HeadlessUITests.GitTestSupport;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class VersionControlCombineHistoryTests
{
    [AvaloniaTest]
    public async Task Combining_asks_with_the_preview_and_closes_and_reopens_the_project()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false);
        Project project = await git.CreateProjectAsync("version-control-combine", "Combine");
        string projectRoot = Path.GetDirectoryName(project.Uri!.LocalPath)!;
        string first = (await RunGitAsync(git.GitPath, projectRoot, "rev-parse", "HEAD")).Trim();
        for (int index = 0; index < 2; index++)
        {
            await File.WriteAllTextAsync(Path.Combine(projectRoot, "notes.txt"), $"note {index}\n");
            await RunGitAsync(git.GitPath, projectRoot, "add", "notes.txt");
            await RunGitAsync(git.GitPath, projectRoot, "commit", "-m", $"note {index}");
        }

        string picked = (await RunGitAsync(git.GitPath, projectRoot, "rev-parse", "HEAD~1")).Trim();
        Project beforeCombine = TestShell.Project.CurrentProject.Value!;
        Func<Task<CombineHistoryPreview>, CancellationToken, Task<bool>> previous =
            TestShell.VersionControl.ConfirmCombineHistoryAsync;
        CombineHistoryPreview? shown = null;
        int confirmations = 0;
        TestShell.VersionControl.ConfirmCombineHistoryAsync = async (preview, _) =>
        {
            confirmations++;
            shown = await preview;
            return true;
        };
        try
        {
            RemoteOpResult result = await TestShell.VersionControl.CombineHistoryAsync(
                picked,
                progress: null,
                CancellationToken.None);
            HeadlessTestHelpers.Settle();

            string root = (await RunGitAsync(git.GitPath, projectRoot, "rev-list", "--max-parents=0", "HEAD")).Trim();
            string history = await RunGitAsync(git.GitPath, projectRoot, "rev-list", "HEAD");
            string trailer = (await RunGitAsync(
                git.GitPath,
                projectRoot,
                "log",
                "-1",
                $"--format=%(trailers:key={GitCliVersionControlService.CombinedHistoryTrailerKey},valueonly)",
                root)).Trim();
            Assert.Multiple(() =>
            {
                Assert.That(
                    result,
                    Is.TypeOf<RemoteOpResult.Success>(),
                    () => result is RemoteOpResult.Failed failed ? failed.Stderr : result.ToString());
                Assert.That(confirmations, Is.EqualTo(1));
                Assert.That(shown?.CombinedSnapshotCount, Is.EqualTo(2));
                // The project closed for the rewrite and opened again on the same files.
                Assert.That(TestShell.Project.CurrentProject.Value, Is.Not.Null.And.Not.SameAs(beforeCombine));
                Assert.That(trailer, Is.EqualTo(picked));
                Assert.That(history, Does.Not.Contain(first));
                Assert.That(File.ReadAllText(Path.Combine(projectRoot, "notes.txt")), Is.EqualTo("note 1\n"));
            });
        }
        finally
        {
            TestShell.VersionControl.ConfirmCombineHistoryAsync = previous;
        }
    }

    [AvaloniaTest]
    public async Task Declining_the_confirmation_changes_nothing()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false);
        Project project = await git.CreateProjectAsync("version-control-combine-declined", "Combine");
        string projectRoot = Path.GetDirectoryName(project.Uri!.LocalPath)!;
        await File.WriteAllTextAsync(Path.Combine(projectRoot, "notes.txt"), "note\n");
        await RunGitAsync(git.GitPath, projectRoot, "add", "notes.txt");
        await RunGitAsync(git.GitPath, projectRoot, "commit", "-m", "note");
        string head = (await RunGitAsync(git.GitPath, projectRoot, "rev-parse", "HEAD")).Trim();
        Project beforeCombine = TestShell.Project.CurrentProject.Value!;
        Func<Task<CombineHistoryPreview>, CancellationToken, Task<bool>> previous =
            TestShell.VersionControl.ConfirmCombineHistoryAsync;
        TestShell.VersionControl.ConfirmCombineHistoryAsync = (_, _) => Task.FromResult(false);
        try
        {
            RemoteOpResult result = await TestShell.VersionControl.CombineHistoryAsync(
                head,
                progress: null,
                CancellationToken.None);

            await Assert.MultipleAsync(async () =>
            {
                Assert.That(result, Is.EqualTo(new RemoteOpResult.Failed(string.Empty)));
                Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(beforeCombine));
                Assert.That((await RunGitAsync(git.GitPath, projectRoot, "rev-parse", "HEAD")).Trim(), Is.EqualTo(head));
            });
        }
        finally
        {
            TestShell.VersionControl.ConfirmCombineHistoryAsync = previous;
        }
    }

    [AvaloniaTest]
    public async Task The_confirmation_cannot_be_accepted_until_the_preview_is_ready()
    {
        (Window window, Button anchor) = ShowAnchorWindow();
        try
        {
            var flyout = new VersionControlPickerFlyout();
            var details = new TaskCompletionSource<VersionControlConfirmationDetails>();
            Task<bool> confirmation = flyout.ShowPendingConfirmationAsync(
                anchor,
                Strings.VersionControl_CombineHistory,
                Strings.VersionControl_CombineHistoryCalculating,
                details.Task,
                Strings.VersionControl_CombineHistoryConfirm);
            Button accept = GetPickerButton(flyout, "AcceptButton");
            Assert.Multiple(() =>
            {
                Assert.That(accept.IsEnabled, Is.False);
                Assert.That((accept.Content as TextBlock)?.Text, Is.EqualTo(Strings.VersionControl_CombineHistoryConfirm));
                Assert.That(flyout.MessageTextBlock.Text, Is.EqualTo(Strings.VersionControl_CombineHistoryCalculating));
            });

            details.SetResult(new VersionControlConfirmationDetails("ready", CanConfirm: true));
            await HeadlessTestHelpers.WaitUntilAsync(() => accept.IsEnabled);
            Assert.That(flyout.MessageTextBlock.Text, Is.EqualTo("ready"));
            accept.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(await confirmation, Is.True);

            var failing = new TaskCompletionSource<VersionControlConfirmationDetails>();
            Task<bool> failed = flyout.ShowPendingConfirmationAsync(
                anchor,
                Strings.VersionControl_CombineHistory,
                Strings.VersionControl_CombineHistoryCalculating,
                failing.Task);
            failing.SetException(new InvalidOperationException("fetch failed"));
            Assert.That(await failed, Is.False);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [Explicit("Writes artifacts/pr-images for visual review.")]
    public async Task Capture_the_combine_confirmation()
    {
        string? root = FindRepositoryRoot();
        Assert.That(root, Is.Not.Null, "The repository root was not found.");
        string output = Path.Combine(root!, "artifacts", "pr-images");
        Directory.CreateDirectory(output);
        var preview = new CombineHistoryPreview(
            new string('a', 40),
            new DateTimeOffset(2026, 11, 11, 12, 0, 0, TimeSpan.Zero),
            128,
            1_288_490_189,
            ["v0.9", "beta-2"],
            HasChanges: true,
            ResumesPendingPush: false);
        foreach (string culture in new[] { "en-US", "ja-JP" })
        {
            CultureInfo previousCulture = CultureInfo.CurrentCulture;
            CultureInfo previousUiCulture = CultureInfo.CurrentUICulture;
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            (Window window, Button anchor) = ShowAnchorWindow();
            try
            {
                var flyout = new VersionControlPickerFlyout();
                var details = new TaskCompletionSource<VersionControlConfirmationDetails>();
                Task<bool> confirmation = flyout.ShowPendingConfirmationAsync(
                    anchor,
                    Strings.VersionControl_CombineHistory,
                    Strings.VersionControl_CombineHistoryCalculating,
                    details.Task,
                    Strings.VersionControl_CombineHistoryConfirm);
                string suffix = culture == "en-US" ? string.Empty : "-" + culture[..2];
                Capture(flyout, Path.Combine(output, $"combine-history-flyout-calculating{suffix}.png"));
                details.SetResult(new VersionControlConfirmationDetails(
                    VersionControlConfirmationPresenter.FormatCombineHistoryPreview(
                        preview,
                        new DateTimeOffset(2026, 12, 11, 0, 0, 0, TimeSpan.Zero)),
                    CanConfirm: true));
                Button accept = GetPickerButton(flyout, "AcceptButton");
                await HeadlessTestHelpers.WaitUntilAsync(() => accept.IsEnabled);
                Capture(flyout, Path.Combine(output, $"combine-history-flyout{suffix}.png"));
                flyout.Hide();
                Assert.That(await confirmation, Is.False);
            }
            finally
            {
                window.Close();
                CultureInfo.CurrentCulture = previousCulture;
                CultureInfo.CurrentUICulture = previousUiCulture;
            }
        }

        static void Capture(VersionControlPickerFlyout flyout, string path)
        {
            HeadlessTestHelpers.Render(3);
            using WriteableBitmap frame = TopLevel.GetTopLevel(flyout.Presenter)!.CaptureRenderedFrame()
                ?? throw new AssertionException("No headless frame was rendered.");
            frame.Save(path, PngBitmapEncoderOptions.Default);
        }
    }

    private static (Window Window, Button Anchor) ShowAnchorWindow()
    {
        var anchor = new Button
        {
            Content = Strings.VersionControl_CombineHistoryMenu,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Avalonia.Thickness(16),
        };
        var window = new Window { Content = anchor, Width = 420, Height = 400 };
        window.Show();
        HeadlessTestHelpers.Render(3);
        return (window, anchor);
    }

    private static Button GetPickerButton(VersionControlPickerFlyout flyout, string name)
    {
        HeadlessTestHelpers.Render();
        return flyout.Presenter!
            .GetVisualDescendants()
            .OfType<Button>()
            .Single(button => button.Name == name);
    }

    private static string? FindRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory != null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "global.json")))
                return directory.FullName;

            directory = directory.Parent;
        }

        return null;
    }
}
