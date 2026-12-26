using Beutl.Graphics.Backend;
using Beutl.Graphics.Rendering;
using Beutl.Graphics3D;
using Beutl.Language;
using Beutl.Logging;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.UnitTests.TestInfrastructure;
using Microsoft.Extensions.Logging;

namespace Beutl.UnitTests.Engine.Graphics.Rendering;

[TestFixture]
[NonParallelizable]
public sealed class RendererWarningLogTests
{
    // A preview warning comes with every draw, and the log and telemetry got one line per frame (#4922).
    [Test]
    public void A_repeated_preview_warning_is_logged_once()
    {
        using var logs = new CapturingLoggerProvider(category => category == typeof(Renderer).FullName);
        Log.LoggerFactory.AddProvider(logs);
        var scene = new Scene(160, 120, string.Empty);
        var element = new Element { Length = { Value = MediaTime.FromSeconds(1) } };
        element.AddObject(new Scene3D { RenderWidth = { Value = 160 }, RenderHeight = { Value = 120 } });
        scene.Children.Add(element);

        string?[] warnings = RenderThread.Dispatcher.Invoke(() =>
        {
            // Without a 3D device the preview reports why the 3D scene is missing.
            InstalledGraphics previous = GraphicsContextFactory.ExchangeInstalledGraphics(
                new InstalledGraphics(null, null, null, FailedToInitialize: true)
            );
            var allocationContext = RenderTarget.ExchangeAllocationContext(static () => null);
            try
            {
                using var renderer = new SceneRenderer(scene, TestFonts.RenderServices, RenderIntent.Preview);
                return Enumerable
                    .Range(0, 5)
                    .Select(_ =>
                        renderer.RenderWithDiagnostics(renderer.Compositor.EvaluateGraphics(MediaTime.Zero)).Warning
                    )
                    .ToArray();
            }
            finally
            {
                RenderTarget.ExchangeAllocationContext(allocationContext);
                GraphicsContextFactory.ExchangeInstalledGraphics(previous);
            }
        });

        Assert.Multiple(() =>
        {
            Assert.That(warnings, Is.All.EqualTo(MessageStrings.Scene3DBackendUnavailable), "Every draw reports it.");
            Assert.That(logs.Entries.Count(entry => entry.Level == LogLevel.Warning), Is.EqualTo(1));
        });
    }
}
