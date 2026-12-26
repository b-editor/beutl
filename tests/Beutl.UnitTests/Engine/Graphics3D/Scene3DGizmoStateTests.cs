using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Shapes;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Gizmo;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Primitives;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.UnitTests.Engine.Graphics.Backend;
using Beutl.UnitTests.TestInfrastructure;
using Moq;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics3D;

// Camera mode shows the gizmo by writing Scene3D.GizmoTarget and GizmoMode. They are the editor's state, not the
// scene's: they stay out of the saved scene and out of history, and only a preview draws them.
[TestFixture]
[NonParallelizable]
public sealed class Scene3DGizmoStateTests
{
    [Test]
    public void TheGizmoSelection_IsNotSaved()
    {
        var scene = new Scene3D();
        scene.GizmoTarget.Value = Guid.NewGuid();
        scene.GizmoMode.Value = GizmoMode.Rotate;
        scene.AmbientIntensity.Value = 0.5f;

        JsonObject json = CoreSerializer.SerializeToJsonObject(scene);

        Assert.Multiple(() =>
        {
            Assert.That(json.ContainsKey(nameof(Scene3D.GizmoTarget)), Is.False);
            Assert.That(json.ContainsKey(nameof(Scene3D.GizmoMode)), Is.False);
            Assert.That(
                json.ContainsKey(nameof(Scene3D.AmbientIntensity)),
                Is.True,
                "the control: the scene's own properties are still saved"
            );
        });
    }

    // Scenes saved while a gizmo was shown carry the selection, and restoring it would draw the gizmo again
    // with camera mode off.
    [Test]
    public void AGizmoSelectionInASavedScene_IsNotRestored()
    {
        JsonObject json = CoreSerializer.SerializeToJsonObject(new Scene3D());
        json[nameof(Scene3D.GizmoTarget)] = JsonSerializer.SerializeToNode<Guid?>(
            Guid.NewGuid(),
            JsonHelper.SerializerOptions
        );
        json[nameof(Scene3D.GizmoMode)] = JsonSerializer.SerializeToNode(
            GizmoMode.Rotate,
            JsonHelper.SerializerOptions
        );

        var restored = (Scene3D)CoreSerializer.DeserializeFromJsonObject(json, typeof(Scene3D));

        Assert.Multiple(() =>
        {
            Assert.That(restored.GizmoTarget.Value, Is.Null);
            Assert.That(restored.GizmoMode.Value, Is.EqualTo(GizmoMode.None));
        });
    }

    [Test]
    public void SelectingAndClearingTheGizmo_RecordsNoHistory()
    {
        var scene = new Scene3D();
        using var harness = new HistoryHarness(scene);

        scene.GizmoTarget.Value = Guid.NewGuid();
        scene.GizmoMode.Value = GizmoMode.Translate;
        harness.History.Commit();
        scene.GizmoTarget.Value = null;
        scene.GizmoMode.Value = GizmoMode.None;
        harness.History.Commit();

        Assert.That(harness.History.UndoCount, Is.Zero);

        scene.AmbientIntensity.Value = 0.5f;
        harness.History.Commit();

        Assert.That(harness.History.UndoCount, Is.EqualTo(1), "the control: an edit to the scene is still recorded");
    }

    [Test]
    public void LightMarkersAndSelectedLight_AreNotSavedRestoredOrRecorded()
    {
        var scene = new Scene3D();
        using var harness = new HistoryHarness(scene);

        scene.ShowLightMarkers.Value = true;
        scene.GizmoLight.Value = Guid.NewGuid();
        harness.History.Commit();

        JsonObject json = CoreSerializer.SerializeToJsonObject(scene);
        Assert.That(json.ContainsKey(nameof(Scene3D.ShowLightMarkers)), Is.False);
        Assert.That(json.ContainsKey(nameof(Scene3D.GizmoLight)), Is.False);
        Guid savedId = Guid.NewGuid();
        json[nameof(Scene3D.ShowLightMarkers)] = JsonSerializer.SerializeToNode(true, JsonHelper.SerializerOptions);
        json[nameof(Scene3D.GizmoLight)] = JsonSerializer.SerializeToNode<Guid?>(savedId, JsonHelper.SerializerOptions);
        var restored = (Scene3D)CoreSerializer.DeserializeFromJsonObject(json, typeof(Scene3D));

        Assert.Multiple(() =>
        {
            Assert.That(harness.History.UndoCount, Is.Zero);
            Assert.That(
                json.ContainsKey(nameof(Scene3D.AmbientIntensity)),
                Is.True,
                "the control: the scene's own properties are still saved"
            );
            Assert.That(restored.ShowLightMarkers.Value, Is.False);
            Assert.That(restored.GizmoLight.Value, Is.Null);
        });
    }

