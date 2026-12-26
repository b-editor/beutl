using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Editor.Components.FileBrowserTab.ViewModels;
using Beutl.Editor.Components.FileBrowserTab.Views;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

// Expanders outside the property tab's nested editors open and close with the same motion.
[TestFixture]
public sealed class ExpanderMotionTests
{
    // A reveal is timed from its first frame, so the wall clock from the toggle to its end is at least its duration.
    private static readonly TimeSpan s_atLeastSlow = UiMotion.Slow - TimeSpan.FromMilliseconds(20);

    // Every frame of a reveal changes the opacity, so headless frames keep coming while the test waits.
    private static Task WaitUntil(Func<bool> condition, string message)
    {
        return HeadlessTestHelpers.WaitUntilAsync(
            () =>
            {
                HeadlessTestHelpers.Render();
                return condition();
            },
            message: message
        );
    }

    // The object headers of the property tabs open like the editors inside them: the content fades in as it moves down
    // into place, over the editors' duration, and fades out quickly before it hides when it closes. One open when first
    // shown stays put.
    [AvaloniaTest]
    public async Task A_tool_tab_expander_reveals_its_content_like_the_editors_inside_it()
    {
        var theme = (ControlTheme)Application.Current!.FindResource("ToolTabExpanderTheme")!;
        var opened = new Expander
        {
            Theme = theme,
            Header = "Opened",
            IsExpanded = true,
            Content = Box(),
        };
        var closed = new Expander
        {
            Theme = theme,
            Header = "Closed",
            Content = Box(),
        };
        var window = new Window
        {
            Content = new StackPanel { Children = { opened, closed } },
            Width = 300,
            Height = 300,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Border shown = Part<Border>(opened, "ExpanderContent");
            Border content = Part<Border>(closed, "ExpanderContent");
            Assert.Multiple(() =>
            {
                Assert.That(closed.ContentTransition, Is.Null, "FluentAvalonia's cross-fade still runs.");
                Assert.That(shown.IsVisible, Is.True);
                Assert.That(shown.Opacity, Is.EqualTo(1), "The expander open from the start replayed its reveal.");
                Assert.That(shown.RenderTransform, Is.Null);
                Assert.That(content.IsVisible, Is.False);
            });

            var elapsed = Stopwatch.StartNew();
            closed.IsExpanded = true;
            Assert.Multiple(() =>
            {
                Assert.That(content.IsVisible, Is.True);
                Assert.That(content.Opacity, Is.EqualTo(0), "The content did not fade in.");
                Assert.That(
                    content.RenderTransform,
                    Is.TypeOf<TranslateTransform>(),
                    "The content did not move into place."
                );
            });
            await WaitUntil(
                () => content.Opacity == 1 && content.RenderTransform is null,
                "The content did not settle open."
            );
            Assert.That(
                elapsed.Elapsed,
                Is.GreaterThanOrEqualTo(s_atLeastSlow),
                "The content opened faster than the editors."
            );

            closed.IsExpanded = false;
            Assert.That(content.IsVisible, Is.True, "The content hid before it faded out.");
            await WaitUntil(() => !content.IsVisible, "The content did not hide after it faded out.");
            Assert.That(content.Opacity, Is.EqualTo(1), "The hidden content was left faded out.");
        }
        finally
        {
            window.Close();
        }
    }

