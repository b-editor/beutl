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
using Beutl.Graphics3D.Textures;
using Beutl.Media;
using Beutl.Media.Source;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics3D;

// A part of an object can supply the color map of its material, as an extruded shape shows the 2D rendering of its
// drawables on its faces. The map belongs to the part and not to the material, which other parts may share. Its
// alpha is coverage, it is sampled clamped, and it takes the place of the material's own map and of the holes that
// map would cut.
[TestFixture]
public class PartColorMapTests
{
    // Under the default camera these frames show the z = 0 plane at ten units per pixel.
    private const int FrameWidth = 384;
    private const int FrameHeight = 108;

    // A quad of 300 x 60 pixels in the middle of the frame.
    private const float QuadWidth = 3000;
    private const float QuadHeight = 600;

    // The band map's texels are ten pixels wide on the quad.
    private const int BandMapWidth = 30;

    private static readonly Color s_background = new(255, 0, 255, 0);

    private static readonly string[] s_materials = ["PBR", "Basic", "Transparent", "Unlit"];

    private static readonly string[] s_materialsAndAlphaModes =
    [
        .. s_materials,
        "UnlitOpaque",
        "UnlitMask",
        "UnlitBlend",
    ];

    private DirectoryInfo _directory = null!;

    [OneTimeSetUp]
    public void CreateMapDirectory()
    {
        _directory = Directory.CreateTempSubdirectory("beutl-part-map-");
    }

    [OneTimeTearDown]
    public void DeleteMapDirectory()
    {
        _directory.Delete(true);
    }

    // A recorded map holds its colors multiplied by their coverage. The maps of these tests are image files, which
    // render without a scene recording, so their textures must hold the same.
    [Test]
    public void TheTestMaps_ReachTheirTexturePremultiplied()
    {
        using var map = (ImageTextureSource.Resource)BandMap().ToResource(CompositionContext.Default);

        using Bitmap upload = ImageTextureSource.Resource.CreateUploadBitmap(
            map.Source!.Bitmap!,
            TextureContentKind.Color
        );

        float[] halfCoverage =
        [
            .. upload.GetRow<Half>(0).Slice(BandMapWidth / 2 * 4, 4).ToArray().Select(static value => (float)value),
        ];
        TestContext.Out.WriteLine($"The texel of red at half coverage is ({string.Join(", ", halfCoverage)}).");
        Assert.That(upload.ColorType, Is.EqualTo(BitmapColorType.RgbaF16));
        Assert.That(halfCoverage, Is.EqualTo(new[] { 128 / 255f, 0f, 0f, 128 / 255f }).Within(0.002f));
    }

    // A map of three bands: opaque red, red at half coverage and nothing. Read as coverage, the first two show the
    // same red, and the third shows the material's own color.
    [TestCaseSource(nameof(s_materialsAndAlphaModes))]
    public void APartsMap_ShowsItsColorWhereItCovers_AndTheMaterialsColorWhereItIsEmpty(string kind)
    {
        IGraphicsContext graphics = Object3DPartTests.RequireRenderer();

        using Bitmap mapped = RenderQuad(graphics, CreateMaterial(kind, Colors.White), partMap: BandMap(), Lights());
        using Bitmap red = RenderQuad(graphics, CreateMaterial(kind, Colors.Red), partMap: null, Lights());
        using Bitmap plain = RenderQuad(graphics, CreateMaterial(kind, Colors.White), partMap: null, Lights());

        TestContext.Out.WriteLine(
            $"{kind}: the bands show {DescribeBands(mapped)}; a red material {DescribeBands(red)}; a plain one {DescribeBands(plain)}."
        );
        using (Assert.EnterMultipleScope())
        {
            AssertDrawn(red, Band(0), "a red material");
            AssertDrawn(plain, Band(2), "a plain material");
            AssertDiffers(red, plain, Band(1), "A red material and a plain one");
            AssertMatches(mapped, red, Band(0), "The opaque band against a red material");
            AssertMatches(mapped, red, Band(1), "The band at half coverage against a red material");
            AssertMatches(mapped, plain, Band(2), "The empty band against the material without a map");
        }
    }

