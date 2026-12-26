using System.Numerics;
using System.Text.Json.Nodes;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Models;
using Beutl.Media;

namespace Beutl.Graphics3DTests;

[TestFixture]
[NonParallelizable]
public sealed class ModelAnimationRenderTests
{
    private const int RenderWidth = 256;
    private const int RenderHeight = 144;
    private string _root = null!;

    [SetUp]
    public void SetUp() => _root = Directory.CreateTempSubdirectory("model-animation-render-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_root, recursive: true);

    [Test]
    public void Animated_part_renders_at_the_place_of_each_key_time()
    {
        GpuTestEnvironment.EnsureAvailable();
        string path = WriteAnimatedGltf(_root);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };
        model.Scale.Value = Vector3.One;
        Assert.That(model.AnimatableAnimationIndices(), Does.Contain(0));
        model.ApplyAnimation(0);
        var material = new PBRMaterial
        {
            Albedo = { Value = Color.FromRgb(220, 60, 55) },
            Roughness = { Value = 0.5f },
            Metallic = { Value = 0f },
            DoubleSided = { Value = true },
        };
        ApplyMaterial(model.Children, material);
        Scene3D scene = CreateScene(model);

        LinearImage atStart = RenderScene(scene, MediaTime.Zero);
        LinearImage later = RenderScene(scene, MediaTime.FromSeconds(1));
        string startPath = Path.Combine(Path.GetTempPath(), "beutl-graphics3d-captures", "model-animation-t0.png");
        string laterPath = Path.Combine(Path.GetTempPath(), "beutl-graphics3d-captures", "model-animation-t1.png");
        GoldenImage.SavePng(startPath, atStart);
        GoldenImage.SavePng(laterPath, later);
        TestContext.Out.WriteLine($"Saved render: {startPath}");
        TestContext.Out.WriteLine($"Saved render: {laterPath}");

        (int startCount, float startCentroid) = RedCentroid(atStart);
        (int laterCount, float laterCentroid) = RedCentroid(later);
        float center = atStart.Width / 2f;
        TestContext.Out.WriteLine(
            $"Red pixels start={startCount} centroid={startCentroid:F1}, later={laterCount} centroid={laterCentroid:F1}"
        );
        Assert.Multiple(() =>
        {
            Assert.That(startCount, Is.GreaterThan(30));
            Assert.That(laterCount, Is.GreaterThan(30));
            Assert.That(startCentroid, Is.LessThan(center - 10f));
            Assert.That(laterCentroid, Is.GreaterThan(center + 10f));
            Assert.That(laterCentroid - startCentroid, Is.GreaterThan(30f));
        });
    }

    private static (int Count, float CentroidX) RedCentroid(LinearImage image)
    {
        int count = 0;
        float sum = 0;
        for (int y = 0; y < image.Height; y++)
        {
            for (int x = 0; x < image.Width; x++)
            {
                int index = (y * image.Width + x) * 4;
                float r = image.Pixels[index];
                float g = image.Pixels[index + 1];
                float b = image.Pixels[index + 2];
                if (r > 0.05f && r > g * 1.5f && r > b * 1.3f)
                {
                    count++;
                    sum += x;
                }
            }
        }

        return (count, count > 0 ? sum / count : 0f);
    }

    private static void ApplyMaterial(IEnumerable<Object3D> objects, Material3D material)
    {
        foreach (Object3D obj in objects)
        {
            if (obj is MeshObject3D mesh)
                mesh.Material.Value = material;
            if (obj is Group3D group)
                ApplyMaterial(group.Children, material);
        }
    }

    private static Scene3D CreateScene(Model3D model)
    {
        var scene = new Scene3D
        {
            RenderWidth = { Value = RenderWidth },
            RenderHeight = { Value = RenderHeight },
            BackgroundColor = { Value = Color.FromRgb(40, 52, 70) },
            AmbientColor = { Value = Colors.White },
            AmbientIntensity = { Value = 0.2f },
            AntiAliasing = { Value = AntiAliasingMode.Off },
        };
        scene.Objects.Add(model);
        scene.Camera.Value = new PerspectiveCamera
        {
            Position = { Value = new Vector3(0, 0, -10) },
            Target = { Value = new Vector3(0, 0, 0) },
            Up = { Value = -Vector3.UnitY },
            FieldOfView = { Value = 45f },
            NearPlane = { Value = 0.1f },
            FarPlane = { Value = 100f },
        };
        scene.Lights.Add(
            new DirectionalLight3D
            {
                Direction = { Value = Vector3.Normalize(new Vector3(0.4f, 0.2f, 1f)) },
                Color = { Value = Color.FromRgb(255, 250, 242) },
                Intensity = { Value = 1f },
            }
        );
        return scene;
    }

