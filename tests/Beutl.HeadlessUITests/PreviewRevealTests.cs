using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Testing.Headless;
using Beutl.Views;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class PreviewRevealTests
{
    // The cards over the preview fade in as they move down into place, and the buttons that come with a mode only fade,
    // beside the tool buttons that stay put.
    [AvaloniaTest]
    public async Task Cards_move_into_place_and_mode_buttons_fade_in()
    {
        var (_, _, editor) = await TestShell.OpenNewSceneAsync("preview-reveals", 320, 180);
        var view = new PlayerView { DataContext = editor.Player };
        var window = new Window { Content = view, Width = 720, Height = 480 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            Border prompt = view.FindControl<Border>("effectComparisonPrompt")!;
            Assert.That(prompt.IsVisible, Is.False);

            editor.Player.IsSelectingEffectForComparison.Value = true;
            Assert.Multiple(() =>
            {
                Assert.That(prompt.IsVisible, Is.True);
                Assert.That(prompt.Opacity, Is.LessThan(1), "The prompt did not fade in.");
                Assert.That(prompt.RenderTransform, Is.InstanceOf<TranslateTransform>(), "The prompt did not move into place.");
            });
            await Settled(prompt);
            editor.Player.IsSelectingEffectForComparison.Value = false;

            RadioButton translate = view.GetVisualDescendants().OfType<RadioButton>()
                .First(button => button.GroupName == "GizmoMode");
            Assert.That(translate.IsVisible, Is.False);
            editor.Player.IsCameraMode.Value = true;
            Assert.Multiple(() =>
            {
                Assert.That(translate.IsVisible, Is.True);
                Assert.That(translate.Opacity, Is.LessThan(1), "The camera's buttons did not fade in.");
                Assert.That(translate.RenderTransform, Is.Null);
            });
            await Settled(translate);

            // The cards that only the renderer shows come in the same ways.
            Assert.Multiple(() =>
            {
                Assert.That(Mode("puppetPlacementHint"), Is.EqualTo(RevealMotionMode.Slide));
                Assert.That(Mode("previewRenderWarning"), Is.EqualTo(RevealMotionMode.Slide));
                Assert.That(Mode("previewWorkingScaleIndicator"), Is.EqualTo(RevealMotionMode.Pop));
                Assert.That(Mode("previewRenderErrorOverlay"), Is.EqualTo(RevealMotionMode.Fade));
            });
        }
        finally
        {
            editor.Player.IsCameraMode.Value = false;
            window.Close();
        }

        RevealMotionMode Mode(string name) => RevealMotion.GetMode(view.FindControl<Border>(name)!);
    }

    private static Task Settled(Visual visual)
    {
        return HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return visual.Opacity == 1 && visual.RenderTransform is null;
        }, message: "The reveal did not settle.");
    }
}