    [TestCase("PBR")]
    [TestCase("Basic")]
    public void TheMaterialsOwnMap_ShowsTheColorWithoutAttenuatingItByAlpha(string kind)
    {
        IGraphicsContext graphics = Object3DPartTests.RequireRenderer();

        // Under white ambient light alone the frame shows the albedo as it is.
        using Bitmap frame = RenderQuad(
            graphics,
            CreateMaterial(kind, Colors.White, ownMap: BandMap()),
            partMap: null,
            lights: [],
            ambientIntensity: 1
        );

        TestContext.Out.WriteLine($"{kind}: the bands of the material's own map show {DescribeBands(frame)}.");
        using (Assert.EnterMultipleScope())
        {
            Object3DPartTests.AssertColorAt(frame, Center(Band(0)), (255, 0, 0), "the opaque band");
            Object3DPartTests.AssertColorAt(frame, Center(Band(1)), (255, 0, 0), "the band at half coverage");
            Object3DPartTests.AssertColorAt(frame, Center(Band(2)), (0, 0, 0), "the empty band");
        }
    }

    [TestCase("PBR")]
    [TestCase("Basic")]
    public void PremultipliedMap_ShowsItsColorOnAnOpaqueMaterial(string kind)
    {
        IGraphicsContext graphics = Object3DPartTests.RequireRenderer();
        string path = Path.Combine(_directory.FullName, "half-red.svg");
        File.WriteAllText(
            path,
            """
            <svg xmlns="http://www.w3.org/2000/svg" width="30" height="10">
              <rect width="20" height="10" fill="red" fill-opacity="0.5"/>
            </svg>
            """
        );
        var image = new ImageSource();
        image.ReadFrom(new Uri(path));
        var map = new ImageTextureSource { Source = { Value = image } };
        using Bitmap frame = RenderQuad(
            graphics,
            CreateMaterial(kind, Colors.White, map),
            partMap: null,
            lights: [],
            ambientIntensity: 1
        );

        using (Assert.EnterMultipleScope())
        {
            Object3DPartTests.AssertColorAt(frame, Center(Band(1)), (255, 0, 0), "a premultiplied SVG texel");
            Object3DPartTests.AssertColorAt(frame, Center(Band(2)), (0, 0, 0), "an empty SVG texel");
        }
    }

    [TestCase("PBR")]
    [TestCase("Basic")]
    public void PremultipliedMap_PreservesColorBelowEightBitAlphaFloor(string kind)
    {
        IGraphicsContext graphics = Object3DPartTests.RequireRenderer();
        string path = Path.Combine(_directory.FullName, "faint-edge.svg");
        File.WriteAllText(
            path,
            """
            <svg xmlns="http://www.w3.org/2000/svg" width="3" height="3">
              <rect width="1" height="1" fill="red" fill-opacity="0.5"/>
            </svg>
            """
        );
        var image = new ImageSource();
        image.ReadFrom(new Uri(path));
        var map = new ImageTextureSource { Source = { Value = image } };
        using Bitmap frame = RenderQuad(
            graphics,
            CreateMaterial(kind, Colors.White, map),
            partMap: null,
            lights: [],
            ambientIntensity: 1
        );

        // Quad spans x=[42..342), y=[24..84). Pixel (186, 53) samples UV ~(0.482, 0.492), where linear
        // filtering between the half-opacity red texel at (0,0) and empty neighbors yields alpha ~0.0007 (< 1/255).
        // Pixel (192, 54) is the center of the empty (1,1) texel.
        using (Assert.EnterMultipleScope())
        {
            Object3DPartTests.AssertColorAt(frame, (186, 53), (255, 0, 0), "a linearly filtered low-alpha SVG edge");
            Object3DPartTests.AssertColorAt(frame, (192, 54), (0, 0, 0), "an empty SVG texel");
        }
    }

    // A yellow map on a magenta material shows red, the product of the two.
    [TestCaseSource(nameof(s_materials))]
    public void TheMaterialsColor_MultipliesThePartsMap(string kind)
    {
        IGraphicsContext graphics = Object3DPartTests.RequireRenderer();

        using Bitmap mapped = RenderQuad(
            graphics,
            CreateMaterial(kind, Colors.Magenta),
            partMap: SolidMap(new SKColor(255, 255, 0)),
            Lights()
        );
        using Bitmap red = RenderQuad(graphics, CreateMaterial(kind, Colors.Red), partMap: null, Lights());

        using (Assert.EnterMultipleScope())
        {
            AssertDrawn(red, WholeFrame, "a red material");
            AssertMatches(mapped, red, WholeFrame, "A yellow map on a magenta material against a red material");
        }
    }

