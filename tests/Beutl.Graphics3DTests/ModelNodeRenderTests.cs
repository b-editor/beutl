using System.Numerics;
using System.Text.Json;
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
using Beutl.Graphics3D.Meshes;
using Beutl.Graphics3D.Models;
using Beutl.Media;

namespace Beutl.Graphics3DTests;

[TestFixture]
[NonParallelizable]
public sealed class ModelNodeRenderTests
{
    private const int RenderWidth = 256;
    private const int RenderHeight = 144;
    private string _root = null!;

    [SetUp]
    public void SetUp() => _root = Directory.CreateTempSubdirectory("model-node-render-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_root, recursive: true);

    [Test]
    public void Imported_mirrored_model_renders_like_hand_built_baked_geometry()
    {
        GpuTestEnvironment.EnsureAvailable();
        string path = WriteMirrorGltf(_root);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        PBRMaterial material = CreateMaterial();

        Model3D imported = CreateImportedModel(source, material);
        Model3D baked = CreateBakedModel(source, material);

        LinearImage importedImage = RenderScene(CreateScene(imported));
        LinearImage bakedImage = RenderScene(CreateScene(baked));

        Assert.That(importedImage.Width, Is.EqualTo(bakedImage.Width));
        Assert.That(importedImage.Height, Is.EqualTo(bakedImage.Height));
        int differing = 0;
        float maxDifference = 0;
        for (int i = 0; i < importedImage.Pixels.Length; i++)
        {
            float difference = MathF.Abs(importedImage.Pixels[i] - bakedImage.Pixels[i]);
            maxDifference = MathF.Max(maxDifference, difference);
            if (difference > 1f / 255f)
                differing++;
        }
        TestContext.WriteLine($"Differing pixels: {differing}, max difference: {maxDifference}");
        Assert.That(
            differing,
            Is.LessThanOrEqualTo(16),
            $"Pixels beyond 1/255: {differing}; max difference {maxDifference}"
        );
    }

    private static PBRMaterial CreateMaterial() =>
        new()
        {
            Albedo = { Value = Color.FromRgb(205, 165, 135) },
            Roughness = { Value = 0.55f },
            Metallic = { Value = 0f },
            DoubleSided = { Value = false },
        };

    private static Model3D CreateImportedModel(ModelSource source, Material3D material)
    {
        var model = new Model3D { Source = { Value = source } };
        model.Scale.Value = Vector3.One;
        ApplyMaterial(model.Children, material);
        return model;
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

    private static Model3D CreateBakedModel(ModelSource source, Material3D material)
    {
        var model = new Model3D();
        model.Scale.Value = Vector3.One;
        for (int i = 0; i < source.MeshCount; i++)
        {
            MeshData data = source.GetMeshData(i);
            var mesh = new ModelMesh { Vertices = { Value = data.Vertices }, Indices = { Value = data.Indices } };
            model.Children.Add(
                new MeshObject3D
                {
                    Name = { Value = data.Name ?? string.Empty },
                    Mesh = { Value = mesh },
                    Material = { Value = material },
                }
            );
        }
        return model;
    }

    private static Scene3D CreateScene(Model3D model)
    {
        var scene = new Scene3D
        {
            RenderWidth = { Value = RenderWidth },
            RenderHeight = { Value = RenderHeight },
            BackgroundColor = { Value = Color.FromRgb(40, 52, 70) },
            AmbientColor = { Value = Colors.White },
            AmbientIntensity = { Value = 0.15f },
            AntiAliasing = { Value = AntiAliasingMode.Off },
        };
        scene.Objects.Add(model);
        scene.Camera.Value = new PerspectiveCamera
        {
            Position = { Value = new Vector3(0, -4, -10) },
            Target = { Value = new Vector3(0, -4, -3) },
            Up = { Value = -Vector3.UnitY },
            FieldOfView = { Value = 45f },
            NearPlane = { Value = 0.1f },
            FarPlane = { Value = 100f },
        };
        scene.Lights.Add(
            new DirectionalLight3D
            {
                Direction = { Value = Vector3.Normalize(new Vector3(-0.4f, 0.5f, 0.8f)) },
                Color = { Value = Color.FromRgb(255, 250, 242) },
                Intensity = { Value = 1f },
            }
        );
        return scene;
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

    private static string WriteMirrorGltf(string dir)
    {
        float[] outer = [0, 0, 0, 1, 0, 0, 0, 1, 1];
        float[] child = [0, 0, 0, 0.5f, 0, 0, 0, 0.5f, 1];
        float[] inner = [0, 0, 0, 0.25f, 0, 0, 0, 0.25f, 1];
        var buffer = new List<byte>();
        var views = new JsonArray();
        var accessors = new JsonArray();
        int Add(float[] positions)
        {
            byte[] bytes = positions.SelectMany(BitConverter.GetBytes).ToArray();
            int offset = buffer.Count;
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
            var min = new Vector3(float.PositiveInfinity);
            var max = new Vector3(float.NegativeInfinity);
            for (int i = 0; i < positions.Length; i += 3)
            {
                var p = new Vector3(positions[i], positions[i + 1], positions[i + 2]);
                min = Vector3.Min(min, p);
                max = Vector3.Max(max, p);
            }
            accessors.Add(
                new JsonObject
                {
                    ["bufferView"] = views.Count - 1,
                    ["componentType"] = 5126,
                    ["count"] = positions.Length / 3,
                    ["type"] = "VEC3",
                    ["min"] = new JsonArray(min.X, min.Y, min.Z),
                    ["max"] = new JsonArray(max.X, max.Y, max.Z),
                }
            );
            return accessors.Count - 1;
        }
        int outerAccessor = Add(outer);
        int childAccessor = Add(child);
        int innerAccessor = Add(inner);
        var root = new JsonObject
        {
            ["asset"] = new JsonObject { ["version"] = "2.0" },
            ["scene"] = 0,
            ["scenes"] = new JsonArray(new JsonObject { ["nodes"] = new JsonArray(0) }),
            ["nodes"] = new JsonArray(
                new JsonObject
                {
                    ["name"] = "MirrorRoot",
                    ["mesh"] = 0,
                    ["children"] = new JsonArray(1),
                    ["translation"] = new JsonArray(1, 2, 3),
                    ["scale"] = new JsonArray(-1, 1, 1),
                },
                new JsonObject
                {
                    ["name"] = "Pivot",
                    ["mesh"] = 1,
                    ["children"] = new JsonArray(2),
                    ["translation"] = new JsonArray(3, 4, 0),
                    ["rotation"] = new JsonArray(0, 0, MathF.Sqrt(0.5f), MathF.Sqrt(0.5f)),
                },
                new JsonObject
                {
                    ["name"] = "InnerMirror",
                    ["mesh"] = 2,
                    ["translation"] = new JsonArray(0, 1, 0),
                    ["scale"] = new JsonArray(-1, 1, 1),
                }
            ),
            ["meshes"] = new JsonArray(
                new JsonObject
                {
                    ["name"] = "OuterMesh",
                    ["primitives"] = new JsonArray(
                        new JsonObject
                        {
                            ["attributes"] = new JsonObject { ["POSITION"] = outerAccessor },
                            ["mode"] = 4,
                        }
                    ),
                },
                new JsonObject
                {
                    ["name"] = "ChildMesh",
                    ["primitives"] = new JsonArray(
                        new JsonObject
                        {
                            ["attributes"] = new JsonObject { ["POSITION"] = childAccessor },
                            ["mode"] = 4,
                        }
                    ),
                },
                new JsonObject
                {
                    ["name"] = "InnerMesh",
                    ["primitives"] = new JsonArray(
                        new JsonObject
                        {
                            ["attributes"] = new JsonObject { ["POSITION"] = innerAccessor },
                            ["mode"] = 4,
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
        string path = Path.Combine(dir, "mirror.gltf");
        File.WriteAllText(path, root.ToJsonString());
        return path;
    }
}
