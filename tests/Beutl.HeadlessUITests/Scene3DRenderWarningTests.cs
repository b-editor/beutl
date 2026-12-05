using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Beutl.Graphics;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Rendering;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Primitives;
using Beutl.Language;
using Beutl.Media;
using Beutl.Models;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Moq;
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
        bool supports3D, string captureName)
    {
        await TestReset.ResetShellAsync();
        var device = new Mock<IGraphicsContext>();
        device.SetupGet(static context => context.Supports3DRendering).Returns(true);
        device.SetupGet(static context => context.MaxAttachmentDimension).Returns(DeviceLimit);
        // The real renderer runs on CPU surfaces, with a reported 3D budget for the oversize case.
        var (previousGraphics, previousAllocationContext) = RenderThread.Dispatcher.Invoke(() =>
        {
            var graphics = new InstalledGraphics(supports3D ? device.Object : null, null, null, !supports3D);
            return (GraphicsContextFactory.ExchangeInstalledGraphics(graphics),
                RenderTarget.ExchangeAllocationContext(static () => null));
        });

        Window? window = null;
        try
        {
            var (_, _, editor) = await TestShell.OpenNewSceneAsync(captureName, 320, 240,
                duration: MediaTime.FromSeconds(4), reset: false);
            PlayerViewModel player = editor.Player;
            editor.FrameCacheManager.Value.IsEnabled = true;
            var view = new PlayerView { DataContext = player };
            window = new Window { Content = view, Width = 640, Height = 480 };
            window.Show();

            await TestShell.AddElementAsync(editor, static () => new RectShape
            {
                Width = { Value = 180 },
                Height = { Value = 120 },
                Fill = { Value = new SolidColorBrush(Colors.CornflowerBlue) },
            }, MediaTime.Zero, MediaTime.FromSeconds(4));
            var scene = new Scene3D { RenderWidth = { Value = RenderWidth }, RenderHeight = { Value = RenderHeight } };
            scene.Objects.Add(new Cube3D());
            await TestShell.AddElementAsync(editor, () => scene, MediaTime.Zero, MediaTime.FromSeconds(2), layer: 1);

            string expected = supports3D
                ? string.Format(MessageStrings.Scene3DExtentLimitExceeded, RenderWidth, RenderHeight, DeviceLimit)
                : MessageStrings.Scene3DBackendUnavailable;
            Border warning = view.FindControl<Border>("previewRenderWarning")!;
            TextBlock message = view.FindControl<TextBlock>("previewRenderWarningMessage")!;
            var cache = editor.FrameCacheManager.Value;
            cache.Clear();
            player.QueuePreviewRender();
            await WaitForPreviewFrameAsync(player, cache);

            Assert.That(player.PreviewRenderError.Value, Is.Null);
            Assert.That(player.PreviewRenderWarning.Value, Is.EqualTo(expected));
            Assert.That(message.Text, Is.EqualTo(expected));
            Assert.That(warning.IsVisible, Is.True);
            Assert.That(warning.IsHitTestVisible, Is.False);
            Assert.That(AutomationProperties.GetLiveSetting(message), Is.EqualTo(AutomationLiveSetting.Polite));
            Assert.That(cache.TryGetWithDiagnostics(0, out var bitmap, out var cachedDiagnostics), Is.True);
            bitmap?.Dispose();
            Assert.That(cachedDiagnostics.Warning, Is.EqualTo(expected));

            HeadlessTestHelpers.Render();
            HeadlessCapture.SaveIfRequested(warning, nameof(Scene3DRenderWarningTests), captureName);

            InvalidOperationException? exportFailure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                using var frame = await player.DrawFrameAtFullScale();
            });
            Assert.That(exportFailure!.Message, Is.EqualTo(expected));

            player.ApplyTimecodeSeek(MediaTime.FromSeconds(3));
            await HeadlessTestHelpers.WaitUntilAsync(() => !warning.IsVisible, s_previewRenderTimeout,
                "The warning did not hide after the seek to a frame without the 3D scene.");
            player.ApplyTimecodeSeek(MediaTime.Zero);
            await HeadlessTestHelpers.WaitUntilAsync(() => message.Text == expected && warning.IsVisible,
                s_previewRenderTimeout, "The warning did not return after the seek back to the 3D scene.");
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

    private static async Task WaitForPreviewFrameAsync(PlayerViewModel player, FrameCacheManager cache)
    {
        try
        {
            await HeadlessTestHelpers.WaitUntilAsync(
                () => player.PreviewRenderError.Value is not null
                      || (player.PreviewRenderWarning.Value is not null && !cache.CalculateBlocks(0, 1).IsEmpty),
                s_previewRenderTimeout);
        }
        catch (TimeoutException ex)
        {
            // The last check can fail a moment before the render finishes. If the state is ready now, the wait
            // did its job; let the caller assert the values instead of reporting a timeout that is no longer true.
            if (player.PreviewRenderError.Value is not null
                || (player.PreviewRenderWarning.Value is not null && !cache.CalculateBlocks(0, 1).IsEmpty))
            {
                return;
            }

            string? warning = player.PreviewRenderWarning.Value;
            int cachedBlocks = cache.CalculateBlocks(0, 1).Length;
            string step = warning is not null && cachedBlocks > 0
                ? "reached the expected warning and cached frame just after the last check"
                : warning is null
                    ? cachedBlocks == 0
                        ? "neither reported a warning nor cached frame 0"
                        : "cached frame 0 but did not report the warning"
                    : "reported the warning but did not cache frame 0";
            throw new TimeoutException(
                $"In {s_previewRenderTimeout.TotalSeconds:0} s the preview {step}. "
                + $"Render error: {player.PreviewRenderError.Value ?? "<none>"}; "
                + $"render warning: {warning ?? "<none>"}; "
                + $"cached blocks in frame 0: {cachedBlocks}.",
                ex);
        }
    }
}
