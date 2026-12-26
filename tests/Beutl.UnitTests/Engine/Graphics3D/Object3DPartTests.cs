using System.Numerics;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Graphics.Shapes;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Meshes;
using Beutl.Graphics3D.Models;
using Beutl.Graphics3D.Primitives;
using Beutl.Graphics3D.Textures;
using Beutl.Media;
using Beutl.UnitTests.Engine.Graphics.Backend;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics3D;

// An object can draw several parts, each a mesh with its own material, as an extruded shape draws its faces and
// its side walls. Every pass and picking treat each part by its own material.
[TestFixture]
public class Object3DPartTests
{
    // Under the default camera a 1080-high frame shows the z = 0 plane at one unit per pixel; these frames show
    // ten units per pixel.
    private const int FrameWidth = 192;
    private const int FrameHeight = 108;

    private const int ShadowFrameWidth = 320;
    private const int ShadowFrameHeight = 240;

    [Test]
    public void AnObjectOfOneMesh_IsOnePartOfThatMeshAndItsMaterial()
    {
        using var cube = (Object3D.Resource)new Cube3D().ToResource(CompositionContext.Default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cube.PartCount, Is.EqualTo(1));
            Assert.That(cube.GetPartMesh(0), Is.SameAs(cube.GetMesh()));
            Assert.That(cube.GetPartMaterial(0), Is.SameAs(cube.Material));
        }
    }

    // Red and blue boxes side by side, drawn by the geometry pass when lit, or by the transparent pass when unlit.
    [TestCase(false)]
    [TestCase(true)]
    public void BothParts_ShowWhereTheirMeshesAre(bool unlit)
    {
        IGraphicsContext graphics = RequireRenderer();
        Material3D Colored(Color color) =>
            unlit ? new UnlitMaterial { Color = { Value = color } } : new PBRMaterial { Albedo = { Value = color } };

        using Bitmap frame = Render(
            graphics,
            new PerspectiveCamera(),
            [SideBySide(Colored(Colors.Red), Colored(Colors.Blue))],
            [],
            Colors.Black
        );

        using (Assert.EnterMultipleScope())
        {
            AssertColorAt(frame, FrontOf(-300), (255, 0, 0), "the first part");
            AssertColorAt(frame, FrontOf(300), (0, 0, 255), "the second part");
            AssertColorAt(frame, FrontOf(0), (0, 0, 0), "the gap between them");
        }
    }

    // A half-transparent blue part blends over a green background in the transparent pass, while the opaque red
    // part beside it stays as the geometry pass drew it.
    [Test]
    public void ATransparentPart_BlendsOverWhatIsBehindIt_AndTheOpaquePartStaysOpaque()
    {
        IGraphicsContext graphics = RequireRenderer();

        using Bitmap frame = Render(
            graphics,
            new PerspectiveCamera(),
            [
                SideBySide(
                    new PBRMaterial { Albedo = { Value = Colors.Red } },
                    new UnlitMaterial { Color = { Value = Colors.Blue }, Opacity = { Value = 0.5f } }
                ),
            ],
            [],
            new Color(255, 0, 255, 0)
        );

        using (Assert.EnterMultipleScope())
        {
            AssertColorAt(frame, FrontOf(-300), (255, 0, 0), "the opaque part");
            AssertColorAt(frame, FrontOf(300), (0, 128, 128), "the transparent part over the background");
            AssertColorAt(frame, FrontOf(0), (0, 255, 0), "the background");
        }
    }

    // Two flat boxes over a floor, a light above them: the first part casts a shadow on the left half of the
    // frame, and the second on the right half unless its material draws nothing.
    [TestCase("Directional")]
    [TestCase("Point")]
    public void APartWithAnInvisibleMaterial_CastsNoShadow_WhileTheOtherPartCastsOne(string lightType)
    {
        IGraphicsContext graphics = RequireRenderer();

        (int Left, int Right) hidden = CountShadowedPixels(graphics, lightType, static () =>
            new UnlitMaterial { Opacity = { Value = 0 } }
        );
        (int Left, int Right) shown = CountShadowedPixels(graphics, lightType, static () => new PBRMaterial());

        TestContext.Out.WriteLine($"{lightType}: hidden {hidden}, shown {shown}");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(hidden.Left, Is.GreaterThan(300), "The first part casts its shadow.");
            Assert.That(shown.Right, Is.GreaterThan(300), "Shown, the second part casts a shadow on the right.");
            Assert.That(hidden.Right, Is.LessThan(shown.Right / 50), "Hidden, the second part casts none.");
        }
    }

    // Both parts bind the one material resource in the same frame, which must draw what two resources do.
    [TestCase(false)]
    [TestCase(true)]
    public void AMaterialSharedByBothParts_DrawsWhatTwoEqualMaterialsDraw(bool unlit)
    {
        IGraphicsContext graphics = RequireRenderer();
        Material3D CreateMaterial() =>
            unlit
                ? new UnlitMaterial { Color = { Value = new Color(255, 200, 120, 60) } }
                : new PBRMaterial { Albedo = { Value = new Color(255, 200, 120, 60) }, Roughness = { Value = 0.3f } };
        Light3D[] Lights() =>
            [new DirectionalLight3D { Direction = { Value = Vector3.Normalize(new Vector3(1, 1, 2)) } }];

        TwoPartTestObject3D sharing = SideBySide(CreateMaterial(), null);
        TwoPartTestObject3D separate = SideBySide(CreateMaterial(), CreateMaterial());
        using (var resource = (TwoPartTestObject3D.Resource)sharing.ToResource(CompositionContext.Default))
            Assert.That(resource.GetPartMaterial(1), Is.SameAs(resource.GetPartMaterial(0)));

        using Bitmap shared = Render(graphics, new PerspectiveCamera(), [sharing], Lights(), Colors.Black);
        using Bitmap own = Render(graphics, new PerspectiveCamera(), [separate], Lights(), Colors.Black);

        Span<byte> sharedBytes = shared.GetPixelSpan();
        Span<byte> ownBytes = own.GetPixelSpan();
        int largest = 0;
        int at = -1;
        int lit = 0;
        for (int i = 0; i < sharedBytes.Length; i++)
        {
            int difference = Math.Abs(sharedBytes[i] - ownBytes[i]);
            if (difference > largest)
                (largest, at) = (difference, i);
            if (i % 4 != 3 && ownBytes[i] > 0)
                lit++;
        }

        Assert.That(lit, Is.GreaterThan(1000), "The parts must draw something to compare.");
        Assert.That(
            largest,
            Is.LessThanOrEqualTo(2),
            $"The largest difference is {largest} at pixel ({at / 4 % FrameWidth}, {at / 4 / FrameWidth}), channel {at % 4}."
        );
    }

    [TestCase(-300f, true)]
    [TestCase(0f, false)]
    [TestCase(300f, true)]
    public void ARayThroughEitherPart_HitsTheObject(float x, bool expected)
    {
        using var resource = (Object3D.Resource)
            SideBySide(new PBRMaterial(), new PBRMaterial()).ToResource(CompositionContext.Default);
        using Camera3D.Resource camera = CreateDefaultCamera();
        var point = new Point(960 + x, 540);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                HitTester3D.HitTest(point, 1920, 1080, camera, [resource]),
                Is.SameAs(expected ? resource : null)
            );
            Assert.That(
                HitTester3D.HitTestWithPath(point, 1920, 1080, camera, [resource]),
                Is.EqualTo(expected ? [resource] : Array.Empty<Object3D.Resource>())
            );
        }
    }

    // A wall stands behind both parts; the ray through the part that draws nothing reaches it.
    [TestCase(-300f, false)]
    [TestCase(300f, true)]
    public void APartWithAnInvisibleMaterial_LetsTheRayThrough(float x, bool reachesTheWall)
    {
        using var resource = (Object3D.Resource)
            SideBySide(new PBRMaterial(), new UnlitMaterial { Opacity = { Value = 0 } })
                .ToResource(CompositionContext.Default);
        var wallObject = new Cube3D
        {
            Width = { Value = 2000 },
            Height = { Value = 2000 },
            Depth = { Value = 10 },
            Position = { Value = new Vector3(0, 0, 500) },
        };
        using var wall = (Object3D.Resource)wallObject.ToResource(CompositionContext.Default);
        using Camera3D.Resource camera = CreateDefaultCamera();

        Object3D.Resource? hit = HitTester3D.HitTest(new Point(960 + x, 540), 1920, 1080, camera, [resource, wall]);

        Assert.That(hit, Is.SameAs(reachesTheWall ? wall : resource));
    }

    // Two quads turned away from the camera, as a Plane3D turned -90 degrees about X: rendering culls the one
    // whose material is one-sided and shows the double-sided one.
    [TestCase(0)]
    [TestCase(1)]
    public void Culling_FollowsTheMaterialOfEachPart(int doubleSidedPart)
    {
        var obj = new TwoPartTestObject3D
        {
            FirstMesh = { Value = AwayFacingQuad(-300) },
            SecondMesh = { Value = AwayFacingQuad(300) },
            Material = { Value = new UnlitMaterial() },
            SecondMaterial = { Value = new UnlitMaterial() },
        };
        using var resource = (TwoPartTestObject3D.Resource)obj.ToResource(CompositionContext.Default);
        // The only double-sided material is an unlit one showing an object's own content.
        using var content = (TextureSource.Resource)new DrawableTextureSource().ToResource(CompositionContext.Default);
        var doubleSided = (UnlitMaterial.Resource)resource.GetPartMaterial(doubleSidedPart)!;
        doubleSided.ContentMap = content;
        using Camera3D.Resource camera = CreateDefaultCamera();

        Assert.That(doubleSided.IsDoubleSided, Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                HitTester3D.HitTest(new Point(960 - 300, 540), 1920, 1080, camera, [resource]),
                Is.SameAs(doubleSidedPart == 0 ? resource : null),
                "the first part"
            );
            Assert.That(
                HitTester3D.HitTest(new Point(960 + 300, 540), 1920, 1080, camera, [resource]),
                Is.SameAs(doubleSidedPart == 1 ? resource : null),
                "the second part"
            );
        }
    }

    // The ray meets the object's transparent second part and a rival box in the same place, at exactly the same
    // distance. Of two transparent surfaces at one depth the later is drawn on top unless the earlier wrote depth,
    // so the material deciding is the second part's, not the first part's opaque one.
    [TestCase(false)]
    [TestCase(true)]
    public void AtEqualDepth_ThePartTheRayMetDecidesWhatShows(bool rivalFirst)
    {
        var obj = new TwoPartTestObject3D
        {
            // Off the ray.
            FirstMesh = { Value = Box(new Vector3(200), new Vector3(-400, 0, 0)) },
            // The same mesh as the rival's, so both hits come to the same float.
            SecondMesh =
            {
                Value = new CubeMesh
                {
                    Width = { Value = 200 },
                    Height = { Value = 200 },
                    Depth = { Value = 200 },
                },
            },
            Material = { Value = new PBRMaterial() },
            SecondMaterial = { Value = new TransparentMaterial() },
        };
        // Drawn first, an unlit box writes depth and hides the part; drawn second, a transparent one shows over it.
        var rivalObject = new Cube3D
        {
            Material = { Value = rivalFirst ? new UnlitMaterial() : new TransparentMaterial() },
        };
        using var resource = (Object3D.Resource)obj.ToResource(CompositionContext.Default);
        using var rival = (Object3D.Resource)rivalObject.ToResource(CompositionContext.Default);
        using Camera3D.Resource camera = CreateDefaultCamera();
        Object3D.Resource[] objects = rivalFirst ? [rival, resource] : [resource, rival];

        Assert.That(HitTester3D.HitTest(new Point(960, 540), 1920, 1080, camera, objects), Is.SameAs(rival));
    }

    [Test]
    public void Recording_PreparesATextureOnlyTheSecondPartUses()
    {
        var texture = new DrawableTextureSource
        {
            Drawable =
            {
                Value = new RectShape
                {
                    Width = { Value = 5 },
                    Height = { Value = 3 },
                    Fill = { Value = Brushes.Red },
                },
            },
            TextureWidth = { Value = 11 },
            TextureHeight = { Value = 7 },
        };
        TwoPartTestObject3D obj = SideBySide(
            new BasicMaterial(),
            new BasicMaterial { DiffuseMap = { Value = texture } }
        );
        var scene = new Scene3D { RenderWidth = { Value = 32 }, RenderHeight = { Value = 24 } };
        using var resource = (Scene3D.Resource)scene.ToResource(CompositionContext.Default);
        resource.Objects.Add((Object3D.Resource)obj.ToResource(CompositionContext.Default));
        using var node = new Scene3DRenderNode(resource);
        using var request = new RenderRequest(
            new RenderRequestOptions(
                RenderIntent.Preview,
                RenderRequestPurpose.Frame,
                targetDomain: new Rect(0, 0, 32, 24),
                cachePolicy: RenderCacheOptions.Disabled
            )
        );

        RecordedRenderGraph graph = new RenderRequestRecorder(request).Record(node);

        Assert.That(
            graph.NestedRequests.Select(static nested => nested.Request.Options.TargetDomain),
            Is.EqualTo(new Rect?[] { new Rect(0, 0, 11, 7) })
        );
    }

    internal static IGraphicsContext RequireRenderer()
    {
        IGraphicsContext graphics = VulkanTestEnvironment.EnsureAvailable();
        if (!graphics.Supports3DRendering)
            Assert.Ignore("3D rendering is unavailable.");
        return graphics;
    }

    internal static Camera3D.Resource CreateDefaultCamera() =>
        (Camera3D.Resource)new PerspectiveCamera().ToResource(CompositionContext.Default);

    // Boxes 300 wide whose centers lie 300 left and right of the view's center.
    internal static TwoPartTestObject3D SideBySide(Material3D first, Material3D? second) =>
        new()
        {
            FirstMesh = { Value = Box(new Vector3(300), new Vector3(-300, 0, 0)) },
            SecondMesh = { Value = Box(new Vector3(300), new Vector3(300, 0, 0)) },
            Material = { Value = first },
            SecondMaterial = { Value = second },
        };

    // Where the front face of a box from SideBySide centred at x shows in a FrameWidth x FrameHeight frame of the
    // default camera; x = 0 is the gap between them.
    internal static (int X, int Y) FrontOf(float x)
    {
        using Camera3D.Resource camera = CreateDefaultCamera();
        Matrix4x4 viewProjection = camera.GetViewMatrix() * camera.GetProjectionMatrix((float)FrameWidth / FrameHeight);
        Vector4 clip = Vector4.Transform(new Vector4(x, 0, -150, 1), viewProjection);
        // As hit testing maps the frame to normalized device coordinates.
        return ((int)((clip.X / clip.W + 1) / 2 * FrameWidth), (int)((1 - clip.Y / clip.W) / 2 * FrameHeight));
    }

    internal static ModelMesh Box(Vector3 size, Vector3 center) =>
        Transformed(
            new CubeMesh.Resource
            {
                Width = size.X,
                Height = size.Y,
                Depth = size.Z,
            },
            Matrix4x4.CreateTranslation(center)
        );

    private static ModelMesh AwayFacingQuad(float x) =>
        Transformed(
            new PlaneMesh.Resource { Width = 200, Height = 200 },
            Matrix4x4.CreateFromYawPitchRoll(0, -MathF.PI / 2, 0) * Matrix4x4.CreateTranslation(x, 0, 0)
        );

    // The geometry of source moved by transform, as a mesh of its own: parts have no transforms of their own.
    private static ModelMesh Transformed(Mesh.Resource source, Matrix4x4 transform)
    {
        using (source)
        {
            Vertex3D[] vertices = source.GetVertices().ToArray();
            for (int i = 0; i < vertices.Length; i++)
            {
                vertices[i].Position = Vector3.Transform(vertices[i].Position, transform);
                vertices[i].Normal = Vector3.Normalize(Vector3.TransformNormal(vertices[i].Normal, transform));
            }

            return new ModelMesh
            {
                Vertices = { Value = [.. vertices] },
                Indices = { Value = [.. source.GetIndices()] },
            };
        }
    }

    // How many pixels the shadows darken on each half of the frame, with the second part's material from
    // secondMaterial. The camera looks down at the floor from the front, so world X runs left to right.
    private static (int Left, int Right) CountShadowedPixels(
        IGraphicsContext graphics,
        string lightType,
        Func<Material3D> secondMaterial
    )
    {
        return CountShadowedPixels(graphics, lightType, () =>
        {
            TwoPartTestObject3D casters = ShadowCasters();
            casters.SecondMaterial.Value = secondMaterial();
            return casters;
        });
    }

    // Two flat boxes above the floor of CountShadowedPixels, the first over its left half and the second over its
    // right half.
    internal static TwoPartTestObject3D ShadowCasters() =>
        new()
        {
            FirstMesh = { Value = Box(new Vector3(3, 0.1f, 3), new Vector3(-2.5f, 3, 0)) },
            SecondMesh = { Value = Box(new Vector3(3, 0.1f, 3), new Vector3(2.5f, 3, 0)) },
        };

    // How many pixels the shadows of casters darken on each half of the frame.
    internal static (int Left, int Right) CountShadowedPixels(
        IGraphicsContext graphics,
        string lightType,
        Func<Object3D> casters
    )
    {
        var camera = new PerspectiveCamera
        {
            Position = { Value = new Vector3(0, 10, 10) },
            Target = { Value = Vector3.Zero },
            Up = { Value = Vector3.UnitY },
        };
        Object3D[] Scene() =>
            [
                new Cube3D
                {
                    Width = { Value = 20 },
                    Height = { Value = 0.1f },
                    Depth = { Value = 20 },
                    Position = { Value = new Vector3(0, -1.05f, 0) },
                    Material =
                    {
                        Value = new PBRMaterial
                        {
                            Albedo = { Value = new Color(255, 180, 180, 180) },
                            Roughness = { Value = 0.8f },
                        },
                    },
                },
                casters(),
            ];

        using Bitmap shadowed = Render(
            graphics,
            camera,
            Scene(),
            [ShadowLight(lightType, castsShadow: true)],
            new Color(255, 40, 50, 60),
            ShadowFrameWidth,
            ShadowFrameHeight,
            ambientIntensity: 0.15f
        );
        using Bitmap unshadowed = Render(
            graphics,
            camera,
            Scene(),
            [ShadowLight(lightType, castsShadow: false)],
            new Color(255, 40, 50, 60),
            ShadowFrameWidth,
            ShadowFrameHeight,
            ambientIntensity: 0.15f
        );

        int left = 0;
        int right = 0;
        for (int y = 0; y < ShadowFrameHeight; y++)
        {
            Span<byte> lit = unshadowed.GetRow(y);
            Span<byte> dark = shadowed.GetRow(y);
            for (int x = 0; x < ShadowFrameWidth; x++)
            {
                if (Luma(lit, x) - Luma(dark, x) > 13)
                {
                    if (x < ShadowFrameWidth / 2)
                        left++;
                    else
                        right++;
                }
            }
        }

        return (left, right);
    }

    private static Light3D ShadowLight(string lightType, bool castsShadow) =>
        lightType switch
        {
            "Directional" => new DirectionalLight3D
            {
                Direction = { Value = -Vector3.UnitY },
                Intensity = { Value = 2 },
                CastsShadow = { Value = castsShadow },
                ShadowDistance = { Value = 30 },
                ShadowMapSize = { Value = 15 },
            },
            _ => new PointLight3D
            {
                Position = { Value = new Vector3(0, 8, 0) },
                Intensity = { Value = 60 },
                Range = { Value = 30 },
                CastsShadow = { Value = castsShadow },
            },
        };

    private static float Luma(Span<byte> bgraRow, int x) =>
        (0.2126f * bgraRow[x * 4 + 2]) + (0.7152f * bgraRow[x * 4 + 1]) + (0.0722f * bgraRow[x * 4]);

    internal static void AssertColorAt(Bitmap frame, (int X, int Y) pixel, (int R, int G, int B) expected, string what)
    {
        Span<byte> row = frame.GetRow(pixel.Y);
        (int R, int G, int B) actual = (row[pixel.X * 4 + 2], row[pixel.X * 4 + 1], row[pixel.X * 4]);
        int difference = Math.Max(
            Math.Abs(actual.R - expected.R),
            Math.Max(Math.Abs(actual.G - expected.G), Math.Abs(actual.B - expected.B))
        );
        Assert.That(difference, Is.LessThanOrEqualTo(8), $"{what} at {pixel} is {actual}, not {expected}.");
    }

    // Renders on the render thread, where the resources that own device objects are made and disposed, and returns
    // the frame as premultiplied linear BGRA bytes.
    internal static Bitmap Render(
        IGraphicsContext graphics,
        Camera3D camera,
        Object3D[] objects,
        Light3D[] lights,
        Color background,
        int width = FrameWidth,
        int height = FrameHeight,
        float ambientIntensity = 1
    )
    {
        return VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            CompositionContext context = CompositionContext.Default;
            using var cameraResource = (Camera3D.Resource)camera.ToResource(context);
            Object3D.Resource[] objectResources =
            [
                .. objects.Select(obj => (Object3D.Resource)obj.ToResource(context)),
            ];
            Light3D.Resource[] lightResources =
            [
                .. lights.Select(light => (Light3D.Resource)light.ToResource(context)),
            ];
            try
            {
                using var renderer = new Renderer3D(graphics);
                renderer.Initialize(width, height);
                renderer.Render(
                    context,
                    cameraResource,
                    objectResources,
                    lightResources,
                    background,
                    Colors.White,
                    ambientIntensity
                );

                using SKSurface surface = renderer.CreateSkiaSurface()!;
                using SKImage image = surface.Snapshot();
                // SKBitmap.FromImage would read into 8 bits without the surface's linear color space.
                var pixels = new SKBitmap(image.Info);
                Assert.That(image.ReadPixels(pixels.Info, pixels.GetPixels(), pixels.RowBytes, 0, 0), Is.True);
                using var frame = new Bitmap(pixels);
                return frame.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Premul, BitmapColorSpace.LinearSrgb);
            }
            finally
            {
                foreach (Object3D.Resource resource in objectResources)
                    resource.Dispose();
                foreach (Light3D.Resource resource in lightResources)
                    resource.Dispose();
            }
        });
    }
}