    [Test]
    public void LightMarkers_ArePreviewOnly_NotInExportsOrCleanSnapshots()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            var cube = new Cube3D();
            var point = new PointLight3D();
            var scene3D = new Scene3D
            {
                RenderWidth = { Value = 160 },
                RenderHeight = { Value = 120 },
                BackgroundColor = { Value = Colors.Black },
                AmbientIntensity = { Value = 0.5f },
            };
            scene3D.Objects.Add(cube);
            scene3D.Lights.Add(point);
            var element = new Element
            {
                Start = { Value = MediaTime.Zero },
                Length = { Value = MediaTime.FromSeconds(1) },
                IsEnabled = { Value = true },
            };
            element.AddObject(scene3D);
            var scene = new Scene(160, 120, string.Empty);
            scene.Children.Add(element);

            string previewWithout = RenderAndHash(
                new SceneRenderer(scene, TestFonts.RenderServices, RenderIntent.Preview)
            );
            string exportWithout = RenderAndHash(
                ExportRendererFactory.Create(scene, TestFonts.Manager, new DecoderRegistry(new()))
            );

            scene3D.ShowLightMarkers.Value = true;
            string previewWith = RenderAndHash(
                new SceneRenderer(scene, TestFonts.RenderServices, RenderIntent.Preview)
            );
            string exportWith = RenderAndHash(
                ExportRendererFactory.Create(scene, TestFonts.Manager, new DecoderRegistry(new()))
            );
            string cleanHash;
            using (var previewRenderer = new SceneRenderer(scene, TestFonts.RenderServices, RenderIntent.Preview))
            {
                previewRenderer.Render(previewRenderer.Compositor.EvaluateGraphics(MediaTime.Zero));
                using Bitmap? clean = previewRenderer.SnapshotWithoutGizmos();
                Assert.That(clean, Is.Not.Null);
                cleanHash = HashBitmap(clean!);
            }