    private static LinearImage RenderScene(Scene3D scene, MediaTime time)
    {
        return GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            var context = new CompositionContext(time);
            using Scene3D.Resource resource = scene.ToResource(context);
            using var node = new Scene3DRenderNode(resource);
            bool changed = false;
            resource.Reconcile(scene, context, ref changed);
            node.Update(resource);
            var size = new PixelSize((int)resource.RenderWidth, (int)resource.RenderHeight);
            using var renderer = new RenderNodeRenderer(
                node,
                new RenderNodeRenderRequest
                {
                    Intent = RenderIntent.Preview,
                    TargetDomain = new Rect(0, 0, size.Width, size.Height),
                    OutputScale = 1,
                    MaxWorkingScale = 1,
                    CacheOptions = RenderCacheOptions.Disabled,
                }
            );
            using RenderNodeRasterization raster = renderer.Rasterize();
            Bitmap? bitmap = raster.Bitmap;
            Assert.That(bitmap, Is.Not.Null, "Rasterization produced no bitmap.");
            int width = bitmap!.Width;
            int height = bitmap.Height;
            var pixels = new float[width * height * 4];
            for (int y = 0; y < height; y++)
            {
                ReadOnlySpan<ushort> row = bitmap.GetRow<ushort>(y);
                for (int x = 0; x < width; x++)
                {
                    int source = x * 4;
                    int destination = y * width * 4 + x * 4;
                    pixels[destination] = (float)BitConverter.UInt16BitsToHalf(row[source]);
                    pixels[destination + 1] = (float)BitConverter.UInt16BitsToHalf(row[source + 1]);
                    pixels[destination + 2] = (float)BitConverter.UInt16BitsToHalf(row[source + 2]);
                    pixels[destination + 3] = (float)BitConverter.UInt16BitsToHalf(row[source + 3]);
                }
            }

            return new LinearImage(width, height, pixels);
        });
    }

    private static string WriteAnimatedGltf(string directory)
    {
        // csharpier-ignore
        float[] positions =
        [
            -0.5f, 0.5f, 0f,
            0.5f, 0.5f, 0f,
            0.5f, -0.5f, 0f,
            -0.5f, -0.5f, 0f,
        ];
        float[] times = [0f, 1f];
        float[] translation = [-1, 0, 0, 1, 0, 0];
        var buffer = new List<byte>();
        var views = new JsonArray();
        var accessors = new JsonArray();
        int Add(float[] values, int stride, string type, bool minMax)
        {
            while (buffer.Count % 4 != 0)
                buffer.Add(0);
            int offset = buffer.Count;
            byte[] bytes = values.SelectMany(BitConverter.GetBytes).ToArray();
            buffer.AddRange(bytes);
            views.Add(
                new JsonObject
                {
                    ["buffer"] = 0,
                    ["byteOffset"] = offset,
                    ["byteLength"] = bytes.Length,
                    ["target"] = 34962,
                }
            );
            var accessor = new JsonObject
            {
                ["bufferView"] = views.Count - 1,
                ["componentType"] = 5126,
                ["count"] = values.Length / stride,
                ["type"] = type,
            };
            if (minMax)
            {
                if (stride == 1)
                {
                    accessor["min"] = new JsonArray(values.Min());
                    accessor["max"] = new JsonArray(values.Max());
                }
                else
                {
                    accessor["min"] = new JsonArray(-0.5f, -0.5f, 0);
                    accessor["max"] = new JsonArray(0.5f, 0.5f, 0);
                }
            }

            accessors.Add(accessor);
            return accessors.Count - 1;
        }

        int positionAccessor = Add(positions, 3, "VEC3", true);
        int timeAccessor = Add(times, 1, "SCALAR", true);
        int translationAccessor = Add(translation, 3, "VEC3", false);
        var root = new JsonObject
        {
            ["asset"] = new JsonObject { ["version"] = "2.0" },
            ["scene"] = 0,
            ["scenes"] = new JsonArray(new JsonObject { ["nodes"] = new JsonArray(0) }),
            ["nodes"] = new JsonArray(new JsonObject { ["name"] = "Part", ["mesh"] = 0 }),
            ["meshes"] = new JsonArray(
                new JsonObject
                {
                    ["primitives"] = new JsonArray(
                        new JsonObject
                        {
                            ["attributes"] = new JsonObject { ["POSITION"] = positionAccessor },
                            ["mode"] = 4,
                        }
                    ),
                }
            ),
            ["animations"] = new JsonArray(
                new JsonObject
                {
                    ["name"] = "Slide",
                    ["channels"] = new JsonArray(
                        new JsonObject
                        {
                            ["sampler"] = 0,
                            ["target"] = new JsonObject { ["node"] = 0, ["path"] = "translation" },
                        }
                    ),
                    ["samplers"] = new JsonArray(
                        new JsonObject
                        {
                            ["input"] = timeAccessor,
                            ["output"] = translationAccessor,
                            ["interpolation"] = "LINEAR",
                        }
                    ),
                }
            ),
            ["buffers"] = new JsonArray(
                new JsonObject
                {
                    ["uri"] = "data:application/octet-stream;base64," + Convert.ToBase64String(buffer.ToArray()),
                    ["byteLength"] = buffer.Count,
                }
            ),
            ["bufferViews"] = views,
            ["accessors"] = accessors,
        };
        string path = Path.Combine(directory, "animated.gltf");
        File.WriteAllText(path, root.ToJsonString());
        return path;
    }
}
