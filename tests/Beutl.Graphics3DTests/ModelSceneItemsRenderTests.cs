using System.Numerics;
using System.Text;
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
public sealed class ModelSceneItemsRenderTests
{
    private const int RenderWidth = 256;
    private const int RenderHeight = 144;
    private string _root = null!;

    [SetUp]
    public void SetUp() => _root = Directory.CreateTempSubdirectory("model-scene-items-render-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_root, recursive: true);

    [Test]
    public void Imported_model_camera_and_lights_render_the_model_lit_from_the_right()
    {
        GpuTestEnvironment.EnsureAvailable();
        string path = WriteSceneGltf(_root);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        Assert.That(source.Cameras, Has.Count.EqualTo(1));
        Assert.That(source.Lights, Has.Count.EqualTo(3));

        var model = new Model3D { Source = { Value = source } };
        model.Scale.Value = Vector3.One;
        PBRMaterial material = new()
        {
            Albedo = { Value = Color.FromRgb(205, 195, 185) },
            Roughness = { Value = 0.5f },
            Metallic = { Value = 0f },
            DoubleSided = { Value = false },
        };
        ApplyMaterial(model.Children, material);

        Matrix4x4 world = Object3D.ComposeMatrix(model.Position.Value, model.Rotation.Value, model.Scale.Value);
        Camera3D camera = ModelSceneItems.CreateCamera(source, 0, world);
        IReadOnlyList<Light3D> placedLights = ModelSceneItems.CreateLights(source, world);
        Assert.That(placedLights, Has.Count.EqualTo(3));
        Assert.That(placedLights[0], Is.TypeOf<DirectionalLight3D>());
        Assert.That(placedLights.OfType<PointLight3D>().Count(), Is.EqualTo(1));
        Assert.That(placedLights.OfType<SpotLight3D>().Count(), Is.EqualTo(1));

        var scene = new Scene3D
        {
            RenderWidth = { Value = RenderWidth },
            RenderHeight = { Value = RenderHeight },
            BackgroundColor = { Value = Color.FromRgb(35, 48, 64) },
            AmbientColor = { Value = Colors.White },
            AmbientIntensity = { Value = 0.08f },
            AntiAliasing = { Value = AntiAliasingMode.Off },
        };
        scene.Camera.Value = camera;
        scene.Objects.Add(model);
        foreach (Light3D light in placedLights)
            scene.Lights.Add(light);

        LinearImage image = RenderScene(scene);

        int nonFinite = 0;
        int clippedWhite = 0;
        float maxLuminance = 0f;
        for (int i = 0; i < image.Pixels.Length; i += 4)
        {
            float r = image.Pixels[i];
            float g = image.Pixels[i + 1];
            float b = image.Pixels[i + 2];
            float a = image.Pixels[i + 3];
            if (!float.IsFinite(r) || !float.IsFinite(g) || !float.IsFinite(b) || !float.IsFinite(a))
                nonFinite++;
            if (r >= 0.99f && g >= 0.99f && b >= 0.99f)
                clippedWhite++;
            maxLuminance = MathF.Max(maxLuminance, 0.2126f * r + 0.7152f * g + 0.0722f * b);
        }

        int centerX = image.Width / 2;
        int centerY = image.Height / 2;
        Vector3 background = Pixel(image, 2, 2);
        Vector3 center = Pixel(image, centerX, centerY);
        float rightLuminance = RegionLuminance(image, centerX + 22, centerY, 8, 12);
        float leftLuminance = RegionLuminance(image, centerX - 22, centerY, 8, 12);

        string capturePath = Path.Combine(Path.GetTempPath(), "beutl-graphics3d-captures", "model-scene-items.png");
        GoldenImage.SavePng(capturePath, image);
        TestContext.Out.WriteLine($"Saved render: {capturePath}");
        TestContext.Out.WriteLine(
            $"Center {center}, background {background}, left {leftLuminance:F3}, right {rightLuminance:F3}"
        );

        Assert.Multiple(() =>
        {
            Assert.That(nonFinite, Is.EqualTo(0), "No NaN or infinity in the rendered pixels.");
            Assert.That(
                clippedWhite,
                Is.LessThan(image.Width * image.Height / 2),
                "The picture must not be clipped to white everywhere."
            );
            Assert.That(maxLuminance, Is.GreaterThan(0.1f));
            Assert.That(
                Vector3.Distance(center, background),
                Is.GreaterThan(0.02f),
                "The model is in view at the center of the picture."
            );
            Assert.That(
                rightLuminance,
                Is.GreaterThan(leftLuminance + 0.05f),
                "The directional light lights the model from the right side."
            );
        });
    }

    private static Vector3 Pixel(LinearImage image, int x, int y)
    {
        int index = (y * image.Width + x) * 4;
        return new Vector3(image.Pixels[index], image.Pixels[index + 1], image.Pixels[index + 2]);
    }

    private static float RegionLuminance(LinearImage image, int centerX, int centerY, int halfWidth, int halfHeight)
    {
        float sum = 0f;
        int count = 0;
        for (int y = centerY - halfHeight; y <= centerY + halfHeight; y++)
        {
            for (int x = centerX - halfWidth; x <= centerX + halfWidth; x++)
            {
                Vector3 pixel = Pixel(image, x, y);
                sum += 0.2126f * pixel.X + 0.7152f * pixel.Y + 0.0722f * pixel.Z;
                count++;
            }
        }

        return sum / count;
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

    private static LinearImage RenderScene(Scene3D scene)
    {
        return GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            CompositionContext context = CompositionContext.Default;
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

    private static string WriteSceneGltf(string directory)
    {
        const int rings = 12;
        const int segments = 24;
        var positions = new List<float>();
        var normals = new List<float>();
        for (int ring = 0; ring <= rings; ring++)
        {
            float v = ring / (float)rings;
            float theta = v * MathF.PI;
            float y = MathF.Cos(theta);
            float radius = MathF.Sin(theta);
            for (int segment = 0; segment <= segments; segment++)
            {
                float u = segment / (float)segments;
                float phi = u * MathF.PI * 2;
                float x = radius * MathF.Cos(phi);
                float z = radius * MathF.Sin(phi);
                positions.Add(x);
                positions.Add(y);
                positions.Add(z);
                normals.Add(x);
                normals.Add(y);
                normals.Add(z);
            }
        }

        var indices = new List<uint>();
        for (int ring = 0; ring < rings; ring++)
        {
            for (int segment = 0; segment < segments; segment++)
            {
                uint a = (uint)(ring * (segments + 1) + segment);
                uint b = a + (uint)(segments + 1);
                uint c = a + 1;
                uint d = b + 1;
                indices.AddRange([a, b, c, c, b, d]);
            }
        }

        byte[] positionBytes = positions.SelectMany(BitConverter.GetBytes).ToArray();
        byte[] normalBytes = normals.SelectMany(BitConverter.GetBytes).ToArray();
        byte[] indexBytes = indices.SelectMany(BitConverter.GetBytes).ToArray();
        byte[] buffer = [.. positionBytes, .. normalBytes, .. indexBytes];
        int positionLength = positionBytes.Length;
        int normalLength = normalBytes.Length;

        var root = new JsonObject
        {
            ["asset"] = new JsonObject { ["version"] = "2.0" },
            ["extensionsUsed"] = new JsonArray("KHR_lights_punctual"),
            ["extensions"] = new JsonObject
            {
                ["KHR_lights_punctual"] = new JsonObject
                {
                    ["lights"] = new JsonArray(
                        new JsonObject
                        {
                            ["type"] = "directional",
                            ["color"] = new JsonArray(1, 1, 1),
                            ["intensity"] = 683,
                        },
                        new JsonObject
                        {
                            ["type"] = "point",
                            ["color"] = new JsonArray(1, 0.8, 0.6),
                            ["intensity"] = 100,
                        },
                        new JsonObject
                        {
                            ["type"] = "spot",
                            ["color"] = new JsonArray(0.5, 0.8, 1),
                            ["intensity"] = 80,
                            ["spot"] = new JsonObject { ["innerConeAngle"] = 0.15, ["outerConeAngle"] = 0.35 },
                        }
                    ),
                },
            },
            ["scene"] = 0,
            ["scenes"] = new JsonArray(new JsonObject { ["nodes"] = new JsonArray(0, 1, 2, 3, 4) }),
            ["nodes"] = new JsonArray(
                new JsonObject { ["name"] = "ModelMesh", ["mesh"] = 0 },
                new JsonObject
                {
                    ["name"] = "ModelCamera",
                    ["camera"] = 0,
                    ["translation"] = new JsonArray(0, 0, 4),
                },
                new JsonObject
                {
                    ["name"] = "DirectionalLight",
                    ["rotation"] = new JsonArray(0, MathF.Sqrt(0.5f), 0, MathF.Sqrt(0.5f)),
                    ["extensions"] = LightExtension(0),
                },
                new JsonObject
                {
                    ["name"] = "PointLight",
                    ["translation"] = new JsonArray(0, 0, 2),
                    ["extensions"] = LightExtension(1),
                },
                new JsonObject
                {
                    ["name"] = "SpotLight",
                    ["translation"] = new JsonArray(0, 3, 3),
                    ["rotation"] = new JsonArray(-MathF.Sin(MathF.PI / 8), 0, 0, MathF.Cos(MathF.PI / 8)),
                    ["extensions"] = LightExtension(2),
                }
            ),
            ["cameras"] = new JsonArray(
                new JsonObject
                {
                    ["name"] = "ModelCamera",
                    ["type"] = "perspective",
                    ["perspective"] = new JsonObject
                    {
                        ["yfov"] = 39.6 * MathF.PI / 180f,
                        ["aspectRatio"] = RenderWidth / (double)RenderHeight,
                        ["znear"] = 0.1,
                        ["zfar"] = 100,
                    },
                }
            ),
            ["meshes"] = new JsonArray(
                new JsonObject
                {
                    ["name"] = "Sphere",
                    ["primitives"] = new JsonArray(
                        new JsonObject
                        {
                            ["attributes"] = new JsonObject { ["POSITION"] = 0, ["NORMAL"] = 1 },
                            ["indices"] = 2,
                            ["material"] = 0,
                            ["mode"] = 4,
                        }
                    ),
                }
            ),
            ["materials"] = new JsonArray(
                new JsonObject
                {
                    ["pbrMetallicRoughness"] = new JsonObject
                    {
                        ["baseColorFactor"] = new JsonArray(0.8, 0.8, 0.8, 1),
                        ["roughnessFactor"] = 0.5,
                        ["metallicFactor"] = 0,
                    },
                }
            ),
            ["buffers"] = new JsonArray(
                new JsonObject
                {
                    ["uri"] = "data:application/octet-stream;base64," + Convert.ToBase64String(buffer),
                    ["byteLength"] = buffer.Length,
                }
            ),
            ["bufferViews"] = new JsonArray(
                new JsonObject
                {
                    ["buffer"] = 0,
                    ["byteOffset"] = 0,
                    ["byteLength"] = positionLength,
                    ["target"] = 34962,
                },
                new JsonObject
                {
                    ["buffer"] = 0,
                    ["byteOffset"] = positionLength,
                    ["byteLength"] = normalLength,
                    ["target"] = 34962,
                },
                new JsonObject
                {
                    ["buffer"] = 0,
                    ["byteOffset"] = positionLength + normalLength,
                    ["byteLength"] = indexBytes.Length,
                    ["target"] = 34963,
                }
            ),
            ["accessors"] = new JsonArray(
                new JsonObject
                {
                    ["bufferView"] = 0,
                    ["componentType"] = 5126,
                    ["count"] = positions.Count / 3,
                    ["type"] = "VEC3",
                    ["min"] = new JsonArray(-1, -1, -1),
                    ["max"] = new JsonArray(1, 1, 1),
                },
                new JsonObject
                {
                    ["bufferView"] = 1,
                    ["componentType"] = 5126,
                    ["count"] = normals.Count / 3,
                    ["type"] = "VEC3",
                },
                new JsonObject
                {
                    ["bufferView"] = 2,
                    ["componentType"] = 5125,
                    ["count"] = indices.Count,
                    ["type"] = "SCALAR",
                }
            ),
        };

        string path = Path.Combine(directory, "scene.gltf");
        File.WriteAllText(path, root.ToJsonString());
        return path;

        static JsonObject LightExtension(int index) =>
            new() { ["KHR_lights_punctual"] = new JsonObject { ["light"] = index } };
    }
}
