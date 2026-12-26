using System.Reactive.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Composition;
using Beutl.Controls;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Nodes;
using Beutl.Graphics3D.Primitives;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using SkiaSharp;
using RectShape = Beutl.Graphics.Shapes.RectShape;

namespace Beutl.HeadlessUITests;

[NonParallelizable]
[TestFixture]
public class Scene3DRenderWarningTests
{
    private const int RenderWidth = 4096;
    private const int RenderHeight = 3072;
    private const int DeviceLimit = 2048;

    // The 3D frame is drawn on the CPU at 4096x3072, so a loaded runner can take well over
    // the 10 s default for the first preview and the recovery renders.
    private static readonly TimeSpan s_previewRenderTimeout = TimeSpan.FromSeconds(60);

    [AvaloniaTest]
    [TestCase(false, "vulkan-unavailable")]
    [TestCase(true, "over-device-limit")]
    public async Task PreviewShowsTheReasonAndRecovers_AndFrameExportRejectsMissing3D(
        bool supports3D,
        string captureName
    )
    {
        await TestReset.ResetShellAsync();
        var device = new Mock<IGraphicsContext>();
        device.SetupGet(static context => context.Supports3DRendering).Returns(true);
        device.SetupGet(static context => context.MaxAttachmentDimension).Returns(DeviceLimit);
        // The real renderer runs on CPU surfaces, with a reported 3D budget for the oversize case.
        var (previousGraphics, previousAllocationContext) = RenderThread.Dispatcher.Invoke(() =>
        {
            var graphics = new InstalledGraphics(supports3D ? device.Object : null, null, null, !supports3D);
            return (
                GraphicsContextFactory.ExchangeInstalledGraphics(graphics),
                RenderTarget.ExchangeAllocationContext(static () => null)
            );
        });

        Window? window = null;
        try
        {
            var (_, _, editor) = await TestShell.OpenNewSceneAsync(
                captureName,
                320,
                240,
                duration: MediaTime.FromSeconds(4),
                reset: false
            );
            PlayerViewModel player = editor.Player;
            editor.FrameCacheManager.Value.IsEnabled = true;
            var view = new PlayerView { DataContext = player };
            window = new Window
            {
                Content = view,
                Width = 640,
                Height = 480,
            };
            window.Show();

            await TestShell.AddElementAsync(
                editor,
                static () =>
                    new RectShape
                    {
                        Width = { Value = 180 },
                        Height = { Value = 120 },
                        Fill = { Value = new SolidColorBrush(Colors.CornflowerBlue) },
                    },
                MediaTime.Zero,
                MediaTime.FromSeconds(4)
            );
            var scene = new Scene3D { RenderWidth = { Value = RenderWidth }, RenderHeight = { Value = RenderHeight } };
            scene.Objects.Add(new Cube3D());
            await TestShell.AddElementAsync(editor, () => scene, MediaTime.Zero, MediaTime.FromSeconds(2), layer: 1);

            string expected = supports3D
                ? string.Format(MessageStrings.Scene3DExtentLimitExceeded, RenderWidth, RenderHeight, DeviceLimit)
                : MessageStrings.Scene3DBackendUnavailable;
            Border warning = view.FindControl<Border>("previewRenderWarning")!;
            TextBlock message = view.FindControl<TextBlock>("previewRenderWarningMessage")!;
            var cache = editor.FrameCacheManager.Value;
            // Finish renders from adding the elements before listening for the fresh one.
            await RenderThread.Dispatcher.InvokeAsync(cache.Clear);
            var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (player.AfterRendered.Take(1).Subscribe(_ => rendered.TrySetResult()))
            {
                player.QueuePreviewRender();
                // The render posts its status to the UI thread after AfterRendered. A failure only posts the error.
                await HeadlessTestHelpers.WaitUntilAsync(
                    () =>
                        player.PreviewRenderError.Value is not null
                        || (rendered.Task.IsCompleted && player.PreviewRenderWarning.Value is not null),
                    s_previewRenderTimeout,
                    "The preview did not finish with the 3D warning."
                );
            }

            Assert.That(player.PreviewRenderError.Value, Is.Null);
            Assert.That(player.PreviewRenderWarning.Value, Is.EqualTo(expected));
            Assert.That(message.Text, Is.EqualTo(expected));
            Assert.That(warning.IsVisible, Is.True);
            Assert.That(warning.IsHitTestVisible, Is.False);
            Assert.That(AutomationProperties.GetLiveSetting(message), Is.EqualTo(AutomationLiveSetting.Polite));
            Assert.That(cache.TryGetWithDiagnostics(0, out var bitmap, out var cachedDiagnostics), Is.True);
            bitmap?.Dispose();
            Assert.That(cachedDiagnostics.Warning, Is.EqualTo(expected));

            using (var previewImage = ((BitmapView)view.image).Source?.TryClone())
            {
                Assert.That(previewImage, Is.Not.Null);
                SKBitmap pixels = previewImage!.Value.SKBitmap;
                Assert.Multiple(() =>
                {
                    Assert.That(
                        pixels.GetPixel(pixels.Width / 2, pixels.Height / 2).Alpha,
                        Is.GreaterThan(0),
                        "the preview has placeholder pixels where the scene is"
                    );
                    Assert.That(
                        pixels.GetPixel((pixels.Width * 3) / 4, (pixels.Height * 3) / 4).Alpha,
                        Is.GreaterThan(0),
                        "the preview has placeholder pixels away from the center"
                    );
                });
            }

            if (HeadlessCapture.IsRequested)
            {
                await HeadlessTestHelpers.WaitUntilAsync(
                    () =>
                    {
                        HeadlessTestHelpers.Render();
                        return warning.Opacity == 1;
                    },
                    message: "The warning did not finish fading in."
                );
                HeadlessCapture.SaveIfRequested(warning, nameof(Scene3DRenderWarningTests), captureName);
            }

            InvalidOperationException? exportFailure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                using var frame = await player.DrawFrameAtFullScale();
            });
            Assert.That(exportFailure!.Message, Is.EqualTo(expected));