            Assert.Multiple(() =>
            {
                Assert.That(
                    previewWith,
                    Is.Not.EqualTo(previewWithout),
                    "the control: the preview draws the light markers"
                );
                Assert.That(exportWith, Is.EqualTo(exportWithout), "an export must not carry light markers");
                Assert.That(cleanHash, Is.EqualTo(previewWithout), "SnapshotWithoutGizmos must omit light markers");
            });
        });
    }

    [Test]
    public void CameraDepthOfField_KeepsLightMarkersVisibleWithoutSelection()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            var camera = new PerspectiveCamera
            {
                DepthOfField = { Value = true },
                FocusMode = { Value = CameraFocusMode.Distance },
                FocusDistance = { Value = 50f },
                BlurRadius = { Value = 16f },
            };
            var point = new PointLight3D();
            var scene3D = new Scene3D
            {
                RenderWidth = { Value = 128 },
                RenderHeight = { Value = 128 },
                BackgroundColor = { Value = Colors.Black },
                AmbientIntensity = { Value = 0.5f },
                Camera = { Value = camera },
            };
            scene3D.Objects.Add(new Cube3D());
            scene3D.Lights.Add(point);
            var element = new Element
            {
                Start = { Value = MediaTime.Zero },
                Length = { Value = MediaTime.FromSeconds(1) },
                IsEnabled = { Value = true },
            };
            element.AddObject(scene3D);
            var scene = new Scene(128, 128, string.Empty);
            scene.Children.Add(element);

            byte[] withoutMarkers = RenderPixels(scene);
            scene3D.ShowLightMarkers.Value = true;
            byte[] withMarkers = RenderPixels(scene);

            int maxDiff = 0;
            for (int i = 0; i + 3 < withMarkers.Length; i += 4)
            {
                maxDiff = Math.Max(maxDiff, Math.Abs(withMarkers[i] - withoutMarkers[i]));
                maxDiff = Math.Max(maxDiff, Math.Abs(withMarkers[i + 1] - withoutMarkers[i + 1]));
                maxDiff = Math.Max(maxDiff, Math.Abs(withMarkers[i + 2] - withoutMarkers[i + 2]));
            }

            Assert.That(
                maxDiff,
                Is.GreaterThan(32),
                $"Light markers must remain visible over the blurred scene (max diff {maxDiff})."
            );
        });
    }

    // The Output tab, Save frame and the AI dialog's current frame render the edited scene through
    // ExportRendererFactory, so they would show whatever camera mode has selected.
    [Test]
    public void AnExport_DrawsNoGizmo_WhileThePreviewDoes()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            var cube = new Cube3D();
            var scene3D = new Scene3D();
            scene3D.RenderWidth.Value = 160;
            scene3D.RenderHeight.Value = 120;
            scene3D.Objects.Add(cube);
            var element = new Element
            {
                Start = { Value = MediaTime.Zero },
                Length = { Value = MediaTime.FromSeconds(1) },
                IsEnabled = { Value = true },
            };
            element.AddObject(scene3D);
            var scene = new Scene(160, 120, string.Empty);
            scene.Children.Add(element);

            string previewWithout = RenderAndHash(
                new SceneRenderer(scene, TestFonts.RenderServices, RenderIntent.Preview)
            );
            string exportWithout = RenderAndHash(
                ExportRendererFactory.Create(scene, TestFonts.Manager, new DecoderRegistry(new()))
            );

            scene3D.GizmoTarget.Value = cube.Id.Value;
            scene3D.GizmoMode.Value = GizmoMode.Translate;
            string previewWith = RenderAndHash(
                new SceneRenderer(scene, TestFonts.RenderServices, RenderIntent.Preview)
            );
            string exportWith = RenderAndHash(
                ExportRendererFactory.Create(scene, TestFonts.Manager, new DecoderRegistry(new()))
            );

            Assert.Multiple(() =>
            {
                Assert.That(
                    previewWith,
                    Is.Not.EqualTo(previewWithout),
                    "the control: the preview draws the gizmo, so a frame with it can be told apart"
                );
                Assert.That(exportWith, Is.EqualTo(exportWithout), "an export must not carry the gizmo");
            });
        });
    }

    [Test]
    public void Presentation_KeepsPreviewAllocationFailureBehavior()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            var device = new Mock<IGraphicsContext>();
            device.SetupGet(c => c.Supports3DRendering).Returns(true);
            device.SetupGet(c => c.MaxAttachmentDimension).Returns(8192);
            device.SetupGet(c => c.MaxCubeFaceDimension).Returns(8192);
            device.SetupGet(c => c.SkiaContext).Returns(GraphicsContextFactory.SharedContext!.SkiaContext);
            device.Setup(c => c.CreateShaderCompiler()).Returns(Mock.Of<IShaderCompiler>());
            device
                .Setup(c =>
                    c.CreateTextureArray(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<uint>(), It.IsAny<TextureFormat>())
                )
                .Throws(new InvalidOperationException("Simulated 3D allocation failure."));
            InstalledGraphics previous = GraphicsContextFactory.ExchangeInstalledGraphics(
                new InstalledGraphics(device.Object, null, null, FailedToInitialize: false)
            );
            // Keep the 2D target available while the 3D device refuses its allocation.
            var allocationContext = RenderTarget.ExchangeAllocationContext(() => null);
            try
            {
                var scene = new Scene(160, 120, string.Empty);
                var threeD = new Element { Length = { Value = MediaTime.FromSeconds(1) } };
                // No background and no objects: only the placeholder can answer a click.
                threeD.AddObject(new Scene3D { RenderWidth = { Value = 160 }, RenderHeight = { Value = 120 } });
                scene.Children.Add(threeD);
                var twoD = new Element { Length = { Value = MediaTime.FromSeconds(1) }, ZIndex = { Value = 1 } };
                twoD.AddObject(
                    new RectShape
                    {
                        Width = { Value = 60 },
                        Height = { Value = 50 },
                        Fill = { Value = new SolidColorBrush(Colors.Red) },
                    }
                );
                scene.Children.Add(twoD);
                using var renderer = new SceneRenderer(scene, TestFonts.RenderServices, RenderIntent.Preview);
                CompositionFrame frame = renderer.Compositor.EvaluateGraphics(MediaTime.Zero);
                Assert.That(
                    renderer.HitTest(frame, new Point(150, 110)),
                    Is.Null,
                    "The control: the scene has nothing to click before its targets fail."
                );
                renderer.Render(frame);
                Assert.That(
                    renderer.HitTest(frame, new Point(150, 110)),
                    Is.InstanceOf<Scene3D>(),
                    "The placeholder answers over its whole area."
                );
                using Bitmap preview = renderer.Snapshot();
                using Bitmap clean = renderer.SnapshotWithoutGizmos()!;
                Assert.That(clean, Is.Not.Null);
                Assert.That(
                    renderer.HitTest(frame, new Point(150, 110)),
                    Is.InstanceOf<Scene3D>(),
                    "The clean snapshot leaves the preview's placeholder clickable."
                );
                Assert.Multiple(() =>
                {
                    Assert.That(
                        clean.GetPixelSpan().ToArray(),
                        Is.Not.EqualTo(preview.GetPixelSpan().ToArray()),
                        "The preview has the placeholder while the clean snapshot does not."
                    );
                    Assert.That(
                        clean.GetPixelSpan().ToArray(),
                        Has.Some.Not.Zero,
                        "The 2D content must still be drawn."
                    );
                });

                SKBitmap previewPixels = preview.SKBitmap;
                SKBitmap cleanPixels = clean.SKBitmap;
                int cleanDrawn = 0;
                int placeholderLikePixels = 0;
                int previewPlaceholderPixels = 0;
                int minX = int.MaxValue,
                    minY = int.MaxValue,
                    maxX = -1,
                    maxY = -1;
                for (int y = 0; y < clean.Height; y++)
                {
                    for (int x = 0; x < clean.Width; x++)
                    {
                        SKColor cleanPixel = cleanPixels.GetPixel(x, y);
                        SKColor previewPixel = previewPixels.GetPixel(x, y);
                        if (cleanPixel.Alpha != 0)
                        {
                            cleanDrawn++;
                            minX = Math.Min(minX, x);
                            minY = Math.Min(minY, y);
                            maxX = Math.Max(maxX, x);
                            maxY = Math.Max(maxY, y);
                            if (!(cleanPixel.Red > cleanPixel.Green && cleanPixel.Red > cleanPixel.Blue))
                                placeholderLikePixels++;
                        }
                        else if (previewPixel.Alpha != 0)
                        {
                            previewPlaceholderPixels++;
                        }
                    }
                }

                int centerX = (minX + maxX) / 2;
                int centerY = (minY + maxY) / 2;
                SKColor cleanCenter = cleanPixels.GetPixel(centerX, centerY);
                Assert.Multiple(() =>
                {
                    Assert.That(cleanDrawn, Is.GreaterThan(0), "The 2D content must still be drawn.");
                    Assert.That(
                        cleanCenter.Red,
                        Is.GreaterThan(200),
                        "The 2D red rectangle is at the center of what the clean snapshot draws."
                    );
                    Assert.That(
                        previewPixels.GetPixel(centerX, centerY),
                        Is.EqualTo(cleanCenter),
                        "The 2D red rectangle is in both pictures."
                    );
                    Assert.That(
                        placeholderLikePixels,
                        Is.Zero,
                        "The clean snapshot must not contain any placeholder pixels."
                    );
                    Assert.That(
                        previewPlaceholderPixels,
                        Is.GreaterThan(0),
                        "The control: the preview has placeholder pixels where the clean snapshot is empty."
                    );
                });
                device.Verify(
                    c =>
                        c.CreateTextureArray(
                            It.IsAny<int>(),
                            It.IsAny<int>(),
                            It.IsAny<uint>(),
                            It.IsAny<TextureFormat>()
                        ),
                    Times.AtLeastOnce,
                    "The control must exercise a real 3D allocation failure."
                );
            }
            finally
            {
                RenderTarget.ExchangeAllocationContext(allocationContext);
                GraphicsContextFactory.ExchangeInstalledGraphics(previous);
            }
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Presentation_OnlyReplays3DFrames_WhenSwitchingBetweenRenderedAndCachedFrames(bool embedded)
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            static void Add(Scene scene, Drawable drawable, int start)
            {
                var element = new Element
                {
                    Start = { Value = MediaTime.FromSeconds(start) },
                    Length = { Value = MediaTime.FromSeconds(1) },
                };
                element.AddObject(drawable);
                scene.Children.Add(element);
            }

            var nested = new Scene(160, 120, string.Empty);
            var scene3D = new Scene3D { RenderWidth = { Value = 160 }, RenderHeight = { Value = 120 } };
            if (embedded)
                Add(nested, scene3D, 0);
            var scene = new Scene(160, 120, string.Empty);
            Add(
                scene,
                new RectShape
                {
                    Width = { Value = 160 },
                    Height = { Value = 120 },
                    Fill =
                    {
                        Value = new DrawableBrush(
                            embedded ? new SceneDrawable { ReferencedScene = { Value = nested } } : scene3D
                        ),
                    },
                },
                0
            );
            Add(
                scene,
                new RectShape
                {
                    Width = { Value = 60 },
                    Height = { Value = 50 },
                    Fill = { Value = new SolidColorBrush(Colors.Red) },
                    FilterEffect = { Value = new Blur { Sigma = { Value = new Size(2, 2) } } },
                },
                1
            );

            using var renderer = new SceneRenderer(scene, TestFonts.RenderServices, RenderIntent.Preview)
            {
                CacheOptions = RenderCacheOptions.Enabled,
            };
            for (int pass = 0; pass < 2; pass++)
            {
                foreach (int second in new[] { 0, 1 })
                {
                    var frame = renderer.Compositor.EvaluateGraphics(MediaTime.FromSeconds(second));
                    if (pass == 0)
                        renderer.Render(frame);
                    else
                        renderer.UpdateFrame(frame); // The frame-cache hit path only evaluates resources.
                    using Bitmap? clean = renderer.SnapshotWithoutGizmos();
                    Assert.That(
                        clean is not null,
                        Is.EqualTo(second == 0),
                        "Only 3D content needs a separate image, including when returning from another cached frame."
                    );
                }
            }
        });
    }

    private static string RenderAndHash(SceneRenderer renderer)
    {
        using (renderer)
        {
            renderer.Render(renderer.Compositor.EvaluateGraphics(MediaTime.Zero));
            using Bitmap snapshot = renderer.Snapshot();
            return HashBitmap(snapshot);
        }
    }

    private static string HashBitmap(Bitmap snapshot)
    {
        using Bitmap srgb = snapshot.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Unpremul, BitmapColorSpace.Srgb);
        return Convert.ToHexString(SHA256.HashData(srgb.GetPixelSpan()));
    }

    private static byte[] RenderPixels(Scene scene)
    {
        using var renderer = new SceneRenderer(scene, TestFonts.RenderServices, RenderIntent.Preview);
        renderer.Render(renderer.Compositor.EvaluateGraphics(MediaTime.Zero));
        using Bitmap snapshot = renderer.Snapshot();
        using Bitmap srgb = snapshot.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Unpremul, BitmapColorSpace.Srgb);
        return srgb.GetPixelSpan().ToArray();
    }
}
