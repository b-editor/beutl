using System.Numerics;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Meshes;
using Beutl.Graphics3D.Models;
using Beutl.Graphics3D.Textures;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.UnitTests.Engine.Graphics.Backend;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics3D;

// A normal map tilts the surface toward the vertex tangent, so where the tangent points decides how the detail
// catches the light. A tangent runs along the surface and follows the object's matrix; the matrix for normals, its
// inverse transpose, carries it elsewhere once the scale is uneven. Each test renders an object under an uneven
// scale and the same geometry with that scale built into its vertices, which must show the same picture.
[TestFixture]
public class NormalMapTangentTests
{
    // Two renders of the same picture may differ by rounding.
    private const int Tolerance = 2;

    private DirectoryInfo _directory = null!;

    [OneTimeSetUp]
    public void CreateMapDirectory()
    {
        _directory = Directory.CreateTempSubdirectory("beutl-normal-map-");
    }

    [OneTimeTearDown]
    public void DeleteMapDirectory()
    {
        _directory.Delete(true);
    }

    // The quad leans 45 degrees between Y and Z and U runs along its diagonal, so the tangent leans along Z, the
    // axis the scale stretches six times. The light runs along the stretched surface from where U grows: the
    // surface itself faces away from it, and only detail tilted toward U is lit.
    [Test]
    public void AnUnevenScale_LightsTheDetailAsTheSameGeometryWithoutAScale()
    {
        IGraphicsContext graphics = Object3DPartTests.RequireRenderer();
        const float stretch = 6;
        const int size = 128;
        var quad = new MeshObject3D
        {
            Mesh = { Value = LeaningQuad() },
            Scale = { Value = new Vector3(1, 1, stretch) },
            Material = { Value = TiltedTowardU() },
        };
        // Where U grows on the stretched quad, and the quad's normal.
        Vector3 alongU = Vector3.Normalize(new Vector3(MathF.Sqrt(0.5f), 0.5f, 0.5f * stretch));
        Vector3 normal = Vector3.Normalize(new Vector3(0, 1, -1 / stretch));
        var camera = new PerspectiveCamera
        {
            Position = { Value = normal * 700 },
            Target = { Value = Vector3.Zero },
            Up = { Value = -Vector3.UnitZ },
        };
        var light = new DirectionalLight3D { Direction = { Value = -alongU }, Intensity = { Value = 0.8f } };

        using Renders renders = RenderWithItsBakedTwin(graphics, quad, camera, light, size, size);

        var center = new Vector2(size / 2f);
        Difference difference = Compare(renders.Scaled, renders.Baked);
        TestContext.Out.WriteLine(
            $"The matrix for normals turns the tangent by {renders.Turn:F1} degrees. The center shows "
                + $"{Describe(renders.Scaled, center)} under the scale and {Describe(renders.Baked, center)} with it built in. {difference}"
        );
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                renders.Turn,
                Is.GreaterThan(45),
                "The quad must be one whose tangent the two matrices carry apart."
            );
            Assert.That(
                PixelAt(renders.Baked, center).G,
                Is.InRange(96, 224),
                $"The detail must be lit, and not so brightly that a difference would not show: {Describe(renders.Baked, center)}."
            );
            Assert.That(
                difference.Largest,
                Is.LessThanOrEqualTo(Tolerance),
                $"The quad under the scale against the quad with the scale built in. {difference}"
            );
        }
    }

    // A rectangle turned 45 degrees on the canvas has its four edges on diagonals. The solid is built at unit depth
    // and Depth stretches Z, and the tangents of a bevel lean along Z, so the bevels are where the two matrices
    // disagree. The light travels straight away from the viewer.
    [Test]
    public void TheBevelsOfDiagonalEdges_AreLitAsThoseOfASolidWithItsDepthBuiltIn()
    {
        IGraphicsContext graphics = Object3DPartTests.RequireRenderer();
        const int width = 480;
        const int height = 360;
        // Sizes that are not whole keep the edges off the centers of the pixels.
        const float rectWidth = 220.6f;
        const float rectHeight = 150.2f;
        const float bevel = 20;
        var extrusion = new Extrusion3D
        {
            Depth = { Value = 60 },
            BevelSize = { Value = bevel },
            BevelDepth = { Value = bevel },
            Material = { Value = TiltedTowardU() },
        };
        extrusion.Children.Add(
            new RectShape
            {
                Width = { Value = rectWidth },
                Height = { Value = rectHeight },
                Fill = { Value = Brushes.White },
                Transform = { Value = new RotationTransform(45) },
            }
        );
        // From here a frame as high as the canvas shows the z = 0 plane at one unit per pixel.
        var camera = new PerspectiveCamera
        {
            Position = { Value = new Vector3(0, 0, -(height / 2f) / MathF.Tan(MathF.PI / 6)) },
        };
        var light = new DirectionalLight3D { Direction = { Value = Vector3.UnitZ }, Intensity = { Value = 0.8f } };

        using Renders renders = RenderWithItsBakedTwin(graphics, extrusion, camera, light, width, height, solid =>
            Assert.That(((Extrusion3D.Resource)solid).BevelOutlines, Is.Not.Null, "The solid must be bevelled.")
        );

        // The middle of each front bevel: half the bevel's size inside the edge and half its depth behind the face.
        var across = new Vector2(MathF.Sqrt(0.5f));
        var along = new Vector2(-across.Y, across.X);
        Vector2[] middles =
        [
            across * ((rectWidth - bevel) / 2),
            -across * ((rectWidth - bevel) / 2),
            along * ((rectHeight - bevel) / 2),
            -along * ((rectHeight - bevel) / 2),
        ];
        Difference difference = Compare(renders.Scaled, renders.Baked);
        TestContext.Out.WriteLine(
            $"The matrix for normals turns a bevel's tangent by {renders.Turn:F1} degrees. {difference}"
        );
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                renders.Turn,
                Is.GreaterThan(15),
                "The bevels must be ones whose tangents the two matrices carry apart."
            );
            foreach (Vector2 middle in middles)
            {
                Vector2 pixel = Project(camera, new Vector3(middle, bevel / 2), width, height);
                (int R, int G, int B) scaled = PixelAt(renders.Scaled, pixel);
                (int R, int G, int B) baked = PixelAt(renders.Baked, pixel);
                TestContext.Out.WriteLine(
                    $"The bevel at {middle} shows {scaled} under Depth and {baked} with it built in."
                );
                Assert.That(
                    baked.G,
                    Is.InRange(8, 224),
                    $"The bevel at {middle} must be lit, and not at the top of the range: {baked}."
                );
                Assert.That(
                    Math.Abs(scaled.G - baked.G),
                    Is.LessThanOrEqualTo(Tolerance),
                    $"The bevel at {middle} shows {scaled} under Depth and {baked} with the depth built in."
                );
            }

            // Depth times a third is not exact, so a pixel on an edge may fall to either side of it.
            Assert.That(
                difference.Over,
                Is.LessThanOrEqualTo(width * height / 1000),
                $"The solid under Depth against the solid with the depth built in. {difference}"
            );
        }
    }

    // A quad of 600 x 100 * sqrt(2) that leans 45 degrees between Y and Z. U grows along one diagonal direction of
    // its plane and V along the other, as the texture coordinates say.
    private static ModelMesh LeaningQuad()
    {
        Vector3 right = Vector3.UnitX;
        Vector3 down = Vector3.Normalize(new Vector3(0, 1, 1));
        Vector3 normal = Vector3.Normalize(new Vector3(0, 1, -1));
        Vector3 alongU = Vector3.Normalize(right + down);
        Vector3 alongV = Vector3.Normalize(down - right);
        // Whole numbers, so the scale carries them to numbers a float holds exactly.
        Vector3[] corners = [new(-300, -50, -50), new(300, -50, -50), new(300, 50, 50), new(-300, 50, 50)];
        Vertex3D[] vertices =
        [
            .. corners.Select(corner => new Vertex3D(
                corner,
                normal,
                new Vector2(Vector3.Dot(corner, alongU), Vector3.Dot(corner, alongV)) / 600 + new Vector2(0.5f),
                new Vector4(alongU, 1)
            )),
        ];
        // The winding normal of a front face points away from the viewer, as in Beutl's own meshes.
        return new ModelMesh { Vertices = { Value = [.. vertices] }, Indices = { Value = [0, 1, 2, 0, 2, 3] } };
    }

    // A rough white material whose normal map holds one normal everywhere, tilted 45 degrees toward +U.
    private PBRMaterial TiltedTowardU()
    {
        string path = Path.Combine(_directory.FullName, "tilted-toward-u.png");
        if (!File.Exists(path))
        {
            using var bitmap = new SKBitmap(new SKImageInfo(4, 4, SKColorType.Rgba8888, SKAlphaType.Unpremul));
            bitmap.Erase(new SKColor(218, 128, 218));
            using SKData data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            using FileStream stream = File.Create(path);
            data.SaveTo(stream);
        }

        var image = new ImageSource();
        image.ReadFrom(new Uri(path));
        return new PBRMaterial
        {
            Albedo = { Value = Colors.White },
            Metallic = { Value = 0 },
            Roughness = { Value = 1 },
            NormalMap = { Value = new ImageTextureSource { Source = { Value = image } } },
        };
    }

    // The frames of obj and of its twin, each alone under the light: the twin has obj's meshes with the linear part
    // of obj's matrix built into their vertices, and only the matrix's translation left as its own. Turn is the
    // largest angle by which the matrix for normals would turn a tangent of obj.
    private Renders RenderWithItsBakedTwin(
        IGraphicsContext graphics,
        Object3D obj,
        Camera3D camera,
        Light3D light,
        int width,
        int height,
        Action<Object3D.Resource>? inspect = null
    )
    {
        return VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            CompositionContext context = CompositionContext.Default;
            using var cameraResource = (Camera3D.Resource)camera.ToResource(context);
            using var lightResource = (Light3D.Resource)light.ToResource(context);
            using var scaled = (Object3D.Resource)obj.ToResource(context);
            scaled.UpdateLayout(new Size(width, height), density: 1);
            inspect?.Invoke(scaled);

            Matrix4x4 world = scaled.GetWorldMatrix();
            Matrix4x4 linear = world with { Translation = Vector3.Zero };
            Assert.That(Matrix4x4.Invert(linear, out Matrix4x4 inverse), Is.True);
            Matrix4x4 forNormals = Matrix4x4.Transpose(inverse);

            float turn = 0;
            var meshes = new ModelMesh?[2];
            for (int part = 0; part < scaled.PartCount; part++)
            {
                if (scaled.GetPartMesh(part) is not { } mesh)
                    continue;

                Vertex3D[] vertices = mesh.GetVertices().ToArray();
                for (int i = 0; i < vertices.Length; i++)
                {
                    turn = MathF.Max(turn, TangentTurn(vertices[i], linear, forNormals));
                    vertices[i] = Bake(vertices[i], linear, forNormals);
                }

                meshes[part] = new ModelMesh
                {
                    Vertices = { Value = [.. vertices] },
                    Indices = { Value = [.. mesh.GetIndices()] },
                };
            }

            var twin = new TwoPartTestObject3D
            {
                FirstMesh = { Value = meshes[0] },
                SecondMesh = { Value = meshes[1] },
                Material = { Value = TiltedTowardU() },
                Position = { Value = world.Translation },
            };
            using var baked = (Object3D.Resource)twin.ToResource(context);

            return new Renders(Render(scaled), Render(baked), turn);

            // The frame as premultiplied linear BGRA bytes. Without ambient light it shows the light alone.
            Bitmap Render(Object3D.Resource resource)
            {
                using var renderer = new Renderer3D(graphics);
                renderer.Initialize(width, height);
                renderer.Render(context, cameraResource, [resource], [lightResource], Colors.Black, Colors.White, 0);

                using SKSurface surface = renderer.CreateSkiaSurface()!;
                using SKImage image = surface.Snapshot();
                // SKBitmap.FromImage would read into 8 bits without the surface's linear color space.
                var pixels = new SKBitmap(image.Info);
                Assert.That(image.ReadPixels(pixels.Info, pixels.GetPixels(), pixels.RowBytes, 0, 0), Is.True);
                using var frame = new Bitmap(pixels);
                return frame.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Premul, BitmapColorSpace.LinearSrgb);
            }
        });
    }

    // The vertex as the matrix leaves it: a position and a tangent follow the matrix, a normal its inverse transpose.
    private static Vertex3D Bake(Vertex3D vertex, Matrix4x4 linear, Matrix4x4 forNormals)
    {
        Vector3 tangent = Vector3.Normalize(Vector3.TransformNormal(vertex.Tangent.AsVector3(), linear));
        return new Vertex3D(
            Vector3.TransformNormal(vertex.Position, linear),
            Vector3.Normalize(Vector3.TransformNormal(vertex.Normal, forNormals)),
            vertex.TexCoord,
            new Vector4(tangent, vertex.Tangent.W)
        );
    }

    // The angle in degrees between where the matrix carries the vertex's tangent and where the matrix for normals
    // would, each made perpendicular to the normal as a shader makes it.
    private static float TangentTurn(Vertex3D vertex, Matrix4x4 linear, Matrix4x4 forNormals)
    {
        Vector3 normal = Vector3.Normalize(Vector3.TransformNormal(vertex.Normal, forNormals));
        Vector3 tangent = vertex.Tangent.AsVector3();
        Vector3 carried = Perpendicular(Vector3.TransformNormal(tangent, linear));
        Vector3 asANormal = Perpendicular(Vector3.TransformNormal(tangent, forNormals));
        return MathF.Acos(Math.Clamp(Vector3.Dot(carried, asANormal), -1, 1)) * 180 / MathF.PI;

        Vector3 Perpendicular(Vector3 direction)
        {
            direction = Vector3.Normalize(direction);
            return Vector3.Normalize(direction - (Vector3.Dot(direction, normal) * normal));
        }
    }

    // Where a point of the world shows in a frame of the camera.
    private static Vector2 Project(Camera3D camera, Vector3 world, int width, int height)
    {
        using var resource = (Camera3D.Resource)camera.ToResource(CompositionContext.Default);
        Matrix4x4 viewProjection = resource.GetViewMatrix() * resource.GetProjectionMatrix((float)width / height);
        Vector4 clip = Vector4.Transform(new Vector4(world, 1), viewProjection);
        // As hit testing maps the frame to normalized device coordinates.
        return new Vector2((clip.X / clip.W + 1) / 2 * width, (1 - clip.Y / clip.W) / 2 * height);
    }

    private static (int R, int G, int B) PixelAt(Bitmap frame, Vector2 point)
    {
        Span<byte> row = frame.GetRow((int)point.Y);
        int offset = (int)point.X * 4;
        return (row[offset + 2], row[offset + 1], row[offset]);
    }

    private static string Describe(Bitmap frame, Vector2 point) => $"(R, G, B) {PixelAt(frame, point)}";

    // Compares premultiplied linear BGRA bytes over the whole frame.
    private static Difference Compare(Bitmap actual, Bitmap expected)
    {
        int largest = 0;
        int over = 0;
        (int X, int Y) at = default;
        for (int y = 0; y < actual.Height; y++)
        {
            Span<byte> actualRow = actual.GetRow(y);
            Span<byte> expectedRow = expected.GetRow(y);
            for (int x = 0; x < actual.Width; x++)
            {
                int difference = 0;
                for (int channel = 0; channel < 4; channel++)
                    difference = Math.Max(
                        difference,
                        Math.Abs(actualRow[x * 4 + channel] - expectedRow[x * 4 + channel])
                    );

                if (difference > Tolerance)
                    over++;
                if (difference > largest)
                    (largest, at) = (difference, (x, y));
            }
        }

        var pixel = new Vector2(at.X, at.Y);
        return new Difference(largest, over, at, $"{Describe(actual, pixel)} against {Describe(expected, pixel)}");
    }

    private readonly record struct Difference(int Largest, int Over, (int X, int Y) At, string Pixels)
    {
        public override string ToString() =>
            $"The largest difference is {Largest} at pixel {At}, {Pixels}; {Over} pixels differ by more than {Tolerance}.";
    }

    private sealed record Renders(Bitmap Scaled, Bitmap Baked, float Turn) : IDisposable
    {
        public void Dispose()
        {
            Scaled.Dispose();
            Baked.Dispose();
        }
    }
}