    // Both parts draw with one material resource, as the faces and the walls of an extruded shape do without a side
    // material. Only the part that supplies the map shows it.
    [TestCaseSource(nameof(s_materials))]
    public void AMapSuppliedForOnePart_LeavesTheOtherPartOfTheSameMaterialPlain(string kind)
    {
        IGraphicsContext graphics = Object3DPartTests.RequireRenderer();
        TwoPartTestObject3D sharing = Object3DPartTests.SideBySide(CreateMaterial(kind, Colors.White), null);
        sharing.FirstColorMap.Value = SolidMap(SKColors.Red);
        using (var resource = (TwoPartTestObject3D.Resource)sharing.ToResource(CompositionContext.Default))
            Assert.That(resource.GetPartMaterial(1), Is.SameAs(resource.GetPartMaterial(0)));

        using Bitmap mapped = RenderParts(graphics, sharing);
        using Bitmap expected = RenderParts(
            graphics,
            Object3DPartTests.SideBySide(CreateMaterial(kind, Colors.Red), CreateMaterial(kind, Colors.White))
        );

        using (Assert.EnterMultipleScope())
        {
            AssertPartsDrawn(expected);
            AssertMatches(
                mapped,
                expected,
                WholeFrame,
                "A map on the first part against a red part beside a plain one"
            );
        }
    }

    [TestCaseSource(nameof(s_materials))]
    public void APartsMap_TakesThePlaceOfTheMaterialsOwnMap(string kind)
    {
        IGraphicsContext graphics = Object3DPartTests.RequireRenderer();
        TwoPartTestObject3D sharing = Object3DPartTests.SideBySide(
            CreateMaterial(kind, Colors.White, ownMap: SolidMap(SKColors.Blue)),
            null
        );
        sharing.FirstColorMap.Value = SolidMap(SKColors.Red);

        using Bitmap mapped = RenderParts(graphics, sharing);
        using Bitmap expected = RenderParts(
            graphics,
            Object3DPartTests.SideBySide(CreateMaterial(kind, Colors.Red), CreateMaterial(kind, Colors.Blue))
        );

        using (Assert.EnterMultipleScope())
        {
            AssertPartsDrawn(expected);
            AssertMatches(
                mapped,
                expected,
                WholeFrame,
                "A red map on the first part against a red part beside a blue one"
            );
        }
    }

    // A part's map that has no texture to give leaves the part with the plain color of its material, not with the
    // material's own map.
    [TestCaseSource(nameof(s_materials))]
    public void APartsMapWithoutATexture_ShowsThePlainColorOfTheMaterial(string kind)
    {
        IGraphicsContext graphics = Object3DPartTests.RequireRenderer();
        TwoPartTestObject3D sharing = Object3DPartTests.SideBySide(
            CreateMaterial(kind, Colors.White, ownMap: SolidMap(SKColors.Blue)),
            null
        );
        sharing.FirstColorMap.Value = new ImageTextureSource();

        using Bitmap mapped = RenderParts(graphics, sharing);
        using Bitmap expected = RenderParts(
            graphics,
            Object3DPartTests.SideBySide(CreateMaterial(kind, Colors.White), CreateMaterial(kind, Colors.Blue))
        );

        using (Assert.EnterMultipleScope())
        {
            AssertPartsDrawn(expected);
            AssertMatches(
                mapped,
                expected,
                WholeFrame,
                "An empty map on the first part against a plain part beside a blue one"
            );
        }
    }

