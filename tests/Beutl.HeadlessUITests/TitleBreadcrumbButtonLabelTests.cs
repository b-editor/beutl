using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Testing.Headless;
using Beutl.Views;

namespace Beutl.HeadlessUITests;

// The button by each scene in the title bar's list closes its tab, or in a project takes the scene out of the project.
// Its icon alone does not say which, so its tooltip and accessible name do.
[TestFixture, NonParallelizable]
public sealed class TitleBreadcrumbButtonLabelTests
{
    [TearDown]
    public async Task TearDown() => await TestReset.ResetShellAsync();

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task The_button_by_a_scene_says_whether_it_closes_the_tab_or_removes_the_scene(bool inProject)
    {
        await TestReset.ResetShellAsync();
        if (inProject)
        {
            await TestShell.OpenNewSceneEditorAsync("breadcrumb-labels");
        }
        else
        {
            string sceneFile = Path.Combine(TestShell.NewWorkspace("breadcrumb-labels"), "Solo", "Solo.scene");
            CoreSerializer.StoreToUri(new Scene(320, 180, "Solo"), UriHelper.CreateFromPath(sceneFile));
            TestShell.MainViewModel.MenuBar.OpenFileCore(sceneFile);
            HeadlessTestHelpers.Settle();
        }

        var view = new MainView { DataContext = TestShell.MainViewModel };
        var window = new Window { Width = 1280, Height = 720 };
        try
        {
            window.Show();
            window.Content = view;
            HeadlessTestHelpers.Render();
            TitleBreadcrumbBar breadcrumb = view.GetVisualDescendants().OfType<TitleBreadcrumbBar>().Single();
            var flyout = (Flyout)breadcrumb.FindControl<Button>("FileButton")!.Flyout!;
            flyout.ShowAt(breadcrumb);
            HeadlessTestHelpers.Render();
            var content = (Control)flyout.Content!;
            Button button = content
                .GetVisualDescendants()
                .OfType<Button>()
                .Concat(content.GetLogicalDescendants().OfType<Button>())
                .First(item => ReferenceEquals(item.Command, TestShell.MainViewModel.MenuBar.CloseFileCore));
            string expected = inProject ? Strings.RemoveSceneFromProjectMenu : Strings.CloseTab;

            Assert.Multiple(() =>
            {
                Assert.That(TestShell.MainViewModel.MenuBar.IsProjectOpened.Value, Is.EqualTo(inProject));
                Assert.That(ToolTip.GetTip(button), Is.EqualTo(expected));
                Assert.That(AutomationProperties.GetName(button), Is.EqualTo(expected));
            });
            flyout.Hide();
        }
        finally
        {
            view.DataContext = null;
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }
}
