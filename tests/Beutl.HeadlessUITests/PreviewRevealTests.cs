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
    // The cards over the preview come in from the edge they belong to and leave the same way, and so do the buttons that a
    // mode brings below the tool buttons.
    [AvaloniaTest]
    public async Task Cards_and_mode_buttons_come_in_and_leave_from_their_edge()
    {
        var (_, _, editor) = await TestShell.OpenNewSceneAsync("preview-reveals", 320, 180);
        var view = new PlayerView { DataContext = editor.Player };
        var window = new Window
        {
            Content = view,
            Width = 720,
            Height = 480,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            using var clock = new FrameClock(window);

            Border prompt = view.FindControl<Border>("effectComparisonPrompt")!;
            AssertComesAndGoes(prompt, shown => editor.Player.IsSelectingEffectForComparison.Value = shown);
            RadioButton translate = view.GetVisualDescendants()
                .OfType<RadioButton>()
                .First(button => button.GroupName == "GizmoMode");
            AssertComesAndGoes((Visual)translate.Parent!, shown => editor.Player.IsCameraMode.Value = shown);

            // The cards that only the renderer shows come and go in the same ways.
            Assert.Multiple(() =>
            {
                Assert.That(Motion("puppetPlacementHint"), Is.EqualTo((RevealMotionMode.Slide, true)));
                Assert.That(Motion("previewRenderWarning"), Is.EqualTo((RevealMotionMode.Slide, false)));
                Assert.That(Motion("previewWorkingScaleIndicator").Mode, Is.EqualTo(RevealMotionMode.Pop));
                Assert.That(Motion("previewRenderErrorOverlay").Mode, Is.EqualTo(RevealMotionMode.Fade));
            });

            void AssertComesAndGoes(Visual visual, Action<bool> show)
            {
                Assert.That(visual.IsVisible, Is.False);
                show(true);
                clock.Advance(FrameClock.Frame * 4);
                AssertPartWay(visual, "in");
                Assert.That(
                    ((TranslateTransform)visual.RenderTransform!).Y,
                    Is.LessThan(-1),
                    "It does not come from above."
                );
                clock.Advance(UiMotion.Normal);
                Assert.That(
                    (visual.IsVisible, visual.Opacity, visual.RenderTransform),
                    Is.EqualTo((true, 1d, (ITransform?)null))
                );

                show(false);
                clock.Advance(FrameClock.Frame * 4);
                AssertPartWay(visual, "out");
                clock.Advance(UiMotion.Fast);
                Assert.That(
                    (visual.IsVisible, visual.Opacity, visual.RenderTransform),
                    Is.EqualTo((false, 1d, (ITransform?)null))
                );
            }
        }
        finally
        {
            editor.Player.IsCameraMode.Value = false;
            window.Close();
        }

        // It is in view, and neither gone nor whole.
        static void AssertPartWay(Visual visual, string way)
        {
            Assert.That(visual.IsVisible, Is.True, way);
            Assert.That(visual.Opacity, Is.InRange(0.02, 0.98), way);
        }

        // How the card comes in, and whether from below.
        (RevealMotionMode Mode, bool FromBelow) Motion(string name)
        {
            Border card = view.FindControl<Border>(name)!;
            return (RevealMotion.GetMode(card), RevealMotion.GetFrom(card).Y > 0);
        }
    }
}
