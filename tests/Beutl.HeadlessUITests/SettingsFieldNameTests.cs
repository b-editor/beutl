using System.Globalization;
using System.Reactive.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.PreviewSettingsTab.ViewModels;
using Beutl.Editor.Components.PreviewSettingsTab.Views;
using Beutl.Editor.VersionControl;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Dialogs;
using Beutl.Views.Dialogs;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

// The settings of a scene, of the preview and of a new project have the names inside their fields, whose length changes with
// the language. A name that is too long for half a row has a row of its own, and one that is too long even for that is in a
// tooltip.
[NonParallelizable]
[TestFixture]
public sealed class SettingsFieldNameTests
{
    [AvaloniaTest]
    public async Task The_scene_settings_show_their_names_in_every_language()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("scene-settings-names");
        await InEveryLanguageAsync(culture =>
        {
            using var model = new ScenePanelViewModel(editor, editor.Scene, Observable.Return(true));
            AssertNames(new ScenePanelView { DataContext = model }, "scene", culture);
            return Task.CompletedTask;
        });
    }

    [AvaloniaTest]
    public async Task The_preview_settings_show_their_names_in_every_language()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("preview-settings-names");
        await InEveryLanguageAsync(culture =>
        {
            using var model = new PreviewSettingsTabViewModel(editor);
            AssertNames(new PreviewSettingsTabView { DataContext = model }, "preview", culture);
            return Task.CompletedTask;
        });
    }

    [AvaloniaTest]
    public async Task The_new_project_dialog_shows_its_names_whole_in_every_language()
    {
        string location = TestShell.NewWorkspace("projects");
        await InEveryLanguageAsync(async culture =>
        {
            var window = new Window { Width = 1200, Height = 800 };
            window.Show();
            var dialog = new CreateNewProject
            {
                DataContext = new CreateNewProjectViewModel(
                    TestShell.Project, new NoGit(), TestShell.Configuration, location, null, savedLayouts: [], windowWidth: 1200),
            };
            Task<FAContentDialogResult> shown = dialog.ShowAsync(window);
            try
            {
                await HeadlessTestHelpers.WaitUntilAsync(() =>
                {
                    HeadlessTestHelpers.Render();
                    return Names(dialog).Length == 6;
                }, message: "The dialog did not show its fields.");
                HeadlessCapture.SaveIfRequested(window, nameof(SettingsFieldNameTests), $"dialog-{culture.Name}");
                Assert.That(Names(dialog).Where(IsCut).Select(name => name.Text), Is.Empty, culture.Name);
            }
            finally
            {
                dialog.Hide();
                await shown;
                window.Close();
            }
        });
    }

    private static async Task InEveryLanguageAsync(Func<CultureInfo, Task> act)
    {
        CultureInfo previous = CultureInfo.CurrentUICulture;
        try
        {
            foreach (CultureInfo culture in LocalizeService.Instance.SupportedCultures())
            {
                CultureInfo.CurrentUICulture = culture;
                await act(culture);
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    private static void AssertNames(Control view, string capture, CultureInfo culture)
    {
        // As wide as the panels at the sides of the window are at first.
        var window = new Window { Content = view, Width = 379, Height = 900 };
        window.Show();
        try
        {
            HeadlessTestHelpers.Render(3);
            HeadlessCapture.SaveIfRequested(window, nameof(SettingsFieldNameTests), $"{capture}-{culture.Name}");
            Assert.That(Names(view), Is.Not.Empty);
            Assert.Multiple(() =>
            {
                foreach (TextBlock name in Names(view).Where(IsCut))
                {
                    Assert.That(name.FindAncestorOfType<PropertyFieldPanel>()!.Bounds.Width, Is.GreaterThan(window.Width / 2),
                        $"{culture.Name}: {name.Text} is cut in half a row.");
                    Assert.That(name.FindAncestorOfType<PropertyEditor>()?.HeaderTooltip ?? ToolTip.GetTip(name) as string,
                        Does.StartWith(name.Text!), $"{culture.Name}: {name.Text} is not in the tooltip.");
                }
            });
        }
        finally
        {
            window.Close();
        }
    }

    private static TextBlock[] Names(Visual view)
        => [.. view.GetVisualDescendants().OfType<PropertyFieldPanel>().Select(field => field.Children.FirstOrDefault()).OfType<TextBlock>()
            .Where(name => name.IsEffectivelyVisible)];

    private static bool IsCut(TextBlock name) => name.TextLayout.TextLines.Any(line => line.HasCollapsed);

    private sealed class NoGit : IProjectVersionControlInitializer
    {
        public Task<GitAvailability> GetAvailabilityAsync(CancellationToken cancellationToken)
            => Task.FromResult(GitAvailability.NotInstalled);

        public Task<bool> InitializeCurrentProjectAsync(Project expectedProject, CancellationToken cancellationToken)
            => Task.FromResult(false);

        public INewProjectVersionControlSetup BeginNewProject()
            => throw new InvalidOperationException("Git is not available.");
    }
}
