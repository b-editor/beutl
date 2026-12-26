using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Testing.Headless;
using Beutl.Views;

namespace Beutl.HeadlessUITests;

// The content of a tab an agent uses, as tabs are switched around it.
[TestFixture]
public sealed class BackgroundToolContentTests
{
    [AvaloniaTest]
    public void Content_that_is_not_shown_works_beyond_the_window_until_its_tab_takes_it()
    {
        var tab = new ContentControl();
        var window = new Window
        {
            Width = 600,
            Height = 400,
            Content = tab,
        };
        var content = new Border();
        try
        {
            window.Show();
            var background = new BackgroundToolContent(content, () => window);
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(background.IsParked, Is.True);
                Assert.That(content.IsAttachedToVisualTree(), Is.True);
                Assert.That(content.IsEffectivelyVisible, Is.True);
                Assert.That(content.Bounds.Width, Is.EqualTo(1024));
                Assert.That(content.TranslatePoint(default, window)!.Value.X + content.Bounds.Width, Is.LessThan(0));
            });

            // The tab comes to the front, and takes its content as ToolTabContent does.
            ((ContentControl)content.Parent!).Content = null;
            tab.Content = content;
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(background.IsParked, Is.False);
                Assert.That(OverlayLayer.GetOverlayLayer(window)!.Children, Is.Empty);
                Assert.That(content.Bounds.Width, Is.EqualTo(600));
            });

            // Another tab comes to the front. The content works on at the size it had.
            tab.Content = new TextBlock();
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(background.IsParked, Is.True);
                Assert.That(content.IsAttachedToVisualTree(), Is.True);
                Assert.That(content.Bounds.Width, Is.EqualTo(600));
            });

            background.Dispose();
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(content.IsAttachedToVisualTree(), Is.False);
                Assert.That(content.Parent, Is.Null);
                Assert.That(OverlayLayer.GetOverlayLayer(window)!.Children, Is.Empty);
            });
        }
        finally
        {
            window.Close();
        }
    }

    // The editor of a scene that is not shown keeps its tabs with their content, and is shown again as it is.
    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public void Content_of_a_hidden_scene_is_back_in_its_tab_when_the_scene_is_shown(bool whileActive)
    {
        var content = new Border();
        var tab = new ContentControl { DataContext = new object(), Content = content };
        var scene = new Border { Child = tab };
        var window = new Window
        {
            Width = 600,
            Height = 400,
            Content = scene,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            using var background = new BackgroundToolContent(content, () => window);
            Assert.That(background.IsParked, Is.False);

            window.Content = new TextBlock();
            HeadlessTestHelpers.Render();
            Assert.That(background.IsParked, Is.True);
            Assert.That(tab.Content, Is.Null);

            if (!whileActive)
                background.Dispose();
            window.Content = scene;
            HeadlessTestHelpers.Render(2);
            Assert.Multiple(() =>
            {
                Assert.That(background.IsParked, Is.False);
                Assert.That(tab.Content, Is.SameAs(content));
                Assert.That(content.FindAncestorOfType<ContentControl>(), Is.SameAs(tab));
            });
        }
        finally
        {
            window.Close();
        }
    }
}
