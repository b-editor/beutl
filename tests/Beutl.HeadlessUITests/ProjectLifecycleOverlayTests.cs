using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Language;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.Views;

namespace Beutl.HeadlessUITests;

// Asserts arranged layout, visibility and hit testing only; it reads back no pixels.
[TestFixture, NonParallelizable]
public sealed class ProjectLifecycleOverlayTests
{
    [AvaloniaTest]
    public async Task Lifecycle_activity_replaces_the_editor_area_with_progress_until_it_ends()
    {
        await TestReset.ResetShellAsync();
        var mainView = new MainView { DataContext = TestShell.MainViewModel };
        var window = new Window { Width = 1000, Height = 700 };
        IDisposable? creating = null;
        IDisposable? closing = null;
        try
        {
            // Attached after the window opens, so the shell's window-opened setup, which needs the real
            // app, does not run.
            window.Show();
            window.Content = mainView;
            HeadlessTestHelpers.Render();
            Border overlay = mainView.FindControl<Border>("ProjectLifecycleOverlay")!;
            TextBlock title = mainView.FindControl<TextBlock>("ProjectLifecycleTitle")!;
            TextBlock message = mainView.FindControl<TextBlock>("ProjectLifecycleMessage")!;
            EditorHostFallback fallback = mainView.GetVisualDescendants().OfType<EditorHostFallback>().Single();
            // The hidden overlay has no layout yet; the start page fills the same editor area.
            Point center = fallback
                .TranslatePoint(new Point(fallback.Bounds.Width / 2, fallback.Bounds.Height / 2), window)!
                .Value;

            Assert.Multiple(() =>
            {
                Assert.That(overlay.IsVisible, Is.False);
                Assert.That(fallback.IsEffectivelyVisible, Is.True);
                Assert.That(fallback.IsEffectivelyEnabled, Is.True);
            });

            creating = TestShell.Editor.BeginLifecycleActivity(ProjectLifecycleActivity.CreatingProject);
            HeadlessTestHelpers.Render();
            IInputElement? hitWhileCreating = await WaitForHitAsync(window, center, overlay);

            Assert.Multiple(() =>
            {
                Assert.That(overlay.IsEffectivelyVisible, Is.True);
                Assert.That(title.Text, Is.EqualTo(MessageStrings.CreatingProject));
                Assert.That(message.Text, Is.EqualTo(MessageStrings.CreatingProjectWithVersionControlMessage));
                Assert.That(fallback.IsEffectivelyEnabled, Is.False);
                Assert.That(IsWithin(hitWhileCreating, overlay), Is.True, Describe(hitWhileCreating));
            });

            // Creating a project first closes the open one, so the later activity is shown on top.
            closing = TestShell.Editor.BeginLifecycleActivity(ProjectLifecycleActivity.ClosingProject);
            HeadlessTestHelpers.Render();
            Assert.That(title.Text, Is.EqualTo(MessageStrings.ClosingProject));

            closing.Dispose();
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(overlay.IsEffectivelyVisible, Is.True);
                Assert.That(title.Text, Is.EqualTo(MessageStrings.CreatingProject));
            });

