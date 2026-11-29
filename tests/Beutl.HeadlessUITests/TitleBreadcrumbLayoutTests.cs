using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Controls.Styling.Themes;
using Beutl.Testing.Headless;
using Beutl.Views;

namespace Beutl.HeadlessUITests;

// Guards the title-bar breadcrumb in narrow windows: it trims the project name first and then the scene, hides below
// a minimum width, and never runs under the buttons at the right end of the title bar.
[TestFixture, NonParallelizable]
public sealed class TitleBreadcrumbLayoutTests
{
    private const string ProjectName = "Product launch with a rather long name";

    [SetUp]
    public async Task SetUp()
    {
        await TestReset.ResetShellAsync();
        await TestShell.OpenNewSceneEditorAsync(ProjectName);
    }

    [TearDown]
    public async Task TearDown()
    {
        MainView.UseMacOSTitleBarForTesting = null;
        await TestReset.ResetShellAsync();
    }

    private static bool IsTrimmed(TextBlock text) => text.TextLayout.TextLines.Any(line => line.HasCollapsed);

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void The_breadcrumb_trims_the_project_then_the_scene_and_never_reaches_the_buttons(bool macOS)
    {
        MainView.UseMacOSTitleBarForTesting = macOS;
        var view = new MainView { DataContext = TestShell.MainViewModel };
        var window = new Window { Width = 1280, Height = 720 };
        try
        {
            window.Show();
            window.Content = view;
            HeadlessTestHelpers.Render();
            Control titlebar = view.FindControl<Control>("Titlebar")!;
            Control actions = view.FindControl<Control>("TitlebarActions")!;
            TitleBreadcrumbBar breadcrumb = view.GetVisualDescendants().OfType<TitleBreadcrumbBar>().Single();
            TextBlock project = breadcrumb.FindControl<TextBlock>("ProjectNameText")!;
            Button scene = breadcrumb.FindControl<Button>("FileButton")!;
            TextBlock sceneText = breadcrumb.FindControl<TextBlock>("FileNameText")!;
            TitleBreadcrumbPanel panel = breadcrumb.GetVisualDescendants().OfType<TitleBreadcrumbPanel>().Single();
            double Left(Control control) => control.TranslatePoint(default, titlebar)!.Value.X;
            // A leaving child is arranged past the panel's right edge, where the panel clips it away.
            bool Shows(Control control) => control.Bounds.Width > 0 && control.Bounds.X < panel.Bounds.Width;

            Assert.Multiple(() =>
            {
                Assert.That(project.Text, Is.EqualTo($"{ProjectName}.bep"));
                Assert.That(sceneText.Text, Is.EqualTo($"{ProjectName}.scene"));
                Assert.That(IsTrimmed(project), Is.False, "Wide, the breadcrumb shows both names whole.");
                Assert.That(IsTrimmed(sceneText), Is.False);
            });

            var seen = new HashSet<string>();
            for (double width = 1280; width >= 240; width -= 8)
            {
                window.Width = width;
                HeadlessTestHelpers.Render();
                bool showsProject = Shows(project);
                bool showsScene = Shows(scene);
                string state = !showsScene ? "hidden"
                    : IsTrimmed(sceneText) ? "scene trimmed"
                    : !showsProject ? "project hidden"
                    : IsTrimmed(project) ? "project trimmed"
                    : "whole";
                seen.Add(state);

                Assert.Multiple(() =>
                {
                    if (showsScene)
                    {
                        Assert.That(Left(scene) + scene.Bounds.Width, Is.LessThanOrEqualTo(Left(actions)),
                            $"At {width}, the scene stays clear of the buttons.");
                        // The minimum is the slot the panel gives out. The left-aligned button inside it shrinks to the
                        // glyphs its trimmed text kept, which can fall a glyph short of the slot.
                        Rect slot = LayoutInformation.GetPreviousArrangeBounds(scene)!.Value;
                        Assert.That(slot.Width, Is.GreaterThanOrEqualTo(TitleBreadcrumbPanel.MinimumSceneWidth),
                            $"At {width}, the scene gets at least its minimum.");
                        Assert.That(scene.Bounds.Right, Is.LessThanOrEqualTo(slot.Right), $"At {width}, the scene stays in its slot.");
                    }

                    if (!showsProject)
                    {
                        Control separator = panel.Children[1];
                        Assert.That(separator.Bounds.X, Is.GreaterThanOrEqualTo(panel.Bounds.Width),
                            $"At {width}, the separator leaves wholly past the clip with the project name.");
                        Assert.That(separator.Bounds.Width, Is.GreaterThan(0),
                            "An empty rectangle would let the icon draw half of itself inside the clip.");
                    }

                    if (showsProject)
                    {
                        Assert.That(showsScene, Is.True, $"At {width}, the project name leaves before the scene.");
                        Assert.That(IsTrimmed(sceneText), Is.False, $"At {width}, the project name trims before the scene.");
                        Assert.That(LayoutInformation.GetPreviousArrangeBounds(project)!.Value.Width,
                            Is.GreaterThanOrEqualTo(TitleBreadcrumbPanel.MinimumProjectWidth));
                    }

                    if (macOS)
                    {
                        Assert.That(Left(view.FindControl<Control>("ProjectListToggle")!), Is.EqualTo(80),
                            "The traffic lights keep their corner.");
                    }
                });
            }

            Assert.That(seen, Is.EquivalentTo(new[] { "whole", "project trimmed", "project hidden", "scene trimmed", "hidden" }),
                "Narrowing the window passes through every step.");

            window.Width = 1280;
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(IsTrimmed(project), Is.False, "Wide again, the breadcrumb comes back whole.");
                Assert.That(IsTrimmed(sceneText), Is.False);
                Assert.That(Shows(project), Is.True);
                Assert.That(Shows(scene), Is.True);
            });
        }
        finally
        {
            view.DataContext = null;
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public void Hidden_breadcrumb_parts_leave_the_tab_order_and_come_back_when_shown()
    {
        // Lays the title bar out as on macOS, where the breadcrumb follows the project list toggle in the tab order.
        // With the menu bar of Windows and Linux in between, Avalonia's tab walk leaves the menu past the rest of the
        // title bar, so Tab never reaches the breadcrumb there at any width.
        MainView.UseMacOSTitleBarForTesting = true;
        var view = new MainView { DataContext = TestShell.MainViewModel };
        var window = new Window { Width = 1280, Height = 720 };
        try
        {
            window.Show();
            window.Content = view;
            HeadlessTestHelpers.Render();
            TitleBreadcrumbBar breadcrumb = view.GetVisualDescendants().OfType<TitleBreadcrumbBar>().Single();
            TextBlock project = breadcrumb.FindControl<TextBlock>("ProjectNameText")!;
            Button scene = breadcrumb.FindControl<Button>("FileButton")!;
            TitleBreadcrumbPanel panel = breadcrumb.GetVisualDescendants().OfType<TitleBreadcrumbPanel>().Single();
            bool Shows(Control control) => control.Bounds.Width > 0 && control.Bounds.X < panel.Bounds.Width;

            // Presses Tab over and over, through the window's whole tab order.
            bool IsTabStop(Control control)
            {
                IFocusManager focus = window.FocusManager!;
                view.Focus();
                var seen = new HashSet<IInputElement>();
                while (focus.TryMoveFocus(NavigationDirection.Next) && focus.GetFocusedElement() is { } current
                    && seen.Add(current))
                {
                    if (ReferenceEquals(current, control))
                        return true;
                }

                return false;
            }

            double? projectHiddenWidth = null;
            double? hiddenWidth = null;
            for (double width = 1280; width >= 240 && hiddenWidth is null; width -= 8)
            {
                window.Width = width;
                HeadlessTestHelpers.Render();
                if (!Shows(scene))
                    hiddenWidth = width;
                else if (!Shows(project))
                    projectHiddenWidth ??= width;
            }

            Assert.That(projectHiddenWidth, Is.Not.Null, "Some width hides only the project name.");
            Assert.That(hiddenWidth, Is.Not.Null, "Some width hides the whole breadcrumb.");

            void AssertShown(Control control, string because)
            {
                Assert.That(control.Focusable, Is.EqualTo(control is Button), because);
                Assert.That(control.IsHitTestVisible, Is.True, because);
            }

            void AssertLeft(Control control, string because)
            {
                Assert.That(control.Focusable, Is.False, because);
                Assert.That(control.IsHitTestVisible, Is.False, because);
            }

            window.Width = projectHiddenWidth!.Value;
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                AssertLeft(project, "The hidden project name is out of reach.");
                AssertLeft(panel.Children[1], "The hidden separator is out of reach.");
                AssertShown(scene, "The scene still shows, so it stays reachable.");
                Assert.That(IsTabStop(scene), Is.True);
            });

            window.Width = hiddenWidth!.Value;
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                AssertLeft(project, "The hidden project name is out of reach.");
                AssertLeft(scene, "The hidden scene button is out of reach.");
                Assert.That(IsTabStop(scene), Is.False, "Tab never lands on the hidden scene button.");
                Assert.That(scene.Focus(NavigationMethod.Tab), Is.False);
            });

            window.Width = 1280;
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                AssertShown(project, "Wide again, the project name is back.");
                AssertShown(panel.Children[1], "Wide again, the separator is back.");
                AssertShown(scene, "Wide again, the scene button is back.");
                Assert.That(IsTabStop(scene), Is.True, "Wide again, Tab reaches the scene button.");
            });
        }
        finally
        {
            view.DataContext = null;
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // Produces PNG captures of the title bar for manual design review.
    [AvaloniaTest]
    [Explicit("Produces PNG captures for manual design review; not a regression test.")]
    [TestCase("dark")]
    [TestCase("light")]
    public void Capture_title_bar(string theme)
    {
        ThemeCaptureTests.UseCaptureTheme(
            theme == "dark" ? ThemeVariant.Dark : ThemeVariant.Light,
            theme == "dark" ? BeutlDarkBorderTheme.AccentColor : null);
        Window? window = null;
        MainView? view = null;
        try
        {
            foreach (bool macOS in new[] { false, true })
            {
                MainView.UseMacOSTitleBarForTesting = macOS;
                view = new MainView { DataContext = TestShell.MainViewModel };
                window = new Window { Width = 1280, Height = 720, Content = view };
                window.Show();
                foreach (int width in new[] { 1280, 1024, 800, 720, 640, 560 })
                {
                    window.Width = width;
                    HeadlessTestHelpers.Render(5);
                    ThemeCaptureTests.Capture(window, $"title-bar-{(macOS ? "macos-" : "")}{width}-{theme}.png");
                }

                view.DataContext = null;
                window.Close();
                window = null;
            }
        }
        finally
        {
            if (view is not null)
                view.DataContext = null;
            window?.Close();
            HeadlessTestHelpers.Settle();
        }
    }
}
