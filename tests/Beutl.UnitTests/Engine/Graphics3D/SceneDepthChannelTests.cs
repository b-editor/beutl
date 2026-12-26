using System.Numerics;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Graphics.Shapes;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Primitives;
using Beutl.Media;

namespace Beutl.UnitTests.Engine.Graphics3D;

[TestFixture]
public class SceneDepthChannelTests
{
    [Test]
    public void PerspectiveCamera_ResolveFocusDistance_HonorsTargetAndDistanceModes()
    {
        var camera = new PerspectiveCamera
        {
            Position = { Value = new Vector3(0, 0, -500) },
            Target = { Value = new Vector3(0, 0, 100) },
            FocusMode = { Value = CameraFocusMode.Target },
            FocusDistance = { Value = 1234f },
        };

        using PerspectiveCamera.Resource resource = (PerspectiveCamera.Resource)
            camera.ToResource(CompositionContext.Default);
        Assert.That(resource.ResolveFocusDistance(), Is.EqualTo(600f).Within(1e-3f));

        camera.FocusMode.Value = CameraFocusMode.Distance;
        bool changed = false;
        resource.Reconcile(camera, CompositionContext.Default, ref changed);
        Assert.That(resource.ResolveFocusDistance(), Is.EqualTo(1234f).Within(1e-3f));
    }

    [Test]
    public void RenderGraph_DoesNotRequireDepth_WhenNoConsumerOrCameraDofIsActive()
    {
        var scene = CreateBasicScene();
        using Scene3D.Resource resource = scene.ToResource(CompositionContext.Default);
        using var root = new ContainerRenderNode();
        using (var graphics = new GraphicsContext2D(root, new Size(128, 128)))
        {
            graphics.DrawDrawable(resource);
        }

        using CompiledRenderRequest compiled = CompileRequest(root);
        Assert.That(compiled.DepthRequiredFragments, Is.Empty);
    }

    [Test]
    public void RenderGraph_RequiresDepth_WhenPerspectiveCameraDepthOfFieldIsEnabled()
    {
        var scene = CreateBasicScene();
        var camera = (PerspectiveCamera)scene.Camera.Value!;
        camera.DepthOfField.Value = true;
        camera.BlurRadius.Value = 8f;

        using Scene3D.Resource resource = scene.ToResource(CompositionContext.Default);
        using var root = new ContainerRenderNode();
        using (var graphics = new GraphicsContext2D(root, new Size(128, 128)))
        {
            graphics.DrawDrawable(resource);
        }

        using CompiledRenderRequest compiled = CompileRequest(root);
        Assert.That(compiled.DepthRequiredFragments, Is.Not.Empty);
    }

    [Test]
    public void RenderGraph_PropagatesDepthMetadata_ThroughColorFilterOpacityBloomAndTransform()
    {
        var scene = CreateBasicScene();
        var group = (FilterEffectGroup)scene.FilterEffect.Value!;
        group.Children.Add(new Brightness { Amount = { Value = 110f } });
        group.Children.Add(new Bloom { Radius = { Value = 8f }, UseDepth = { Value = false } });
        group.Children.Add(new Bokeh { Radius = { Value = 10f }, DepthMode = { Value = BokehDepthMode.SceneDepth } });

        using Scene3D.Resource resource = scene.ToResource(CompositionContext.Default);
        using var root = new ContainerRenderNode();
        using (var graphics = new GraphicsContext2D(root, new Size(128, 128)))
        {
            graphics.DrawDrawable(resource);
        }

        using CompiledRenderRequest compiled = CompileRequest(root);
        Assert.That(compiled.DepthRequiredFragments, Is.Not.Empty);
        Assert.That(
            compiled.Graph.Fragments.Any(static f =>
                f.Kind == RenderFragmentKind.OpaqueSource && f.DepthMetadata.HasValue
            ),
            Is.True
        );
        Assert.That(compiled.Graph.Fragments.Any(static f => f.RequestsDepth), Is.True);
    }

