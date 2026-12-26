using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PreviewSettingsTab.ViewModels;
using Beutl.Editor.Components.PreviewSettingsTab.Views;
using Beutl.Editor.Components.SceneSettingsTab.ViewModels;
using Beutl.Editor.Components.SceneSettingsTab.Views;
using Beutl.Language;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;

namespace Beutl.HeadlessUITests;

// The settings of a scene and of the preview have the names inside their fields, whose length changes with the language. A name
// that is too long for half a row has a row of its own, and one that is too long even for that is in a tooltip.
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
            using var model = new SceneSettingsTabViewModel(editor);
            AssertNames(new SceneSettingsTabView { DataContext = model }, "scene", culture);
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
}