            player.ApplyTimecodeSeek(MediaTime.FromSeconds(3));
            await HeadlessTestHelpers.WaitUntilAsync(
                () => !warning.IsVisible,
                s_previewRenderTimeout,
                "The warning did not hide after the seek to a frame without the 3D scene."
            );
            player.ApplyTimecodeSeek(MediaTime.Zero);
            await HeadlessTestHelpers.WaitUntilAsync(
                () => message.Text == expected && warning.IsVisible,
                s_previewRenderTimeout,
                "The warning did not return after the seek back to the 3D scene."
            );

            // The mocked device cannot render a real 3D frame, so verify that a scene that fits no
            // longer takes the unavailable path at the level of the render node.
            bool coveredBefore = PlaceholderCoversCorner(scene, supports3D);
            scene.RenderWidth.Value = 320;
            scene.RenderHeight.Value = 240;
            bool coveredAfter = PlaceholderCoversCorner(scene, supports3D: true);
            Assert.Multiple(() =>
            {
                Assert.That(
                    coveredBefore,
                    Is.True,
                    "the control: the unavailable scene still publishes the placeholder before the resize"
                );
                Assert.That(coveredAfter, Is.False, "once the scene fits the device limit the placeholder is gone");
            });
        }
        finally
        {
            window?.Close();
            try
            {
                await TestReset.ResetShellAsync();
            }
            finally
            {
                RenderThread.Dispatcher.Invoke(() =>
                {
                    RenderTarget.ExchangeAllocationContext(previousAllocationContext);
                    GraphicsContextFactory.ExchangeInstalledGraphics(previousGraphics);
                });
            }
        }
    }

    [AvaloniaTest]
    public async Task PreviewPlaceholder_CanBeSelectedAndDraggedWithoutVulkan()
    {
        await TestReset.ResetShellAsync();
        var (previousGraphics, previousAllocationContext) = RenderThread.Dispatcher.Invoke(() =>
        {
            var graphics = new InstalledGraphics(null, null, null, FailedToInitialize: true);
            return (
                GraphicsContextFactory.ExchangeInstalledGraphics(graphics),
                RenderTarget.ExchangeAllocationContext(static () => null)
            );
        });

        Window? window = null;
        try
        {
            var (_, scene, editor) = await TestShell.OpenNewSceneAsync(
                "placeholder-select-drag-3d",
                320,
                240,
                duration: MediaTime.FromSeconds(4),
                reset: false
            );
            PlayerViewModel player = editor.Player;
            editor.FrameCacheManager.Value.IsEnabled = true;
            var view = new PlayerView { DataContext = player };
            window = new Window
            {
                Content = view,
                Width = 640,
                Height = 480,
            };
            window.Show();

            var scene3D = new Scene3D { RenderWidth = { Value = 320 }, RenderHeight = { Value = 240 } };
            scene3D.Objects.Add(new Cube3D());
            await TestShell.AddElementAsync(editor, () => scene3D, MediaTime.Zero, MediaTime.FromSeconds(4));
            Element element = scene.Children.Single();
            Assert.That(element.Objects.OfType<Scene3D>().Single(), Is.SameAs(scene3D));

            await RenderFreshPreviewAsync(editor, player);
            Border warning = view.FindControl<Border>("previewRenderWarning")!;
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return warning.IsVisible && warning.Opacity == 1;
                },
                s_previewRenderTimeout,
                "The preview warning did not appear."
            );

            player.IsMoveMode.Value = true;
            IEditorSelection selection = editor.GetRequiredService<IEditorSelection>();
            selection.Select(null);
            HeadlessTestHelpers.Render(2);

            Avalonia.Point center = PreviewCenter(view, window);
            window.MouseMove(center);
            window.MouseDown(center, MouseButton.Left);
            window.MouseUp(center, MouseButton.Left);
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return selection.SelectedObject.Value == element;
                },
                s_previewRenderTimeout,
                "Clicking the placeholder did not select the scene's element."
            );

            await RenderFreshPreviewAsync(editor, player);
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return ReferenceEquals(view.transformHandlesOverlay.Drawable, scene3D);
                },
                s_previewRenderTimeout,
                "The selected scene's transform handles did not appear."
            );

            HeadlessCapture.SaveIfRequested(window, nameof(Scene3DRenderWarningTests), "placeholder-selected");

            Avalonia.Point dragStart = center + new Avalonia.Vector(24, 18);
            Avalonia.Point dragEnd = dragStart + new Avalonia.Vector(30, 20);
            Avalonia.Point pivotBefore = view.transformHandlesOverlay.PivotImage;
            window.MouseMove(dragStart);
            window.MouseDown(dragStart, MouseButton.Left);
            window.MouseMove(dragEnd, RawInputModifiers.LeftMouseButton);
            window.MouseUp(dragEnd, MouseButton.Left);
            await RenderFreshPreviewAsync(editor, player);
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    Avalonia.Point pivot = view.transformHandlesOverlay.PivotImage;
                    return Math.Abs(pivot.X - pivotBefore.X - 30) < 0.75
                        && Math.Abs(pivot.Y - pivotBefore.Y - 20) < 0.75;
                },
                s_previewRenderTimeout,
                "Dragging the placeholder did not move the scene."
            );
        }
        finally
        {
            window?.Close();
            try
            {
                await TestReset.ResetShellAsync();
            }
            finally
            {
                RenderThread.Dispatcher.Invoke(() =>
                {
                    RenderTarget.ExchangeAllocationContext(previousAllocationContext);
                    GraphicsContextFactory.ExchangeInstalledGraphics(previousGraphics);
                });
            }
        }
    }

    private static bool PlaceholderCoversCorner(Scene3D scene, bool supports3D) =>
        RenderThread.Dispatcher.Invoke(() =>
        {
            using var resource = (Scene3D.Resource)scene.ToResource(CompositionContext.Default);
            using var node = new Scene3DRenderNode(resource);
            using var renderer = new RenderNodeRenderer(
                node,
                new RenderNodeRenderRequest
                {
                    Intent = RenderIntent.Preview,
                    TargetDomain = new Beutl.Graphics.Rect(0, 0, 320, 240),
                    CacheOptions = RenderCacheOptions.Disabled,
                    Supports3DRendering = supports3D,
                    Device3DExtentBudget = new Device3DExtentBudget(DeviceLimit, PointShadowPass.DefaultCubeFaceSize),
                }
            );
            return renderer.HitTest(new Beutl.Graphics.Point(1, 1));
        });

    private static async Task RenderFreshPreviewAsync(EditViewModel editor, PlayerViewModel player)
    {
        var cache = editor.FrameCacheManager.Value;
        await RenderThread.Dispatcher.InvokeAsync(cache.Clear);
        var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (player.AfterRendered.Take(1).Subscribe(_ => rendered.TrySetResult()))
        {
            player.QueuePreviewRender();
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                    player.PreviewRenderError.Value is not null
                    || (rendered.Task.IsCompleted && player.PreviewRenderWarning.Value is not null),
                s_previewRenderTimeout,
                "The preview did not finish rendering."
            );
        }
        Assert.That(player.PreviewRenderError.Value, Is.Null);
    }

    private static Avalonia.Point PreviewCenter(PlayerView view, Window window) =>
        view
            .image.TranslatePoint(
                new Avalonia.Point(view.image.Bounds.Width / 2, view.image.Bounds.Height / 2),
                window
            )!
            .Value;
}