    [Test]
    public void RenderGraph_PropagatesDepthMetadata_ThroughBloomAndStopsAtDepthMask()
    {
        // Bloom preserves depth for downstream DisplacementMapEffect (two depth-reading stages).
        var bloomScene = CreateBasicScene();
        var bloomGroup = (FilterEffectGroup)bloomScene.FilterEffect.Value!;
        bloomGroup.Children.Add(new Bloom { Radius = { Value = 8f }, UseDepth = { Value = true } });
        bloomGroup.Children.Add(
            new DisplacementMapEffect
            {
                MapSource = { Value = DisplacementMapSource.SceneDepth },
                DepthNear = { Value = 100f },
                DepthFar = { Value = 1500f },
            }
        );

        using (Scene3D.Resource resource = bloomScene.ToResource(CompositionContext.Default))
        using (var root = new ContainerRenderNode())
        {
            using (var graphics = new GraphicsContext2D(root, new Size(128, 128)))
            {
                graphics.DrawDrawable(resource);
            }

            using CompiledRenderRequest compiled = CompileRequest(root);
            Assert.That(compiled.Graph.Fragments.Count(static f => f.RequestsDepth), Is.EqualTo(2));
            Assert.That(compiled.DepthRequiredFragments, Is.Not.Empty);
        }

        // DepthMask removes masked-out pixels, so it does not advertise unchanged depth downstream.
        var maskScene = CreateBasicScene();
        var maskGroup = (FilterEffectGroup)maskScene.FilterEffect.Value!;
        maskGroup.Children.Add(new DepthMask { NearDistance = { Value = 100f }, FarDistance = { Value = 1500f } });
        maskGroup.Children.Add(
            new DisplacementMapEffect
            {
                MapSource = { Value = DisplacementMapSource.SceneDepth },
                DepthNear = { Value = 100f },
                DepthFar = { Value = 1500f },
            }
        );

        using (Scene3D.Resource resource = maskScene.ToResource(CompositionContext.Default))
        using (var root = new ContainerRenderNode())
        {
            using (var graphics = new GraphicsContext2D(root, new Size(128, 128)))
            {
                graphics.DrawDrawable(resource);
            }

            using CompiledRenderRequest compiled = CompileRequest(root);
            Assert.That(compiled.Graph.Fragments.Count(static f => f.RequestsDepth), Is.EqualTo(1));
            Assert.That(compiled.DepthRequiredFragments, Is.Not.Empty);
        }
    }

    [Test]
    public void DepthAwareEffects_FallBackCleanly_OnPure2DDrawableWithoutDepth()
    {
        var rect = new RectShape
        {
            Width = { Value = 64 },
            Height = { Value = 64 },
            Fill = { Value = new SolidColorBrush(Colors.White) },
        };
        var group = (FilterEffectGroup)rect.FilterEffect.Value!;
        group.Children.Add(new DepthMask());
        group.Children.Add(new DisplacementMapEffect { MapSource = { Value = DisplacementMapSource.SceneDepth } });
        group.Children.Add(new Bloom { UseDepth = { Value = true } });
        group.Children.Add(new Bokeh { DepthMode = { Value = BokehDepthMode.SceneDepth } });

        using RectShape.Resource resource = rect.ToResource(CompositionContext.Default);
        using var root = new ContainerRenderNode();
        using (var graphics = new GraphicsContext2D(root, new Size(128, 128)))
        {
            graphics.DrawDrawable(resource);
        }

        using CompiledRenderRequest compiled = CompileRequest(root);
        Assert.That(compiled.DepthRequiredFragments, Is.Empty);
        Assert.That(compiled.Graph.Fragments.Any(static f => f.RequestsDepth), Is.False);
    }

    [Test]
    public void GlslScriptEffect_DetectsOptionalDepthTextureBinding()
    {
        var effect = new GLSLScriptEffect
        {
            FragmentShader =
            {
                Value = """
                    #version 450
                    layout(location = 0) in vec2 fragCoord;
                    layout(location = 0) out vec4 outColor;
                    layout(set = 0, binding = 0) uniform sampler2D srcTexture;
                    layout(set = 0, binding = 1) uniform sampler2D depthTexture;
                    layout(push_constant) uniform PushConstants {
                        float progress;
                        float duration;
                        float time;
                        float width;
                        float height;
                        float scale;
                    } pc;
                    void main() {
                        float d = texture(depthTexture, fragCoord).r;
                        outColor = vec4(texture(srcTexture, fragCoord).rgb, d > 0.0 ? 1.0 : 0.0);
                    }
                    """,
            },
        };

        ScriptCompilationResult validation = effect.ValidateScript(effect.FragmentShader.Value);
        if (validation.Status == ScriptCompilationStatus.Unavailable)
            Assert.Ignore("shaderc is unavailable in this test environment.");

        Assert.That(validation.Status, Is.EqualTo(ScriptCompilationStatus.Compiled), validation.Error);
        using var resource = (GLSLScriptEffect.Resource)effect.ToResource(CompositionContext.Default);
        Assert.That(resource._program, Is.Not.Null);
        Assert.That(resource._usesDepth, Is.True);
    }

    private static Scene3D CreateBasicScene()
    {
        var scene = new Scene3D { RenderWidth = { Value = 128 }, RenderHeight = { Value = 128 } };
        scene.Objects.Add(
            new Cube3D
            {
                Width = { Value = 100 },
                Height = { Value = 100 },
                Depth = { Value = 100 },
            }
        );
        return scene;
    }

    private static CompiledRenderRequest CompileRequest(RenderNode root)
    {
        var request = new RenderRequest(
            new RenderRequestOptions(
                RenderIntent.Preview,
                RenderRequestPurpose.Frame,
                outputScale: 1f,
                maxWorkingScale: 1f,
                targetDomain: new Rect(0, 0, 128, 128),
                requestedRegion: new Rect(0, 0, 128, 128),
                supports3DRendering: true
            )
        );
        try
        {
            RecordedRenderGraph graph = new RenderRequestRecorder(request).Record(root);
            return new RenderRequestCompiler().Compile(request, graph);
        }
        catch
        {
            request.Dispose();
            throw;
        }
    }
}