            creating.Dispose();
            HeadlessTestHelpers.Render();
            IInputElement? hitAfterwards = await WaitForHitAsync(window, center, fallback);
            Assert.Multiple(() =>
            {
                Assert.That(overlay.IsVisible, Is.False);
                Assert.That(fallback.IsEffectivelyEnabled, Is.True);
                Assert.That(IsWithin(hitAfterwards, fallback), Is.True, Describe(hitAfterwards));
            });
        }
        finally
        {
            closing?.Dispose();
            creating?.Dispose();
            window.Close();
            mainView.DataContext = null;
            HeadlessTestHelpers.Settle();
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Git_activity_shows_progress_in_place_of_the_editor_area(bool applyingPull)
    {
        await TestReset.ResetShellAsync();
        var mainView = new MainView { DataContext = TestShell.MainViewModel };
        var window = new Window { Width = 1000, Height = 700 };
        IDisposable? activity = null;
        try
        {
            window.Show();
            window.Content = mainView;
            HeadlessTestHelpers.Render();
            Border overlay = mainView.FindControl<Border>("ProjectLifecycleOverlay")!;
            TextBlock title = mainView.FindControl<TextBlock>("ProjectLifecycleTitle")!;
            TextBlock message = mainView.FindControl<TextBlock>("ProjectLifecycleMessage")!;
            // Enabling needs an open project, but the test app cannot show an editor (EditorHostView needs the real
            // app), so the hidden editor host is checked alongside the start page.
            EditorHostView editorHost = mainView.GetVisualDescendants().OfType<EditorHostView>().Single();
            EditorHostFallback fallback = mainView.GetVisualDescendants().OfType<EditorHostFallback>().Single();
            Assert.That(editorHost.IsEnabled, Is.True);

            activity = TestShell.Editor.BeginLifecycleActivity(
                applyingPull ? ProjectLifecycleActivity.ApplyingPull : ProjectLifecycleActivity.EnablingVersionControl
            );
            HeadlessTestHelpers.Render();

            Assert.Multiple(() =>
            {
                Assert.That(overlay.IsEffectivelyVisible, Is.True);
                Assert.That(
                    title.Text,
                    Is.EqualTo(applyingPull ? Strings.VersionControl : MessageStrings.EnablingVersionControl)
                );
                Assert.That(
                    message.Text,
                    Is.EqualTo(
                        applyingPull
                            ? Strings.VersionControl_ApplyingPull
                            : MessageStrings.EnablingVersionControlMessage
                    )
                );
                Assert.That(editorHost.IsEnabled, Is.False);
                Assert.That(fallback.IsEffectivelyEnabled, Is.False);
            });

            if (applyingPull)
            {
                HeadlessCapture.SaveIfRequested(overlay, nameof(ProjectLifecycleOverlayTests), "pull-applying");
            }

            activity.Dispose();
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(overlay.IsVisible, Is.False);
                Assert.That(editorHost.IsEnabled, Is.True);
                Assert.That(fallback.IsEffectivelyEnabled, Is.True);
            });
        }
        finally
        {
            activity?.Dispose();
            window.Close();
            mainView.DataContext = null;
            HeadlessTestHelpers.Settle();
            await TestReset.ResetShellAsync();
        }
    }

    // Selecting a project that is not loaded, as the sidebar does after an idle unload, reads it from its file. The
    // editor area shows that instead of going blank once the previous project is deactivated.
    [AvaloniaTest]
    public async Task Reading_a_project_to_activate_it_shows_progress_in_place_of_the_editor_area()
    {
        await TestReset.ResetShellAsync();
        string first = await CreateClosedProjectAsync("opening-first");
        string second = await CreateClosedProjectAsync("opening-second");
        string failing = await CreateClosedProjectAsync("opening-failing");
        Assert.That(await TestShell.Project.EnsureSessionAsync(first), Is.Not.Null);
        HeadlessTestHelpers.Settle();

        var mainView = new MainView { DataContext = TestShell.MainViewModel };
        var window = new Window { Width = 1000, Height = 700 };
        var whileDeactivating = new List<(ProjectLifecycleActivity Activity, string? Title)>();
        var whileOpening = new List<ProjectLifecycleActivity>();
        bool rejectOpening = false;
        bool captured = false;
        Func<ProjectService.ProjectCloseContext, CancellationToken, Task> deactivating = (context, _) =>
        {
            if (context.Kind == ProjectService.ProjectCloseKind.Deactivate)
            {
                HeadlessTestHelpers.Render();
                TextBlock title = mainView.FindControl<TextBlock>("ProjectLifecycleTitle")!;
                whileDeactivating.Add((TestShell.Editor.LifecycleActivity.Value, title.Text));
                if (!captured)
                {
                    captured = true;
                    HeadlessCapture.SaveIfRequested(mainView, nameof(ProjectLifecycleOverlayTests), "opening-project");
                }
            }

            return Task.CompletedTask;
        };
        Func<Project, Task> opened = project =>
        {
            whileOpening.Add(TestShell.Editor.LifecycleActivity.Value);
            return rejectOpening && project.Uri!.LocalPath != first
                ? throw new InvalidOperationException("Activation failed.")
                : Task.CompletedTask;
        };
        TestShell.Project.ClosingPreparing += deactivating;
        TestShell.Project.Opened += opened;
        try
        {
            window.Show();
            window.Content = mainView;
            HeadlessTestHelpers.Render();
            Border overlay = mainView.FindControl<Border>("ProjectLifecycleOverlay")!;
            Assert.That(overlay.IsVisible, Is.False);

            Assert.That(await TestShell.Project.EnsureSessionAsync(second), Is.Not.Null);
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(
                    whileDeactivating,
                    Is.EqualTo(
                        new[] { (ProjectLifecycleActivity.OpeningProject, (string?)MessageStrings.OpeningProject) }
                    ),
                    "The progress covers the editor area before the previous project goes."
                );
                Assert.That(whileOpening, Is.EqualTo(new[] { ProjectLifecycleActivity.OpeningProject }));
                Assert.That(TestShell.Editor.LifecycleActivity.Value, Is.EqualTo(ProjectLifecycleActivity.None));
                Assert.That(overlay.IsVisible, Is.False);
            });

            // Activating a project that is loaded already reads nothing, so the editor area stays as it is.
            whileDeactivating.Clear();
            whileOpening.Clear();
            Assert.That(await TestShell.Project.EnsureSessionAsync(first), Is.Not.Null);
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(
                    whileDeactivating.Select(seen => seen.Activity),
                    Is.EqualTo(new[] { ProjectLifecycleActivity.None })
                );
                Assert.That(whileOpening, Is.EqualTo(new[] { ProjectLifecycleActivity.None }));
            });

            // A project that fails to open gives the editor area back to the project restored in its place.
            rejectOpening = true;
            Assert.That(await TestShell.Project.EnsureSessionAsync(failing), Is.Null);
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(TestShell.Project.Sessions.ActiveSession.Value?.IsAt(first), Is.True);
                Assert.That(TestShell.Editor.LifecycleActivity.Value, Is.EqualTo(ProjectLifecycleActivity.None));
                Assert.That(overlay.IsVisible, Is.False);
            });
        }
        finally
        {
            TestShell.Project.ClosingPreparing -= deactivating;
            TestShell.Project.Opened -= opened;
            window.Close();
            mainView.DataContext = null;
            HeadlessTestHelpers.Settle();
            await TestReset.ResetShellAsync();
        }
    }

    // Creates a project and closes it again, so it has to be read from its file to open.
    private static async Task<string> CreateClosedProjectAsync(string name)
    {
        Project project = (
            await TestShell.Project.CreateProject(
                320,
                180,
                new Rational(30),
                44100,
                name,
                TestShell.NewWorkspace($"lifecycle-overlay-{name}")
            )
        )!;
        HeadlessTestHelpers.Settle();
        string file = project.Uri!.LocalPath;
        Assert.That(
            await TestShell.Project.TryCloseProjectAsync(project, ProjectService.ProjectCloseIntent.SaveChanges),
            Is.True
        );
        HeadlessTestHelpers.Settle();
        return file;
    }

    [AvaloniaTest]
    public void Lifecycle_activity_can_end_from_a_worker_thread()
    {
        var editorService = new EditorService(
            new Beutl.Api.Services.ExtensionProvider(TestShell.Configuration.ExtensionConfig),
            TestShell.MainViewModel.AppServices,
            TestShell.Sessions
        );
        IDisposable activity = editorService.BeginLifecycleActivity(ProjectLifecycleActivity.ClosingProject);
        Assert.That(editorService.LifecycleActivity.Value, Is.EqualTo(ProjectLifecycleActivity.ClosingProject));

        Task.Run(activity.Dispose).GetAwaiter().GetResult();
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(editorService.LifecycleActivity.Value, Is.EqualTo(ProjectLifecycleActivity.None));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                editorService.BeginLifecycleActivity(ProjectLifecycleActivity.None)
            );
        });
    }

    // Hit testing reads the composition tree, which follows a visibility change only after a layout pass
    // and a later render update, so keep rendering until it catches up or the wait runs out.
    private static async Task<IInputElement?> WaitForHitAsync(Window window, Point point, Visual expected)
    {
        var timeout = Stopwatch.StartNew();
        while (true)
        {
            window.UpdateLayout();
            HeadlessTestHelpers.Render();
            IInputElement? hit = window.InputHitTest(point);
            if (IsWithin(hit, expected) || timeout.Elapsed > TimeSpan.FromSeconds(5))
            {
                return hit;
            }

            await Task.Delay(10);
        }
    }

    private static string Describe(IInputElement? element)
    {
        return element is null
            ? "Nothing was hit."
            : $"Hit {element.GetType().Name} named '{(element as Control)?.Name}'.";
    }

    private static bool IsWithin(IInputElement? element, Visual ancestor)
    {
        return element is Visual visual
            && (ReferenceEquals(visual, ancestor) || visual.GetVisualAncestors().Contains(ancestor));
    }
}
