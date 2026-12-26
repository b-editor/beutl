using System.Numerics;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Backend.Vulkan;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Gizmo;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Primitives;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.Graphics3DTests;

[TestFixture]
[NonParallelizable]
public sealed class Scene3DAsyncFlushTests
{
    private const int Width = 64;
    private const int Height = 48;

    [Test]
    public void SameContextGpuRender_AvoidsSynchronousSourceFlushAndFenceWaits()
    {
        GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            GpuResourceReclaimQueue.FlushAndDrain();
            Scene3D scene = CreateScene(Colors.Red, new Color(255, 16, 32, 48));
            using var resource = (Scene3D.Resource)scene.ToResource(CompositionContext.Default);
            using var sceneNode = new Scene3DRenderNode(resource);
            using var overlay = new EllipseRenderNode(new Rect(4, 4, 16, 12), Brushes.Resource.White, null);
            using var root = new ContainerRenderNode();
            root.AddChild(sceneNode);
            root.AddChild(overlay);

            using RenderTarget target = RenderTarget.Create(Width, Height)
                ?? throw new InvalidOperationException("Could not create the GPU render target.");
            using var renderer = CreateRenderer(root);

            var flushes = new List<ImmediateCanvasFlushKind>();
            var vkEvents = new List<VulkanCommandPoolEvent>();
            using (ImmediateCanvas.ObserveFlushes(flushes.Add))
            using (VulkanCommandPool.Observe(vkEvents.Add))
            using (ImmediateCanvas canvas = ImmediateCanvas.CreateExecutorManaged(
                       target, 1f, 1f, new Size(Width, Height), RenderIntent.Preview))
            {
                canvas.Clear();
                renderer.Render(canvas);
            }

            using Bitmap snapshot = target.Snapshot();
            Vector4 center = ReadLinearPixel(snapshot, Width / 2, Height / 2);
            Vector4 overlayPixel = ReadLinearPixel(snapshot, 12, 10);

            Assert.Multiple(() =>
            {
                Assert.That(flushes, Has.None.EqualTo(ImmediateCanvasFlushKind.SourceSurface),
                    "Same-context 3D-to-2D hand-off must not stall with a synchronous SourceSurface flush.");
                Assert.That(flushes, Has.None.EqualTo(ImmediateCanvasFlushKind.PrepareForSampling),
                    "Recording a 3D scene with 2D overlay must not trigger a synchronous sampling wait mid-frame.");
                Assert.That(vkEvents.Count(e => e == VulkanCommandPoolEvent.Submission), Is.GreaterThanOrEqualTo(1));
                Assert.That(vkEvents, Has.None.EqualTo(VulkanCommandPoolEvent.FenceWait),
                    "Submitting 3D work for Skia sampling must stay asynchronous on the Vulkan queue.");
                Assert.That(center.X, Is.GreaterThan(center.Z + 0.2f),
                    "The red 3D cube must render at the center of the scene.");
                Assert.That(overlayPixel.X, Is.GreaterThan(0.9f),
                    "The 2D overlay must composite over the 3D scene.");
                Assert.That(overlayPixel.Y, Is.GreaterThan(0.9f));
                Assert.That(overlayPixel.Z, Is.GreaterThan(0.9f));
            });
        });
    }

    [Test]
    public void ConsecutiveFramesWithoutIntermediateFlush_PreserveEachFramePixels()
    {
        GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            GpuResourceReclaimQueue.FlushAndDrain();
            Scene3D scene = CreateScene(Colors.Red, new Color(255, 180, 20, 20));
            using var resource = (Scene3D.Resource)scene.ToResource(CompositionContext.Default);
            using var sceneNode = new Scene3DRenderNode(resource);
            using var renderer = CreateRenderer(sceneNode);

            using RenderTarget frame1Target = RenderTarget.Create(Width, Height)!;
            using RenderTarget frame2Target = RenderTarget.Create(Width, Height)!;

            var flushes = new List<ImmediateCanvasFlushKind>();
            using (ImmediateCanvas.ObserveFlushes(flushes.Add))
            {
                // Frame 1: red scene queued onto frame1Target without flushing Skia.
                using (ImmediateCanvas canvas1 = ImmediateCanvas.CreateExecutorManaged(
                           frame1Target, 1f, 1f, new Size(Width, Height), RenderIntent.Preview))
                {
                    canvas1.Clear();
                    renderer.Render(canvas1);
                }

                // Frame 2: reuse the exact same Renderer3D and output texture for a blue scene
                // before Frame 1's Skia draw is read back.
                resource.BackgroundColor = new Color(255, 20, 20, 180);
                ((UnlitMaterial.Resource)resource.Objects[0].GetPartMaterial(0)!).Color = Colors.Blue;
                sceneNode.MarkChanged();

                using (ImmediateCanvas canvas2 = ImmediateCanvas.CreateExecutorManaged(
                           frame2Target, 1f, 1f, new Size(Width, Height), RenderIntent.Preview))
                {
                    canvas2.Clear();
                    renderer.Render(canvas2);
                }
            }

            using Bitmap frame1 = frame1Target.Snapshot();
            using Bitmap frame2 = frame2Target.Snapshot();
            Vector4 frame1Center = ReadLinearPixel(frame1, Width / 2, Height / 2);
            Vector4 frame1Corner = ReadLinearPixel(frame1, 2, 2);
            Vector4 frame2Center = ReadLinearPixel(frame2, Width / 2, Height / 2);
            Vector4 frame2Corner = ReadLinearPixel(frame2, 2, 2);

            Assert.Multiple(() =>
            {
                Assert.That(flushes, Has.None.EqualTo(ImmediateCanvasFlushKind.SourceSurface));
                Assert.That(frame1Center.X, Is.GreaterThan(0.8f), "Frame 1 cube must remain red.");
                Assert.That(frame1Center.Z, Is.LessThan(0.1f));
                Assert.That(frame1Corner.X, Is.GreaterThan(frame1Corner.Z + 0.2f), "Frame 1 background must remain red.");
                Assert.That(frame2Center.Z, Is.GreaterThan(0.8f), "Frame 2 cube must render blue.");
                Assert.That(frame2Center.X, Is.LessThan(0.1f));
                Assert.That(frame2Corner.Z, Is.GreaterThan(frame2Corner.X + 0.2f), "Frame 2 background must render blue.");
            });
        });
    }

    [Test]
    public void ConsecutiveFramesWithDofAndSeparateGizmoOverlay_AreDeterministicAndAvoidSourceFlush()
    {
        GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            GpuResourceReclaimQueue.FlushAndDrain();
            Scene3D scene = CreateScene(Colors.Lime, Colors.Black, withDofAndGizmo: true);
            using var resource = (Scene3D.Resource)scene.ToResource(CompositionContext.Default);
            using var sceneNode = new Scene3DRenderNode(resource);
            using var renderer = CreateRenderer(sceneNode);

            // Reference frame 1 (rendered with immediate readback).
            byte[] expectedFrame1;
            using (RenderTarget refTarget = RenderTarget.Create(Width, Height)!)
            {
                using (ImmediateCanvas canvas = ImmediateCanvas.CreateExecutorManaged(
                           refTarget, 1f, 1f, new Size(Width, Height), RenderIntent.Preview))
                {
                    canvas.Clear();
                    renderer.Render(canvas);
                }

                using Bitmap bmp = refTarget.Snapshot();
                expectedFrame1 = bmp.GetPixelSpan().ToArray();
            }

            // Now render frame 1 (green) and frame 2 (magenta, shifted cube) back-to-back without intermediate readback.
            using RenderTarget frame1Target = RenderTarget.Create(Width, Height)!;
            using RenderTarget frame2Target = RenderTarget.Create(Width, Height)!;
            var flushes = new List<ImmediateCanvasFlushKind>();
            using (ImmediateCanvas.ObserveFlushes(flushes.Add))
            {
                using (ImmediateCanvas canvas1 = ImmediateCanvas.CreateExecutorManaged(
                           frame1Target, 1f, 1f, new Size(Width, Height), RenderIntent.Preview))
                {
                    canvas1.Clear();
                    renderer.Render(canvas1);
                }

                resource.Objects[0].Position = new Vector3(1.5f, 0f, 0f);
                ((UnlitMaterial.Resource)resource.Objects[0].GetPartMaterial(0)!).Color = Colors.Magenta;
                sceneNode.MarkChanged();

                using (ImmediateCanvas canvas2 = ImmediateCanvas.CreateExecutorManaged(
                           frame2Target, 1f, 1f, new Size(Width, Height), RenderIntent.Preview))
                {
                    canvas2.Clear();
                    renderer.Render(canvas2);
                }
            }

            using Bitmap actualFrame1 = frame1Target.Snapshot();
            using Bitmap actualFrame2 = frame2Target.Snapshot();

            Assert.Multiple(() =>
            {
                Assert.That(flushes, Has.None.EqualTo(ImmediateCanvasFlushKind.SourceSurface),
                    "Neither RenderCore nor RenderGizmoOverlay may issue a synchronous SourceSurface flush on same-context GPU targets.");
                Assert.That(actualFrame1.GetPixelSpan().ToArray(), Is.EqualTo(expectedFrame1),
                    "Frame 1 DoF + separate gizmo overlay must remain bit-exact when Frame 2 executes before Frame 1 readback.");
                Assert.That(actualFrame2.GetPixelSpan().ToArray(), Is.Not.EqualTo(expectedFrame1),
                    "Frame 2 must reflect the updated object transform and color.");
            });
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ResizeAndDisposeBeforeFlush_DefersOutputTextureAndPreservesQueuedDraw(bool withDofAndGizmo)
    {
        GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            GpuResourceReclaimQueue.FlushAndDrain();
            Scene3D scene = CreateScene(Colors.Orange, new Color(255, 16, 48, 80), withDofAndGizmo);

            // Capture an untouched reference snapshot first.
            byte[] expected;
            using (var refResource = (Scene3D.Resource)scene.ToResource(CompositionContext.Default))
            using (var refNode = new Scene3DRenderNode(refResource))
            using (var refRenderer = CreateRenderer(refNode))
            using (RenderTarget refTarget = RenderTarget.Create(Width, Height)!)
            {
                using (ImmediateCanvas canvas = ImmediateCanvas.CreateExecutorManaged(
                           refTarget, 1f, 1f, new Size(Width, Height), RenderIntent.Preview))
                {
                    canvas.Clear();
                    refRenderer.Render(canvas);
                }

                using Bitmap refBitmap = refTarget.Snapshot();
                expected = refBitmap.GetPixelSpan().ToArray();
            }

            GpuResourceReclaimQueue.FlushAndDrain();
            using RenderTarget target = RenderTarget.Create(Width, Height)!;
            var resource = (Scene3D.Resource)scene.ToResource(CompositionContext.Default);
            int pendingAfterRender;
            int pendingAfterResize;
            try
            {
                using var sceneNode = new Scene3DRenderNode(resource);
                using var renderer = CreateRenderer(sceneNode);
                using (ImmediateCanvas canvas = ImmediateCanvas.CreateExecutorManaged(
                           target, 1f, 1f, new Size(Width, Height), RenderIntent.Preview))
                {
                    canvas.Clear();
                    renderer.Render(canvas);
                }

                pendingAfterRender = GpuResourceReclaimQueue.PendingCount;
                // Resize and dispose the 3D renderer while target's Skia draw is still unsubmitted.
                resource.Renderer!.Resize(Width * 2, Height * 2);
                pendingAfterResize = GpuResourceReclaimQueue.PendingCount;
            }
            finally
            {
                resource.Dispose();
            }

            using Bitmap actual = target.Snapshot();
            int pendingAfterSnapshot = GpuResourceReclaimQueue.PendingCount;

            int expectedDeferredOutputs = withDofAndGizmo ? 2 : 1;
            Assert.Multiple(() =>
            {
                Assert.That(pendingAfterResize - pendingAfterRender, Is.EqualTo(expectedDeferredOutputs),
                    "Retiring Skia-exposed 3D output textures must defer release until Skia completes its queued draw.");
                Assert.That(pendingAfterSnapshot, Is.Zero,
                    "The synchronizing readback must drain the deferred 3D output textures.");
                Assert.That(actual.GetPixelSpan().ToArray(), Is.EqualTo(expected),
                    "Resizing and disposing Renderer3D before flush must leave the queued frame pixels intact.");
            });
        });
    }

    [Test]
    public void CrossContextCpuTarget_FlushesSourceSurfaceAndRendersScene()
    {
        GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            GpuResourceReclaimQueue.FlushAndDrain();
            Scene3D scene = CreateScene(Colors.Red, new Color(255, 20, 40, 80));
            using var resource = (Scene3D.Resource)scene.ToResource(CompositionContext.Default);
            using var sceneNode = new Scene3DRenderNode(resource);
            using var renderer = new RenderNodeRenderer(sceneNode, new RenderNodeRenderRequest
            {
                Intent = RenderIntent.Preview,
                TargetDomain = new Rect(0, 0, Width, Height),
                OutputScale = 1,
                MaxWorkingScale = 1,
                CacheOptions = RenderCacheOptions.Disabled,
                Purpose = RenderRequestPurpose.Frame,
            }, new CpuRenderTargetFactory());

            var flushes = new List<ImmediateCanvasFlushKind>();
            using var destination = new CpuRenderTarget(new PixelSize(Width, Height));
            using (ImmediateCanvas.ObserveFlushes(flushes.Add))
            using (var canvas = new ImmediateCanvas(destination, RenderIntent.Preview, logicalSize: new Size(Width, Height)))
            {
                canvas.Clear();
                renderer.Render(canvas);
            }

            using Bitmap snapshot = destination.Snapshot();
            Vector4 center = ReadLinearPixel(snapshot, Width / 2, Height / 2);

            Assert.Multiple(() =>
            {
                Assert.That(flushes, Does.Contain(ImmediateCanvasFlushKind.SourceSurface),
                    "A GPU 3D surface copied into a CPU target crosses contexts and must keep its source flush.");
                Assert.That(center.X, Is.GreaterThan(0.8f),
                    "The red 3D cube must transfer accurately into the CPU target.");
                Assert.That(center.Z, Is.LessThan(0.1f));
            });
        });
    }

    [Test]
    public async Task AsyncReadbackPipeline_MatchesSynchronousSnapshotAcrossConsecutiveFrames()
    {
        GpuTestEnvironment.EnsureAvailable();
        (byte[][] expectedFrames, Task<Bitmap>[] asyncTasks, RenderTarget[] targets) =
            GpuTestEnvironment.InvokeOnRenderThread(() =>
            {
                GpuResourceReclaimQueue.FlushAndDrain();
                Color[] cubeColors = [Colors.Red, Colors.Lime, Colors.Blue];
                var expected = new byte[cubeColors.Length][];
                var pending = new Task<Bitmap>[cubeColors.Length];
                var ownedTargets = new RenderTarget[cubeColors.Length];

                Scene3D scene = CreateScene(cubeColors[0], new Color(255, 16, 24, 32));
                using var resource = (Scene3D.Resource)scene.ToResource(CompositionContext.Default);
                using var sceneNode = new Scene3DRenderNode(resource);
                using var renderer = CreateRenderer(sceneNode);

                for (int i = 0; i < cubeColors.Length; i++)
                {
                    ((UnlitMaterial.Resource)resource.Objects[0].GetPartMaterial(0)!).Color = cubeColors[i];
                    resource.Objects[0].Rotation = new Vector3(i * 15f, i * 25f, 0f);
                    sceneNode.MarkChanged();

                    using RenderTarget refTarget = RenderTarget.Create(Width, Height)!;
                    using (ImmediateCanvas canvas = ImmediateCanvas.CreateExecutorManaged(
                               refTarget, 1f, 1f, new Size(Width, Height), RenderIntent.Preview))
                    {
                        canvas.Clear();
                        renderer.Render(canvas);
                    }

                    using Bitmap refBmp = refTarget.Snapshot();
                    expected[i] = refBmp.GetPixelSpan().ToArray();
                }

                for (int i = 0; i < cubeColors.Length; i++)
                {
                    ((UnlitMaterial.Resource)resource.Objects[0].GetPartMaterial(0)!).Color = cubeColors[i];
                    resource.Objects[0].Rotation = new Vector3(i * 15f, i * 25f, 0f);
                    sceneNode.MarkChanged();

                    RenderTarget target = RenderTarget.Create(Width, Height)!;
                    ownedTargets[i] = target;
                    using (ImmediateCanvas canvas = ImmediateCanvas.CreateExecutorManaged(
                               target, 1f, 1f, new Size(Width, Height), RenderIntent.Preview))
                    {
                        canvas.Clear();
                        renderer.Render(canvas);
                    }

                    pending[i] = target.SnapshotAsync(drainReclaimOnCompletion: true);
                }

                return (expected, pending, ownedTargets);
            });

        try
        {
            for (int i = 0; i < asyncTasks.Length; i++)
            {
                using Bitmap actual = await asyncTasks[i].WaitAsync(TimeSpan.FromSeconds(10));
                Assert.That(actual.GetPixelSpan().ToArray(), Is.EqualTo(expectedFrames[i]),
                    $"Async readback frame {i} must match synchronous snapshot byte-for-byte.");
            }
        }
        finally
        {
            GpuTestEnvironment.InvokeOnRenderThread(() =>
            {
                foreach (RenderTarget target in targets)
                    target.Dispose();
                GpuResourceReclaimQueue.FlushAndDrain();
            });
        }
    }

    private static Scene3D CreateScene(Color cubeColor, Color backgroundColor, bool withDofAndGizmo = false)
    {
        var camera = new PerspectiveCamera
        {
            Position = { Value = new Vector3(0, 0, -6) },
            Target = { Value = Vector3.Zero },
            Up = { Value = -Vector3.UnitY },
        };
        if (withDofAndGizmo)
        {
            camera.DepthOfField.Value = true;
            camera.FocusMode.Value = CameraFocusMode.Distance;
            camera.FocusDistance.Value = 30f;
            camera.BlurRadius.Value = 8f;
        }

        var cube = new Cube3D
        {
            Width = { Value = 2.5f },
            Height = { Value = 2.5f },
            Depth = { Value = 2.5f },
            Material =
            {
                Value = new UnlitMaterial
                {
                    Color = { Value = cubeColor },
                    AlphaMode = { Value = AlphaMode.Opaque },
                },
            },
        };

        var scene = new Scene3D
        {
            RenderWidth = { Value = Width },
            RenderHeight = { Value = Height },
            BackgroundColor = { Value = backgroundColor },
            AntiAliasing = { Value = AntiAliasingMode.Off },
            Camera = { Value = camera },
        };
        scene.Objects.Add(cube);

        if (withDofAndGizmo)
        {
            scene.GizmoTarget.Value = cube.Id.Value;
            scene.GizmoMode.Value = GizmoMode.Translate;
        }

        return scene;
    }

    private static RenderNodeRenderer CreateRenderer(RenderNode root)
        => new(root, new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Preview,
            TargetDomain = new Rect(0, 0, Width, Height),
            OutputScale = 1,
            MaxWorkingScale = 1,
            CacheOptions = RenderCacheOptions.Disabled,
            Purpose = RenderRequestPurpose.Frame,
        });

    private static Vector4 ReadLinearPixel(Bitmap bitmap, int x, int y)
    {
        int offset = ((y * bitmap.Width) + x) * 4;
        ReadOnlySpan<ushort> pixels = bitmap.GetPixelSpan<ushort>();
        return new Vector4(
            (float)BitConverter.UInt16BitsToHalf(pixels[offset]),
            (float)BitConverter.UInt16BitsToHalf(pixels[offset + 1]),
            (float)BitConverter.UInt16BitsToHalf(pixels[offset + 2]),
            (float)BitConverter.UInt16BitsToHalf(pixels[offset + 3]));
    }

    private sealed class CpuRenderTarget(PixelSize size)
        : RenderTarget(
            SKSurface.Create(new SKImageInfo(
                size.Width, size.Height, SKColorType.RgbaF16, SKAlphaType.Premul, SKColorSpace.CreateSrgbLinear()))
            ?? throw new InvalidOperationException("Could not create CPU test render target."),
            size.Width,
            size.Height);

    private sealed class CpuRenderTargetFactory : IRenderTargetFactory
    {
        public RenderTarget? Create(RenderTargetAllocationDescriptor descriptor)
            => new CpuRenderTarget(descriptor.DeviceSize);
    }
}