    // A settings card opens and closes the same way, moving and fading the presenter of its content rather than the
    // content itself. A card open when first shown stays put.
    [AvaloniaTest]
    public async Task A_settings_card_reveals_its_content_like_the_property_editors()
    {
        var opened = new OptionsDisplayItem
        {
            Header = "Opened",
            Expands = true,
            IsExpanded = true,
            Content = Box(),
        };
        Border inner = Box();
        var closed = new OptionsDisplayItem
        {
            Header = "Closed",
            Expands = true,
            Content = inner,
        };
        var window = new Window
        {
            Content = new StackPanel { Children = { opened, closed } },
            Width = 300,
            Height = 300,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            ContentPresenter shown = Part<ContentPresenter>(opened, "ExpandedContentPresenter");
            ContentPresenter content = Part<ContentPresenter>(closed, "ExpandedContentPresenter");
            Assert.Multiple(() =>
            {
                Assert.That(closed.ContentTransition, Is.Null, "The card still cross-fades its content.");
                Assert.That(shown.IsVisible, Is.True);
                Assert.That(shown.Opacity, Is.EqualTo(1), "The card open from the start replayed its reveal.");
                Assert.That(content.IsVisible, Is.False);
            });

            var elapsed = Stopwatch.StartNew();
            closed.IsExpanded = true;
            Assert.Multiple(() =>
            {
                Assert.That(content.IsVisible, Is.True);
                Assert.That(content.Opacity, Is.EqualTo(0), "The content did not fade in.");
                Assert.That(
                    content.RenderTransform,
                    Is.TypeOf<TranslateTransform>(),
                    "The content did not move into place."
                );
            });
            await WaitUntil(
                () => content.Opacity == 1 && content.RenderTransform is null,
                "The content did not settle open."
            );
            Assert.That(
                elapsed.Elapsed,
                Is.GreaterThanOrEqualTo(s_atLeastSlow),
                "The content opened faster than the editors."
            );

            closed.IsExpanded = false;
            Assert.That(content.IsVisible, Is.True, "The content hid before it faded out.");
            await WaitUntil(() => !content.IsVisible, "The content did not hide after it faded out.");
            Assert.Multiple(() =>
            {
                Assert.That(content.Opacity, Is.EqualTo(1), "The hidden presenter was left faded out.");
                Assert.That(inner.IsVisible, Is.True, "The content itself was hidden.");
                Assert.That(inner.Opacity, Is.EqualTo(1));
            });
        }
        finally
        {
            window.Close();
        }
    }

    // The file browser's sections open like the property tab's editors, and the sections below one that opens or
    // closes move to their new place, as does the list when a close near its end clamps it.
    [AvaloniaTest]
    public async Task File_browser_sections_open_like_the_editors_and_move_the_sections_below()
    {
        var model = new FileBrowserTabViewModel(TestShell.CreateEditorContextMock().Object);
        var view = new FileBrowserTabView { DataContext = model };
        var window = new Window
        {
            Content = view,
            Width = 400,
            Height = 600,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            var toggle = view.FindControl<ToggleButton>("favoritesToggle")!;
            var content = view.FindControl<Panel>("favoritesContent")!;
            Grid[] below =
            [
                view.FindControl<Grid>("projectDirectorySection")!,
                view.FindControl<Grid>("mediaFilesSection")!,
            ];
            await WaitUntil(
                () => below.All(ImplicitMotion.IsActive),
                "The sections below did not start moving with their layout."
            );
            Assert.That(ImplicitMotion.GetAnimatesClamps(content.FindAncestorOfType<ScrollViewer>()!), Is.True);
            Assert.That(content.IsVisible, Is.True);

            toggle.IsChecked = false;
            await WaitUntil(() => !content.IsVisible, "The section did not close.");
            Assert.That(content.Opacity, Is.EqualTo(1), "The section was left part way through a fade.");

            toggle.IsChecked = true;
            Assert.Multiple(() =>
            {
                Assert.That(content.IsVisible, Is.True);
                Assert.That(content.Opacity, Is.EqualTo(0), "The section did not fade in.");
                Assert.That(
                    content.RenderTransform,
                    Is.TypeOf<TranslateTransform>(),
                    "The section did not move into place."
                );
            });
            await WaitUntil(
                () => content.Opacity == 1 && content.RenderTransform is null,
                "The section did not settle open."
            );
            Assert.That(
                below.All(ImplicitMotion.IsActive),
                Is.True,
                "The sections below stopped moving with their layout."
            );
        }
        finally
        {
            window.Close();
            model.Dispose();
        }
    }

    private static Border Box() => new() { Height = 40, Background = Brushes.Gray };

    private static T Part<T>(Visual owner, string name)
        where T : Control
    {
        return owner.GetVisualDescendants().OfType<T>().Single(part => part.Name == name);
    }
}