    // Two texels, red and blue, across 300 pixels. A repeating sampler would blend each edge half and half with the
    // texel at the far edge.
    [TestCaseSource(nameof(s_materials))]
    public void APartsMap_IsSampledClampedToItsEdges(string kind)
    {
        IGraphicsContext graphics = Object3DPartTests.RequireRenderer();
        ImageTextureSource map = Map(2, 1, static x => x == 0 ? SKColors.Red : SKColors.Blue);

        // No light, so no highlight adds a color of its own.
        using Bitmap frame = RenderQuad(graphics, CreateMaterial(kind, Colors.White), map, lights: []);

        Span<byte> row = frame.GetRow(FrameHeight / 2);
        int left = 0;
        while (left < FrameWidth && !IsDrawn(row, left))
            left++;
        int right = FrameWidth - 1;
        while (right >= 0 && !IsDrawn(row, right))
            right--;

        Assert.That(right - left, Is.GreaterThan(250), "The quad must cover the row.");
        using (Assert.EnterMultipleScope())
        {
            for (int i = 0; i < 4; i++)
            {
                (byte B, byte G, byte R) atRedEdge = (
                    row[(left + i) * 4],
                    row[(left + i) * 4 + 1],
                    row[(left + i) * 4 + 2]
                );
                (byte B, byte G, byte R) atBlueEdge = (
                    row[(right - i) * 4],
                    row[(right - i) * 4 + 1],
                    row[(right - i) * 4 + 2]
                );
                Assert.That(
                    atRedEdge.B,
                    Is.LessThanOrEqualTo(2),
                    $"Pixel {left + i} at the red edge is (B, G, R) {atRedEdge}."
                );
                Assert.That(
                    atRedEdge.R,
                    Is.GreaterThan(16),
                    $"Pixel {left + i} at the red edge is (B, G, R) {atRedEdge}."
                );
                Assert.That(
                    atBlueEdge.R,
                    Is.LessThanOrEqualTo(2),
                    $"Pixel {right - i} at the blue edge is (B, G, R) {atBlueEdge}."
                );
                Assert.That(
                    atBlueEdge.B,
                    Is.GreaterThan(16),
                    $"Pixel {right - i} at the blue edge is (B, G, R) {atBlueEdge}."
                );
            }
        }
    }

    [Test]
    public void Recording_PreparesAMapOnlyAPartSupplies()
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
        TwoPartTestObject3D obj = Object3DPartTests.SideBySide(new BasicMaterial(), new BasicMaterial());
        obj.FirstColorMap.Value = texture;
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

