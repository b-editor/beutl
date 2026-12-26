using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Composition;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Models;
using Beutl.Graphics3D.Textures;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Serialization;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Engine.Graphics3D;

public sealed class ModelImportTests
{
    private string _root = null!;

    [SetUp]
    public void SetUp() => _root = Directory.CreateTempSubdirectory("model-import-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_root, recursive: true);

    [TestCase(false)]
    [TestCase(true)]
    public void Embedded_textures_survive_import_and_serialization(bool binary)
    {
        var source = new ModelSource();
        source.ReadFrom(new Uri(ModelTestFiles.WriteGltf(_root, embeddedTexture: true, binary: binary)));
        var model = new Model3D();
        model.Source.Value = source;
        var saved = new Uri(Path.Combine(_root, "saved.json"));
        CoreSerializer.StoreToUri(model, saved);

        Model3D restored = CoreSerializer.RestoreFromUri<Model3D>(saved);
        var material = (PBRMaterial)restored.Children.Single().Material.Value!;
        Assert.That(material.AlbedoMap.Value, Is.TypeOf<ImageTextureSource>());
        ImageSource image = ((ImageTextureSource)material.AlbedoMap.Value!).Source.Value!;
        Assert.That(image.Uri.Scheme, Is.EqualTo("data"));
        using var stream = UriHelper.ResolveStream(image.Uri);
        using var bitmap = Bitmap.FromStream(stream);
        Assert.That((bitmap.Width, bitmap.Height), Is.EqualTo((2, 2)));
        Assert.That(bitmap.GetPixelSpan().ToArray(), Is.All.EqualTo(255));
    }

    [Test]
    public unsafe void Raw_embedded_texture_preserves_bgra_pixels()
    {
        byte* pixels = stackalloc byte[] { 0, 0, 255, 255, 0, 255, 0, 255 };
        var texture = new Silk.NET.Assimp.Texture
        {
            MWidth = 2,
            MHeight = 1,
            PcData = (Silk.NET.Assimp.Texel*)pixels,
        };
        var uri = new Uri(ModelSource.EncodeEmbeddedTexture(&texture));
        using var stream = UriHelper.ResolveStream(uri);
        using var bitmap = Bitmap.FromStream(stream);
        using var bgra = bitmap.Convert(BitmapColorType.Bgra8888);
        Assert.That(bgra.GetPixelSpan().ToArray(), Is.EqualTo(new byte[] { 0, 0, 255, 255, 0, 255, 0, 255 }));
    }

    [Test]
    public void Import_records_material_and_texture_dependencies_and_closes_files()
    {
        string model = Path.Combine(_root, "model.obj");
        string material = Path.Combine(_root, "material.mtl");
        string texture = Path.Combine(_root, "albedo.png");
        File.WriteAllText(model, "mtllib material.mtl\nv 0 0 0\nv 1 0 0\nv 0 1 0\nusemtl Surface\nf 1 2 3\n");
        File.WriteAllText(material, "newmtl Surface\nKd 1 1 1\nmap_Kd albedo.png\n");
        using (var bitmap = new Bitmap(2, 2))
            bitmap.Save(texture);
        var source = new ModelSource();

        source.ReadFrom(new Uri(model));

        Assert.That(source.Dependencies, Is.EquivalentTo(new[] { model, material, texture }));
        foreach (string path in source.Dependencies)
        {
            using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert.That(exclusive.Length, Is.GreaterThan(0));
        }
    }

    [Test]
    public void Missing_external_buffer_reports_an_import_error()
    {
        string path = ModelTestFiles.WriteGltf(_root, externalBuffer: true);
        File.Delete(Path.Combine(_root, "buffers", "geometry.bin"));
        Assert.Throws<InvalidOperationException>(() => new ModelSource().ReadFrom(new Uri(path)));
    }

    [Test]
    public void Missing_texture_is_logged_once_and_the_model_loads_without_it()
    {
        using var logs = new CapturingLoggerProvider(category => category == typeof(ModelSource).FullName);
        Log.LoggerFactory.AddProvider(logs);
        var source = new ModelSource();

        source.ReadFrom(new Uri(ModelTestFiles.WriteGltf(_root, binary: true, textureUri: "missing.png")));

        var model = new Model3D();
        model.Source.Value = source;
        var material = (PBRMaterial)model.Children.Single().Material.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(material.AlbedoMap.Value, Is.Null);
            // glTF names the base color texture as both the diffuse and the base color map.
            Assert.That(logs.Messages, Has.Count.EqualTo(1));
            Assert.That(logs.Messages, Has.All.Contains(Path.Combine(_root, "missing.png")));
        });
    }

    [Test]
    public void Model3D_LoadsBothMeshesSharingOneMaterial()
    {
        string path = Path.Combine(_root, "shared.obj");
        File.WriteAllText(
            path,
            """
            o Left
            v 0 0 0
            v 1 0 0
            v 0 1 0
            v 2 0 0
            v 3 0 0
            v 2 1 0
            f 1 2 3
            o Right
            f 4 5 6
            """
        );
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        Assert.That(source.MeshCount, Is.EqualTo(2));
        Assert.That(source.MaterialCount, Is.EqualTo(1));

        var model = new Model3D();
        model.Source.Value = source;

        Assert.That(model.Children, Has.Count.EqualTo(2));
        Assert.That(model.Children.All(child => child.Material.Value is PBRMaterial), Is.True);
    }

    [Test]
    public void Model3D_UsesEachMeshMaterialInsteadOfItsPositionInTheMeshList()
    {
        File.WriteAllText(
            Path.Combine(_root, "colors.mtl"),
            """
            newmtl Red
            Kd 1 0 0
            newmtl Green
            Kd 0 1 0
            """
        );
        string path = Path.Combine(_root, "colors.obj");
        File.WriteAllText(
            path,
            """
            mtllib colors.mtl
            o GreenTriangle
            v 0 0 0
            v 1 0 0
            v 0 1 0
            v 2 0 0
            v 3 0 0
            v 2 1 0
            usemtl Green
            f 1 2 3
            o RedTriangle
            usemtl Red
            f 4 5 6
            """
        );
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));

        var model = new Model3D();
        model.Source.Value = source;

        Assert.That(model.Children, Has.Count.EqualTo(2));
        Assert.That(
            ((PBRMaterial)model.Children[0].Material.Value!).Albedo.Value,
            Is.EqualTo(Color.FromRgb(0, 255, 0))
        );
        Assert.That(
            ((PBRMaterial)model.Children[1].Material.Value!).Albedo.Value,
            Is.EqualTo(Color.FromRgb(255, 0, 0))
        );
    }

    [Test]
    public void ModelSource_AppliesParentTransformsAndKeepsTransformedInstancesSeparate()
    {
        // Two nodes instance the same triangle. The first inherits a translation and a
        // quarter-turn from its parent, then scales each local axis by a different amount.
        string path = ModelTestFiles.WriteGltf(
            _root,
            nodes:
            [
                new
                {
                    translation = new[] { 10f, 20f, 30f },
                    rotation = new[] { 0f, 0f, MathF.Sqrt(0.5f), MathF.Sqrt(0.5f) },
                    children = new[] { 1 },
                },
                new { mesh = 0, scale = new[] { 2f, 3f, 4f } },
                new { mesh = 0, translation = new[] { -5f, 0f, 0f } },
            ],
            roots: [0, 2],
            normals: true
        );
        var source = new ModelSource();

        source.ReadFrom(new Uri(path));

        Assert.That(source.MeshCount, Is.EqualTo(2));
        // Imported positions and normals also enter Beutl's Y-down, Z-forward frame.
        AssertVertices(source.GetMeshData(0), [new(10, -20, -30), new(10, -22, -30), new(7, -20, -34)]);
        AssertVertices(source.GetMeshData(1), [new(-5, 0, 0), new(-4, 0, 0), new(-5, -1, -1)]);
        foreach (var vertex in source.GetMeshData(0).Vertices)
            AssertVector(vertex.Normal, new Vector3(0.8f, 0, -0.6f));
        foreach (var vertex in source.GetMeshData(1).Vertices)
            AssertVector(vertex.Normal, Vector3.Normalize(new Vector3(0, 1, -1)));
    }

    [Test]
    public void ModelSource_MirroredNodesKeepWindingConsistentWithNormals()
    {
        var source = new ModelSource();
        source.ReadFrom(
            new Uri(
                ModelTestFiles.WriteGltf(_root, nodes: [new { mesh = 0, scale = new[] { -1f, 1f, 1f } }], normals: true)
            )
        );

        MeshData mesh = source.GetMeshData(0);

        AssertVertices(mesh, [new(0, 0, 0), new(-1, 0, 0), new(0, -1, -1)]);
        Vector3 a = mesh.Vertices[(int)mesh.Indices[0]].Position;
        Vector3 b = mesh.Vertices[(int)mesh.Indices[1]].Position;
        Vector3 c = mesh.Vertices[(int)mesh.Indices[2]].Position;
        // Beutl asks Assimp for clockwise winding, opposite the supplied normals.
        Assert.That(
            Vector3.Dot(Vector3.Normalize(Vector3.Cross(b - a, c - a)), mesh.Vertices[0].Normal),
            Is.EqualTo(-1f).Within(0.0001f)
        );
    }

    [Test]
    public void Model3D_NewChildrenTakeTheirNamesFromTheFileMeshNames()
    {
        string path = WriteTwoNamedMeshGltf(_root, "Body", "Wheel");
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D();
        model.Source.Value = source;

        string[] names = model.Children.Select(child => child.Name.Value).ToArray();
        Assert.That(source.MeshCount, Is.EqualTo(2));
        Assert.That(names, Is.EqualTo(new[] { "Body", "Wheel" }));

        model.Children[0].Name.Value = "Custom";
        model.SynchronizeSourceGeometry();
        Assert.That(model.Children[0].Name.Value, Is.EqualTo("Custom"), "Existing children must keep their name.");
        model.Children.RemoveAt(1);
        model.SynchronizeSourceGeometry();
        Assert.That(model.Children, Has.Count.EqualTo(2));
        Assert.That(model.Children[0].Name.Value, Is.EqualTo("Custom"));
        Assert.That(model.Children[1].Name.Value, Is.EqualTo("Wheel"));
    }

    private static string WriteTwoNamedMeshGltf(string directory, string first, string second)
    {
        float[] vertices = [0, 0, 0, 1, 0, 0, 0, 1, 1];
        byte[] buffer = vertices.SelectMany(BitConverter.GetBytes).ToArray();
        var json = JsonSerializer.SerializeToNode(
            new
            {
                asset = new { version = "2.0" },
                scene = 0,
                scenes = new[] { new { nodes = new[] { 0, 1 } } },
                nodes = new[] { new { mesh = 0 }, new { mesh = 1 } },
                meshes = new[]
                {
                    new { name = first, primitives = new[] { new { attributes = new { POSITION = 0 }, mode = 4 } } },
                    new { name = second, primitives = new[] { new { attributes = new { POSITION = 0 }, mode = 4 } } },
                },
                buffers = new[]
                {
                    new
                    {
                        uri = "data:application/octet-stream;base64," + Convert.ToBase64String(buffer),
                        byteLength = buffer.Length,
                    },
                },
                bufferViews = new[]
                {
                    new
                    {
                        buffer = 0,
                        byteOffset = 0,
                        byteLength = 36,
                        target = 34962,
                    },
                },
                accessors = new[]
                {
                    new
                    {
                        bufferView = 0,
                        componentType = 5126,
                        count = 3,
                        type = "VEC3",
                        min = new[] { 0, 0, 0 },
                        max = new[] { 1, 1, 1 },
                    },
                },
            }
        )!;
        string path = Path.Combine(directory, "named.gltf");
        File.WriteAllText(path, json.ToJsonString());
        return path;
    }

    [Test]
    public void Model3D_SaveAndReopenKeepsWorldPositionsWithoutApplyingTheTransformAgain()
    {
        var source = new ModelSource();
        source.ReadFrom(
            new Uri(
                ModelTestFiles.WriteGltf(
                    _root,
                    nodes: [new { mesh = 0, translation = new[] { 5f, 0f, 0f } }],
                    normals: true
                )
            )
        );
        var model = new Model3D();
        model.Source.Value = source;
        var uri = new Uri(Path.Combine(_root, "model.json"));
        CoreSerializer.StoreToUri(model, uri);

        Model3D restored = CoreSerializer.RestoreFromUri<Model3D>(uri);

        var child = (MeshObject3D)restored.Children.Single();
        var mesh = (ModelMesh)child.Mesh.Value!;
        using var resource = (Object3D.Resource)child.ToResource(CompositionContext.Default);
        Matrix4x4 world = resource.GetWorldMatrix();
        Vector3[] positions = mesh.Vertices.Value.Select(vertex => Vector3.Transform(vertex.Position, world)).ToArray();
        Assert.That(positions, Has.Length.EqualTo(3));
        Assert.That(Vector3.Distance(positions[0], new Vector3(5, 0, 0)), Is.LessThan(0.0001f));
        Assert.That(Vector3.Distance(positions[1], new Vector3(6, 0, 0)), Is.LessThan(0.0001f));
        Assert.That(Vector3.Distance(positions[2], new Vector3(5, -1, -1)), Is.LessThan(0.0001f));
        Assert.That(child.Position.Value, Is.EqualTo(new Vector3(5, 0, 0)));
        Assert.That(child.Scale.Value, Is.EqualTo(Vector3.One));
    }

    [Test]
    public void Gltf_mask_with_double_sided_keeps_base_color_alpha_and_file_cutoff()
    {
        Material3D material = ImportGltfMaterial(
            """
            {"alphaMode":"MASK","alphaCutoff":0.3,"doubleSided":true,"pbrMetallicRoughness":{"baseColorFactor":[0.2,0.4,0.6,0.4]}}
            """
        );

        Assert.That(material, Is.TypeOf<PBRMaterial>());
        var pbr = (PBRMaterial)material;
        Assert.Multiple(() =>
        {
            Assert.That(pbr.Albedo.Value, Is.EqualTo(Color.FromArgb(102, 51, 102, 153)));
            Assert.That(pbr.AlphaCutoff.Value, Is.EqualTo(0.3f).Within(0.0001f));
            Assert.That(pbr.DoubleSided.Value, Is.True);
        });
    }

    [TestCase("{\"alphaMode\":\"OPAQUE\",\"pbrMetallicRoughness\":{\"baseColorFactor\":[0.2,0.4,0.6,0.4]}}")]
    [TestCase("{\"pbrMetallicRoughness\":{\"baseColorFactor\":[0.2,0.4,0.6,0.4]}}")]
    public void Gltf_opaque_imports_as_pbr_with_an_opaque_albedo_and_no_cutoff(string materialJson)
    {
        Material3D material = ImportGltfMaterial(materialJson);

        Assert.That(material, Is.TypeOf<PBRMaterial>());
        var pbr = (PBRMaterial)material;
        Assert.Multiple(() =>
        {
            Assert.That(pbr.Albedo.Value, Is.EqualTo(Color.FromArgb(255, 51, 102, 153)));
            Assert.That(pbr.AlphaCutoff.Value, Is.EqualTo(0f));
            Assert.That(pbr.DoubleSided.Value, Is.False);
        });
    }

    // The color's alpha is stored in 8 bits, which must not push it below the cutoff it just reaches.
    [TestCase("0.3")]
    [TestCase("0.5")]
    public void Gltf_mask_with_a_base_color_alpha_at_the_cutoff_stays_visible(string alpha)
    {
        var pbr = (PBRMaterial)ImportGltfMaterial(
            "{\"alphaMode\":\"MASK\",\"alphaCutoff\":"
                + alpha
                + ",\"pbrMetallicRoughness\":{\"baseColorFactor\":[1,1,1,"
                + alpha
                + "]}}"
        );
        using var resource = (PBRMaterial.Resource)pbr.ToResource(CompositionContext.Default);

        Assert.That(resource.IsInvisible, Is.False);
    }

    [Test]
    public void Gltf_mask_without_a_cutoff_defaults_to_half()
    {
        Material3D material = ImportGltfMaterial(
            """
            {"alphaMode":"MASK","pbrMetallicRoughness":{"baseColorFactor":[1,1,1,0.4]}}
            """
        );

        Assert.That(material, Is.TypeOf<PBRMaterial>());
        var pbr = (PBRMaterial)material;
        Assert.Multiple(() =>
        {
            Assert.That(pbr.Albedo.Value, Is.EqualTo(Color.FromArgb(102, 255, 255, 255)));
            Assert.That(pbr.AlphaCutoff.Value, Is.EqualTo(0.5f));
        });
    }

    [Test]
    public void Gltf_blend_with_a_translucent_base_color_imports_as_a_transparent_material()
    {
        Material3D material = ImportGltfMaterial(
            """
            {"alphaMode":"BLEND","pbrMetallicRoughness":{"baseColorFactor":[0.2,0.4,0.6,0.4],"roughnessFactor":0.25,"baseColorTexture":{"index":0}}}
            """,
            embeddedTexture: true
        );

        Assert.That(material, Is.TypeOf<TransparentMaterial>());
        var transparent = (TransparentMaterial)material;
        Assert.Multiple(() =>
        {
            Assert.That(transparent.Color.Value, Is.EqualTo(Color.FromArgb(255, 51, 102, 153)));
            Assert.That(transparent.Opacity.Value, Is.EqualTo(0.4f).Within(0.0001f));
            Assert.That(transparent.Roughness.Value, Is.EqualTo(0.25f).Within(0.0001f));
            Assert.That(transparent.ColorMap.Value, Is.TypeOf<ImageTextureSource>());
        });
    }

    [Test]
    public void Gltf_blend_with_an_opaque_base_color_imports_as_pbr_with_half_cutoff()
    {
        Material3D material = ImportGltfMaterial(
            """
            {"alphaMode":"BLEND","pbrMetallicRoughness":{"baseColorFactor":[0.2,0.4,0.6,1.0]}}
            """
        );

        Assert.That(material, Is.TypeOf<PBRMaterial>());
        var pbr = (PBRMaterial)material;
        Assert.Multiple(() =>
        {
            Assert.That(pbr.Albedo.Value, Is.EqualTo(Color.FromArgb(255, 51, 102, 153)));
            Assert.That(pbr.AlphaCutoff.Value, Is.EqualTo(0.5f));
        });
    }

    [TestCase("OPAQUE", true)]
    [TestCase("OPAQUE", false)]
    [TestCase("MASK", true)]
    [TestCase("MASK", false)]
    [TestCase("BLEND", true)]
    [TestCase("BLEND", false)]
    public void Gltf_two_sided_flag_sets_double_sided_on_pbr_materials(string alphaMode, bool twoSided)
    {
        string materialJson =
            "{\"alphaMode\":\""
            + alphaMode
            + "\",\"doubleSided\":"
            + (twoSided ? "true" : "false")
            + ",\"pbrMetallicRoughness\":{\"baseColorFactor\":[1,1,1,1]}}";

        Material3D material = ImportGltfMaterial(materialJson);

        Assert.That(material, Is.TypeOf<PBRMaterial>());
        Assert.That(((PBRMaterial)material).DoubleSided.Value, Is.EqualTo(twoSided));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Gltf_blend_two_sided_flag_sets_double_sided_on_transparent_materials(bool twoSided)
    {
        string materialJson =
            "{\"alphaMode\":\"BLEND\",\"doubleSided\":"
            + (twoSided ? "true" : "false")
            + ",\"pbrMetallicRoughness\":{\"baseColorFactor\":[0.2,0.4,0.6,0.4]}}";

        Material3D material = ImportGltfMaterial(materialJson);

        Assert.That(material, Is.TypeOf<TransparentMaterial>());
        Assert.That(((TransparentMaterial)material).DoubleSided.Value, Is.EqualTo(twoSided));
    }

    [Test]
    public void Obj_with_translucent_opacity_imports_as_transparent_with_roughness_and_color_map()
    {
        Material3D material = ImportObj(
            """
            newmtl Surface
            Kd 0.2 0.4 0.6
            d 0.5
            map_Kd albedo.png
            """
        );

        Assert.That(material, Is.TypeOf<TransparentMaterial>());
        var transparent = (TransparentMaterial)material;
        Assert.Multiple(() =>
        {
            Assert.That(transparent.Color.Value, Is.EqualTo(Color.FromArgb(255, 51, 102, 153)));
            Assert.That(transparent.Opacity.Value, Is.EqualTo(0.5f).Within(0.0001f));
            Assert.That(transparent.ColorMap.Value, Is.TypeOf<ImageTextureSource>());
        });
    }

    [TestCase(0f)]
    [TestCase(1f)]
    public void Obj_with_opaque_opacity_imports_as_pbr_with_an_opaque_albedo(float opacity)
    {
        Material3D material = ImportObj(
            $"""
            newmtl Surface
            Kd 0.2 0.4 0.6
            d {opacity.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}
            """
        );

        Assert.That(material, Is.TypeOf<PBRMaterial>());
        var pbr = (PBRMaterial)material;
        Assert.Multiple(() =>
        {
            Assert.That(pbr.Albedo.Value, Is.EqualTo(Color.FromArgb(255, 51, 102, 153)));
            Assert.That(pbr.AlphaCutoff.Value, Is.EqualTo(0f));
            Assert.That(pbr.DoubleSided.Value, Is.False);
        });
    }

    private Material3D ImportGltfMaterial(string materialJson, bool embeddedTexture = false)
    {
        string path = ModelTestFiles.WriteGltf(_root, embeddedTexture: embeddedTexture, materialJson: materialJson);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D();
        model.Source.Value = source;
        return model.Children.Single().Material.Value!;
    }

    private Material3D ImportObj(string mtl)
    {
        string directory = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "surface.mtl"), mtl);
        string path = Path.Combine(directory, "model.obj");
        File.WriteAllText(
            path,
            """
            mtllib surface.mtl
            v 0 0 0
            v 1 0 0
            v 0 1 0
            usemtl Surface
            f 1 2 3
            """
        );
        using (var bitmap = new Bitmap(2, 2))
        {
            bitmap.GetPixelSpan().Fill(255);
            bitmap.Save(Path.Combine(directory, "albedo.png"));
        }
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D();
        model.Source.Value = source;
        return model.Children.Single().Material.Value!;
    }

    private static void AssertVertices(MeshData mesh, Vector3[] expected)
    {
        Assert.That(mesh.Vertices, Has.Length.EqualTo(expected.Length));
        foreach (Vector3 point in expected)
            Assert.That(
                mesh.Vertices.Any(vertex => Vector3.Distance(vertex.Position, point) < 0.0001f),
                Is.True,
                $"Expected transformed vertex {point}."
            );
    }

    private static void AssertVector(Vector3 actual, Vector3 expected) =>
        Assert.That(Vector3.Distance(actual, expected), Is.LessThan(0.0001f));
}