    // The material's own map is empty on its left half, which a cut-out material shows as a hole. A part that
    // supplies its map does not show that map, so it has no hole there either.
    [TestCase(false)]
    [TestCase(true)]
    public void APartThatSuppliesItsMap_TakesNoHolesFromItsMaterialsMap(bool suppliesMap)
    {
        var obj = new TwoPartTestObject3D
        {
            FirstMesh = { Value = Quad() },
            Material =
            {
                Value = new UnlitMaterial
                {
                    AlphaMode = { Value = AlphaMode.Mask },
                    ColorMap = { Value = Map(2, 1, static x => x == 0 ? SKColors.Empty : SKColors.White) },
                },
            },
            FirstColorMap = { Value = suppliesMap ? SolidMap(SKColors.Red) : null },
        };
        using var resource = (Object3D.Resource)obj.ToResource(CompositionContext.Default);
        using Camera3D.Resource camera = Object3DPartTests.CreateDefaultCamera();

        // A 1080 px tall frame shows the quad at one unit per pixel, so these rays go through the middle of each half.
        Object3D.Resource? throughTheLeftHalf = HitTester3D.HitTest(
            new Point(960 - (QuadWidth / 4), 540),
            1920,
            1080,
            camera,
            [resource]
        );
        Object3D.Resource? throughTheRightHalf = HitTester3D.HitTest(
            new Point(960 + (QuadWidth / 4), 540),
            1920,
            1080,
            camera,
            [resource]
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resource.GetPartCutout(0).HasValue, Is.EqualTo(!suppliesMap));
            Assert.That(
                throughTheLeftHalf,
                Is.SameAs(suppliesMap ? resource : null),
                "where the material's own map is empty"
            );
            Assert.That(throughTheRightHalf, Is.SameAs(resource), "where the material's own map is opaque");
        }
    }

    // Both casters draw with one cut-out material whose own map is empty everywhere, so it cuts the whole of a part
    // away. The first part supplies its map and casts its whole shadow, on the left half of the frame.
    [TestCase("Directional")]
    [TestCase("Point")]
    public void APartThatSuppliesItsMap_CastsItsWholeShadow(string lightType)
    {
        IGraphicsContext graphics = Object3DPartTests.RequireRenderer();

        (int Left, int Right) shadowed = Object3DPartTests.CountShadowedPixels(graphics, lightType, () =>
        {
            TwoPartTestObject3D casters = Object3DPartTests.ShadowCasters();
            casters.Material.Value = new UnlitMaterial
            {
                AlphaMode = { Value = AlphaMode.Mask },
                ColorMap = { Value = SolidMap(SKColors.Empty) },
            };
            casters.FirstColorMap.Value = SolidMap(SKColors.Red);
            return casters;
        });

        TestContext.Out.WriteLine($"{lightType}: {shadowed}");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(shadowed.Left, Is.GreaterThan(300), "The part that supplies its map casts a shadow.");
            Assert.That(shadowed.Right, Is.LessThan(shadowed.Left / 50), "The part its material cuts away casts none.");
        }
    }

    // A card's content map makes an unlit material double-sided and stops its depth writes. A part's map does
    // neither: the part belongs to a solid.
    [Test]
    public void AnUnlitPartThatSuppliesItsMap_StillCullsItsBackFacesAndWritesDepth()
    {
        IGraphicsContext graphics = Object3DPartTests.RequireRenderer();
        TwoPartTestObject3D Create(bool facingAway) =>
            new()
            {
                FirstMesh = { Value = Quad(z: -100, facingAway) },
                // Drawn after the first part and behind it, so it shows only where the first part wrote no depth.
                SecondMesh = { Value = Quad() },
                Material = { Value = new UnlitMaterial() },
                SecondMaterial = { Value = new UnlitMaterial { Color = { Value = Colors.Blue } } },
                FirstColorMap = { Value = SolidMap(SKColors.Red) },
            };
        using (
            var resource = (TwoPartTestObject3D.Resource)
                Create(facingAway: false).ToResource(CompositionContext.Default)
        )
        {
            Material3D.Resource material = resource.GetPartMaterial(0)!;
            Assert.That((material.IsDoubleSided, material.WritesDepth), Is.EqualTo((false, true)));
        }

        using Bitmap facing = Object3DPartTests.Render(
            graphics,
            new PerspectiveCamera(),
            [Create(facingAway: false)],
            [],
            s_background,
            FrameWidth,
            FrameHeight
        );
        using Bitmap away = Object3DPartTests.Render(
            graphics,
            new PerspectiveCamera(),
            [Create(facingAway: true)],
            [],
            s_background,
            FrameWidth,
            FrameHeight
        );

        using (Assert.EnterMultipleScope())
        {
            Object3DPartTests.AssertColorAt(
                facing,
                (FrameWidth / 2, FrameHeight / 2),
                (255, 0, 0),
                "the part facing the camera"
            );
            Object3DPartTests.AssertColorAt(
                away,
                (FrameWidth / 2, FrameHeight / 2),
                (0, 0, 255),
                "the part facing away"
            );
        }
    }

    private static Material3D CreateMaterial(string kind, Color color, TextureSource? ownMap = null)
    {
        switch (kind)
        {
            case "PBR":
                return new PBRMaterial { Albedo = { Value = color }, AlbedoMap = { Value = ownMap } };
            case "Basic":
                return new BasicMaterial { DiffuseColor = { Value = color }, DiffuseMap = { Value = ownMap } };
            case "Transparent":
                return new TransparentMaterial { Color = { Value = color }, ColorMap = { Value = ownMap } };
            default:
                string mode = kind["Unlit".Length..];
                return new UnlitMaterial
                {
                    Color = { Value = color },
                    ColorMap = { Value = ownMap },
                    AlphaMode = { Value = mode.Length == 0 ? AlphaMode.Auto : Enum.Parse<AlphaMode>(mode) },
                };
        }
    }

    // Dim enough that no lit color reaches the top of the frame's range, where a difference would not show.
    private static Light3D[] Lights() =>
        [
            new DirectionalLight3D
            {
                Direction = { Value = Vector3.Normalize(new Vector3(1, 1, 2)) },
                Intensity = { Value = 0.5f },
            },
        ];

    private ImageTextureSource BandMap()
    {
        return Map(BandMapWidth, 2, static x =>
            (x * 3 / BandMapWidth) switch
            {
                0 => new SKColor(255, 0, 0, 255),
                1 => new SKColor(255, 0, 0, 128),
                _ => SKColors.Empty,
            }
        );
    }

    private ImageTextureSource SolidMap(SKColor color) => Map(2, 2, _ => color);

    // A color map read from an image file of unpremultiplied pixels, one color per column.
    private ImageTextureSource Map(int width, int height, Func<int, SKColor> column)
    {
        string path = Path.Combine(_directory.FullName, $"{Guid.NewGuid():N}.png");
        using (var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul)))
        {
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                    bitmap.SetPixel(x, y, column(x));
            }

            using SKData data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            using FileStream stream = File.Create(path);
            data.SaveTo(stream);
        }

        var image = new ImageSource();
        image.ReadFrom(new Uri(path));
        return new ImageTextureSource { Source = { Value = image } };
    }

    // A quad of QuadWidth x QuadHeight on the plane at z, centred on the camera's axis. U runs from its left edge to
    // its right edge and V from its top to its bottom.
    private static ModelMesh Quad(float z = 0, bool facingAway = false)
    {
        float right = QuadWidth / 2;
        // Y points down the frame.
        float bottom = QuadHeight / 2;
        var normal = new Vector3(0, 0, facingAway ? 1 : -1);
        Vertex3D[] vertices =
        [
            new(new Vector3(-right, -bottom, z), normal, new Vector2(0, 0)),
            new(new Vector3(right, -bottom, z), normal, new Vector2(1, 0)),
            new(new Vector3(right, bottom, z), normal, new Vector2(1, 1)),
            new(new Vector3(-right, bottom, z), normal, new Vector2(0, 1)),
        ];
        // The winding normal of a front face points away from the viewer, as in Beutl's own meshes.
        uint[] indices = facingAway ? [0, 2, 1, 0, 3, 2] : [0, 1, 2, 0, 2, 3];
        return new ModelMesh { Vertices = { Value = [.. vertices] }, Indices = { Value = [.. indices] } };
    }

    // The quad alone, drawn with material, its map supplied by the part when partMap is given.
    private static Bitmap RenderQuad(
        IGraphicsContext graphics,
        Material3D material,
        TextureSource? partMap,
        Light3D[] lights,
        float ambientIntensity = 0.3f
    )
    {
        var obj = new TwoPartTestObject3D
        {
            FirstMesh = { Value = Quad() },
            Material = { Value = material },
            FirstColorMap = { Value = partMap },
        };
        return Object3DPartTests.Render(
            graphics,
            new PerspectiveCamera(),
            [obj],
            lights,
            s_background,
            FrameWidth,
            FrameHeight,
            ambientIntensity
        );
    }

    private static Bitmap RenderParts(IGraphicsContext graphics, TwoPartTestObject3D obj)
    {
        return Object3DPartTests.Render(
            graphics,
            new PerspectiveCamera(),
            [obj],
            Lights(),
            s_background,
            FrameWidth,
            FrameHeight,
            ambientIntensity: 0.3f
        );
    }

    private readonly record struct Region(int Left, int Top, int Right, int Bottom);

    private static Region WholeFrame => new(0, 0, FrameWidth, FrameHeight);

    // The pixels of the quad that show one third of the band map, without those within twelve pixels of the next
    // band. Linear filtering spreads a band half a texel into the next one.
    private static Region Band(int index)
    {
        const int Inset = 12;
        Vector2 topLeft = ToFrame((QuadWidth * index / 3) - (QuadWidth / 2), -QuadHeight / 2);
        Vector2 bottomRight = ToFrame((QuadWidth * (index + 1) / 3) - (QuadWidth / 2), QuadHeight / 2);
        return new Region(
            (int)MathF.Ceiling(topLeft.X) + Inset,
            (int)MathF.Ceiling(topLeft.Y) + Inset,
            (int)MathF.Floor(bottomRight.X) - Inset,
            (int)MathF.Floor(bottomRight.Y) - Inset
        );
    }

    private static (int X, int Y) Center(Region region) =>
        ((region.Left + region.Right) / 2, (region.Top + region.Bottom) / 2);

    // Where a point of the z = 0 plane shows in a frame of the default camera.
    private static Vector2 ToFrame(float x, float y)
    {
        using Camera3D.Resource camera = Object3DPartTests.CreateDefaultCamera();
        Matrix4x4 viewProjection = camera.GetViewMatrix() * camera.GetProjectionMatrix((float)FrameWidth / FrameHeight);
        Vector4 clip = Vector4.Transform(new Vector4(x, y, 0, 1), viewProjection);
        // As hit testing maps the frame to normalized device coordinates.
        return new Vector2((clip.X / clip.W + 1) / 2 * FrameWidth, (1 - clip.Y / clip.W) / 2 * FrameHeight);
    }

    private static string DescribeBands(Bitmap frame) =>
        string.Join(" | ", Enumerable.Range(0, 3).Select(band => Describe(frame, Center(Band(band)))));

    // The pixel as (R, G, B, A).
    private static string Describe(Bitmap frame, (int X, int Y) pixel)
    {
        Span<byte> row = frame.GetRow(pixel.Y);
        int offset = pixel.X * 4;
        return $"({row[offset + 2]}, {row[offset + 1]}, {row[offset]}, {row[offset + 3]})";
    }

    private static bool IsDrawn(Span<byte> bgraRow, int x)
    {
        return Math.Abs(bgraRow[x * 4] - s_background.B) > 16
            || Math.Abs(bgraRow[x * 4 + 1] - s_background.G) > 16
            || Math.Abs(bgraRow[x * 4 + 2] - s_background.R) > 16;
    }

    // A comparison of two frames proves nothing where neither drew anything.
    private static void AssertDrawn(Bitmap frame, Region region, string what)
    {
        int drawn = 0;
        for (int y = region.Top; y < region.Bottom; y++)
        {
            Span<byte> row = frame.GetRow(y);
            for (int x = region.Left; x < region.Right; x++)
            {
                if (IsDrawn(row, x))
                    drawn++;
            }
        }

        Assert.That(drawn, Is.GreaterThan(500), $"The frame of {what} must show it.");
    }

    private static void AssertPartsDrawn(Bitmap frame)
    {
        // Object3DPartTests.FrontOf answers for a frame half as wide, with the same center row.
        foreach (float x in (float[])[-300, 300])
        {
            (int X, int Y) pixel = ((int)ToFrame(x, 0).X, FrameHeight / 2);
            Assert.That(IsDrawn(frame.GetRow(pixel.Y), pixel.X), Is.True, $"The part at {x} must show at {pixel}.");
        }
    }

    private static void AssertDiffers(Bitmap first, Bitmap second, Region region, string what)
    {
        (int X, int Y) center = Center(region);
        Span<byte> a = first.GetRow(center.Y).Slice(center.X * 4, 4);
        Span<byte> b = second.GetRow(center.Y).Slice(center.X * 4, 4);
        int largest = 0;
        for (int channel = 0; channel < 4; channel++)
            largest = Math.Max(largest, Math.Abs(a[channel] - b[channel]));

        Assert.That(
            largest,
            Is.GreaterThan(32),
            $"{what} must differ to tell them apart: {Describe(first, center)} and {Describe(second, center)} at {center}."
        );
    }

    // Compares premultiplied linear BGRA bytes: two renders of the same picture may differ by rounding.
    private static void AssertMatches(Bitmap actual, Bitmap expected, Region region, string what)
    {
        int largest = 0;
        (int X, int Y) at = default;
        int channelAt = 0;
        for (int y = region.Top; y < region.Bottom; y++)
        {
            Span<byte> actualRow = actual.GetRow(y);
            Span<byte> expectedRow = expected.GetRow(y);
            for (int x = region.Left; x < region.Right; x++)
            {
                for (int channel = 0; channel < 4; channel++)
                {
                    int difference = Math.Abs(actualRow[x * 4 + channel] - expectedRow[x * 4 + channel]);
                    if (difference > largest)
                        (largest, at, channelAt) = (difference, (x, y), channel);
                }
            }
        }

        Assert.That(
            largest,
            Is.LessThanOrEqualTo(2),
            $"{what}: the largest difference is {largest} at pixel {at}, channel {channelAt}, "
                + $"(R, G, B, A) {Describe(actual, at)} against {Describe(expected, at)}."
        );
    }
}
