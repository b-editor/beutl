using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Composition;
using Beutl.Editor;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Meshes;
using Beutl.Graphics3D.Models;
using Beutl.Media;
using Beutl.Serialization;
using AssimpApi = Silk.NET.Assimp.Assimp;
using PostProcessSteps = Silk.NET.Assimp.PostProcessSteps;

namespace Beutl.UnitTests.Engine.Graphics3D;

public sealed class ModelNodeImportTests
{
    private string _root = null!;

    [SetUp]
    public void SetUp() => _root = Directory.CreateTempSubdirectory("model-node-import-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_root, recursive: true);

    private sealed record MeshExpectation(
        string? Name,
        int Material,
        Vector3[] Positions,
        Vector3[] Normals,
        uint[] Indices
    );

    private static readonly Vector3 s_nestedNormal = new(-0.059874374f, -0.4743417f, 0.8783024f);

    [TestCase("nested")]
    [TestCase("mirror")]
    [TestCase("shared")]
    [TestCase("two-objects")]
    [TestCase("two-materials")]
    [TestCase("zup-dae")]
    [TestCase("zup-3ds")]
    public void Baked_data_matches_recorded_values_and_created_objects_have_the_same_world_positions(string file)
    {
        string path = WriteFile(file);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));

        AssertBakedData(source, Expectations(file));
        for (int i = 0; i < source.MeshCount; i++)
            AssertWindingConsistent(source.GetMeshData(i));

        var model = new Model3D { Source = { Value = source } };
        AssertCreatedObjectsMatchBaked(model, source);
    }

    [Test]
    public void Nested_gltf_builds_groups_with_node_names_and_exact_transforms()
    {
        string path = WriteNestedTransformGltf(_root);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };

        Assert.That(source.HasNodeTree, Is.True);
        ModelNode root = source.RootNode!;
        ModelNode fingerNode = root.Children.Single();
        ModelNode tipNode = fingerNode.Children.Single();
        Assert.Multiple(() =>
        {
            Assert.That(root.Name, Is.EqualTo("Arm"));
            Assert.That(root.Position, Is.EqualTo(new Vector3(10, -20, -30)));
            Assert.That(root.Rotation, Is.EqualTo(new Vector3(45, -30, -60)));
            Assert.That(root.Scale, Is.EqualTo(new Vector3(2, 2, 2)));
            Assert.That(root.MeshIndices, Is.Empty);
            Assert.That(fingerNode.Name, Is.EqualTo("Finger"));
            Assert.That(fingerNode.Rotation, Is.EqualTo(new Vector3(90, 0, 0)));
            Assert.That(fingerNode.Scale, Is.EqualTo(new Vector3(3, 1, 2)));
            Assert.That(tipNode.Name, Is.EqualTo("Tip"));
            Assert.That(tipNode.MeshIndices, Is.EqualTo(new[] { 0 }));
        });

        Assert.That(model.Children, Has.Count.EqualTo(1));
        var arm = (Group3D)model.Children.Single();
        Assert.Multiple(() =>
        {
            Assert.That(arm.Name.Value, Is.EqualTo("Arm"));
            Assert.That(arm.Position.Value, Is.EqualTo(new Vector3(10, -20, -30)));
            Assert.That(arm.Rotation.Value, Is.EqualTo(new Vector3(45, -30, -60)));
            Assert.That(arm.Scale.Value, Is.EqualTo(new Vector3(2, 2, 2)));
        });
        var finger = (Group3D)arm.Children.Single();
        Assert.Multiple(() =>
        {
            Assert.That(finger.Name.Value, Is.EqualTo("Finger"));
            Assert.That(finger.Position.Value, Is.EqualTo(Vector3.Zero));
            Assert.That(finger.Rotation.Value, Is.EqualTo(new Vector3(90, 0, 0)));
            Assert.That(finger.Scale.Value, Is.EqualTo(new Vector3(3, 1, 2)));
        });
        var tip = (MeshObject3D)finger.Children.Single();
        var tipMesh = (ModelMesh)tip.Mesh.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(tip.Name.Value, Is.EqualTo("Tip"));
            Assert.That(tip.Position.Value, Is.EqualTo(Vector3.Zero));
            Assert.That(tip.Rotation.Value, Is.EqualTo(Vector3.Zero));
            Assert.That(tip.Scale.Value, Is.EqualTo(Vector3.One));
            Assert.That(tipMesh.SourceMeshIndex, Is.EqualTo(0));
            Assert.That(tipMesh.IsLocal, Is.True);
        });

        MeshData local = source.GetLocalMeshData(0);
        Assert.Multiple(() =>
        {
            Assert.That(local.Vertices[0].Position, Is.EqualTo(new Vector3(0, 0, 0)));
            Assert.That(local.Vertices[1].Position, Is.EqualTo(new Vector3(1, 0, 0)));
            Assert.That(local.Vertices[2].Position, Is.EqualTo(new Vector3(0, -1, -1)));
            Assert.That(local.Indices, Is.EqualTo(new uint[] { 2, 1, 0 }));
        });
    }

    [Test]
    public void Shared_gltf_skips_empty_nodes_keeps_instances_and_uses_mesh_names_for_unnamed_nodes()
    {
        string path = WriteSharedAndMultiPrimitiveGltf(_root);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };

        Object3D[] top = [.. model.Children];
        Assert.That(top, Has.Length.EqualTo(4));
        var first = (MeshObject3D)top[0];
        var second = (MeshObject3D)top[1];
        var multi = (Group3D)top[2];
        var unnamed = (MeshObject3D)top[3];
        Assert.Multiple(() =>
        {
            Assert.That(first.Name.Value, Is.EqualTo("InstanceA"));
            Assert.That(first.Position.Value, Is.EqualTo(new Vector3(1, 0, 0)));
            Assert.That(first.Rotation.Value, Is.EqualTo(Vector3.Zero));
            Assert.That(first.Scale.Value, Is.EqualTo(Vector3.One));
            Assert.That(((ModelMesh)first.Mesh.Value!).SourceMeshIndex, Is.EqualTo(0));
            Assert.That(second.Name.Value, Is.EqualTo("InstanceB"));
            Assert.That(second.Position.Value, Is.EqualTo(new Vector3(-1, 0, 0)));
            Assert.That(((ModelMesh)second.Mesh.Value!).SourceMeshIndex, Is.EqualTo(1));
            Assert.That(multi.Name.Value, Is.EqualTo("MultiPart"));
            Assert.That(multi.Position.Value, Is.EqualTo(Vector3.Zero));
            Assert.That(multi.Rotation.Value, Is.EqualTo(Vector3.Zero));
            Assert.That(multi.Scale.Value, Is.EqualTo(Vector3.One));
            Assert.That(multi.Children, Has.Count.EqualTo(2));
            Assert.That(multi.Children[0].Name.Value, Is.EqualTo("Panel-0"));
            Assert.That(multi.Children[1].Name.Value, Is.EqualTo("Panel-1"));
            Assert.That(((ModelMesh)((MeshObject3D)multi.Children[0]).Mesh.Value!).SourceMeshIndex, Is.EqualTo(2));
            Assert.That(((ModelMesh)((MeshObject3D)multi.Children[1]).Mesh.Value!).SourceMeshIndex, Is.EqualTo(3));
            Assert.That(unnamed.Name.Value, Is.EqualTo("UnnamedHolderMesh"));
            Assert.That(unnamed.Position.Value, Is.EqualTo(Vector3.Zero));
            Assert.That(unnamed.Rotation.Value, Is.EqualTo(Vector3.Zero));
            Assert.That(unnamed.Scale.Value, Is.EqualTo(Vector3.One));
            Assert.That(((ModelMesh)unnamed.Mesh.Value!).SourceMeshIndex, Is.EqualTo(4));
        });
    }

    [Test]
    public void Obj_files_build_parts_with_object_and_mesh_names()
    {
        string twoObjectsPath = WriteTwoObjectObj(_root);
        var twoSource = new ModelSource();
        twoSource.ReadFrom(new Uri(twoObjectsPath));
        var twoModel = new Model3D { Source = { Value = twoSource } };
        Object3D[] twoChildren = [.. twoModel.Children];
        Assert.Multiple(() =>
        {
            Assert.That(twoChildren, Has.Length.EqualTo(2));
            Assert.That(twoChildren[0], Is.TypeOf<MeshObject3D>());
            Assert.That(twoChildren[0].Name.Value, Is.EqualTo("Alpha"));
            Assert.That(twoChildren[1].Name.Value, Is.EqualTo("Beta"));
            Assert.That(((ModelMesh)((MeshObject3D)twoChildren[0]).Mesh.Value!).SourceMeshIndex, Is.EqualTo(0));
            Assert.That(((ModelMesh)((MeshObject3D)twoChildren[1]).Mesh.Value!).SourceMeshIndex, Is.EqualTo(1));
            Assert.That(twoChildren[0].Position.Value, Is.EqualTo(Vector3.Zero));
            Assert.That(twoChildren[1].Position.Value, Is.EqualTo(Vector3.Zero));
        });

        string twoMaterialsPath = WriteTwoMaterialObj(_root);
        var materialsSource = new ModelSource();
        materialsSource.ReadFrom(new Uri(twoMaterialsPath));
        var materialsModel = new Model3D { Source = { Value = materialsSource } };
        var multi = (Group3D)materialsModel.Children.Single();
        Object3D[] materialChildren = [.. multi.Children];
        Assert.Multiple(() =>
        {
            Assert.That(multi.Name.Value, Is.EqualTo("Multi"));
            Assert.That(materialChildren, Has.Length.EqualTo(2));
            Assert.That(materialChildren[0].Name.Value, Is.EqualTo("Multi"));
            Assert.That(materialChildren[1].Name.Value, Is.EqualTo("Green"));
            Assert.That(materialChildren[0].Position.Value, Is.EqualTo(Vector3.Zero));
            Assert.That(materialChildren[1].Position.Value, Is.EqualTo(Vector3.Zero));
            var firstMesh = (ModelMesh)((MeshObject3D)materialChildren[0]).Mesh.Value!;
            var secondMesh = (ModelMesh)((MeshObject3D)materialChildren[1]).Mesh.Value!;
            Assert.That(firstMesh.SourceMeshIndex, Is.EqualTo(0));
            Assert.That(secondMesh.SourceMeshIndex, Is.EqualTo(1));
            Assert.That(
                ((PBRMaterial)materialChildren[0].Material.Value!).Albedo.Value,
                Is.EqualTo(
                    materialsSource
                        .GetMaterialData(
                            firstMesh.SourceMeshIndex >= 0 ? materialsSource.GetLocalMeshData(0).MaterialIndex : 0
                        )
                        .Albedo
                )
            );
            Assert.That(
                ((PBRMaterial)materialChildren[1].Material.Value!).Albedo.Value,
                Is.EqualTo(materialsSource.GetMaterialData(materialsSource.GetLocalMeshData(1).MaterialIndex).Albedo)
            );
            Assert.That(materialChildren[0].Material.Value, Is.Not.SameAs(materialChildren[1].Material.Value));
        });

        string unnamedPath = WriteUnnamedObj(_root);
        var unnamedSource = new ModelSource();
        unnamedSource.ReadFrom(new Uri(unnamedPath));
        var unnamedModel = new Model3D { Source = { Value = unnamedSource } };
        var unnamedChild = (MeshObject3D)unnamedModel.Children.Single();
        Assert.Multiple(() =>
        {
            Assert.That(unnamedSource.GetLocalMeshData(0).Name, Is.EqualTo("defaultobject"));
            Assert.That(unnamedChild.Name.Value, Is.EqualTo(string.Empty));
        });
    }

    [Test]
    public void Mirrored_gltf_stores_mirrored_local_vertices_without_mirroring_object_scale()
    {
        string path = WriteMirrorGltf(_root);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };
        var root = (Group3D)model.Children.Single();
        var outer = (MeshObject3D)root.Children[0];
        var pivot = (Group3D)root.Children[1];
        var inner = (MeshObject3D)pivot.Children[1];

        Assert.Multiple(() =>
        {
            Assert.That(outer.Name.Value, Is.EqualTo("OuterMesh"));
            Assert.That(pivot.Name.Value, Is.EqualTo("Pivot"));
            Assert.That(pivot.Rotation.Value, Is.EqualTo(new Vector3(0, 0, 90)));
            Assert.That(inner.Name.Value, Is.EqualTo("InnerMirror"));
            Assert.That(inner.Position.Value, Is.EqualTo(new Vector3(0, -1, 0)));
            Assert.That(root.Scale.Value.X, Is.GreaterThan(0));
            Assert.That(pivot.Scale.Value.X, Is.GreaterThan(0));
            Assert.That(inner.Scale.Value.X, Is.GreaterThan(0));
        });
        MeshData outerLocal = source.GetLocalMeshData(0);
        MeshData innerLocal = source.GetLocalMeshData(2);
        Assert.Multiple(() =>
        {
            Assert.That(outerLocal.Vertices[1].Position, Is.EqualTo(new Vector3(-1, 0, 0)));
            Assert.That(outerLocal.Indices, Is.EqualTo(new uint[] { 0, 1, 2 }));
            Assert.That(innerLocal.Vertices[1].Position, Is.EqualTo(new Vector3(0.25f, 0, 0)));
            Assert.That(innerLocal.Indices, Is.EqualTo(new uint[] { 2, 1, 0 }));
        });
    }

    [TestCase("shear")]
    [TestCase("zero-scale")]
    public void Non_decomposable_gltf_nodes_import_flat_with_baked_vertices(string kind)
    {
        string path = WriteFallbackFile(kind);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        Assert.That(source.HasNodeTree, Is.False);
        Assert.That(source.RootNode, Is.Null);

        var model = new Model3D { Source = { Value = source } };
        Assert.That(model.Children, Has.Count.EqualTo(source.MeshCount));
        Assert.That(model.Children.All(child => child is MeshObject3D), Is.True);
        MeshObject3D child = (MeshObject3D)model.Children.Single();
        var mesh = (ModelMesh)child.Mesh.Value!;
        MeshData baked = source.GetMeshData(0);
        Assert.Multiple(() =>
        {
            Assert.That(mesh.IsLocal, Is.False);
            Assert.That(mesh.SourceMeshIndex, Is.EqualTo(0));
            Assert.That(mesh.Vertices.Value, Has.Length.EqualTo(baked.Vertices.Length));
            Assert.That(mesh.Indices.Value, Is.EqualTo(baked.Indices));
            Assert.That(child.Position.Value, Is.EqualTo(Vector3.Zero));
            Assert.That(child.Rotation.Value, Is.EqualTo(Vector3.Zero));
            Assert.That(child.Scale.Value, Is.EqualTo(Vector3.One));
        });
        if (kind == "shear")
        {
            AssertBakedData(
                source,
                [
                    new MeshExpectation(
                        "ShearMesh",
                        0,
                        [new(5, -6, -7), new(6, -6, -7), new(5.5f, -7, -7)],
                        [new(0, 0, -1), new(0, 0, -1), new(0, 0, -1)],
                        [2, 1, 0]
                    ),
                ]
            );
        }
        else
        {
            Assert.That(
                baked.Vertices.Select(vertex => vertex.Position),
                Is.EqualTo(new Vector3[] { new(1, -2, -3), new(1, -2, -3), new(1, -3, -3) })
            );
        }
    }

    [Test]
    public void Relink_to_a_file_without_usable_nodes_keeps_local_vertices_below_the_moved_parts()
    {
        string path = WriteNestedTransformGltf(_root);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };
        var part = (MeshObject3D)((Group3D)((Group3D)model.Children.Single()).Children.Single()).Children.Single();

        var loaded = new ModelSource();
        loaded.ReadFrom(new Uri(WriteShearGltf(_root)));
        source.RelinkFrom(loaded);
        model.SynchronizeSourceGeometry();

        var mesh = (ModelMesh)part.Mesh.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(source.HasNodeTree, Is.False);
            Assert.That(mesh.IsLocal, Is.True);
            Assert.That(
                mesh.Vertices.Value.Select(vertex => vertex.Position),
                Is.EqualTo(new Vector3[] { new(0, 0, 0), new(1, 0, 0), new(0, -1, 0) })
            );
        });
    }

    [Test]
    public void A_sheared_node_without_a_mesh_below_it_does_not_flatten_the_file()
    {
        string path = Path.Combine(_root, "helper.gltf");
        WriteGltf(
            path,
            [MeshDef("PartMesh", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0]))],
            [
                NodeJson("Helper", children: [1], matrix: [1, 0, 0, 0, 0.5f, 1, 0, 0, 0, 0, 1, 0, 5, 6, 7, 1]),
                NodeJson("HelperTip", scale: [0, 1, 1]),
                NodeJson("Part", mesh: 0, translation: [1, 2, 3]),
            ],
            [0, 2]
        );
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };

        Object3D part = model.Children.Single();
        Assert.Multiple(() =>
        {
            Assert.That(part.Name.Value, Is.EqualTo("Part"));
            Assert.That(part.Position.Value, Is.EqualTo(new Vector3(1, -2, -3)));
        });
        AssertCreatedObjectsMatchBaked(model, source);
    }

    [Test]
    public void A_named_node_without_a_transform_stays_a_group_and_an_unnamed_one_does_not()
    {
        string path = Path.Combine(_root, "joints.gltf");
        WriteGltf(
            path,
            [MeshDef("HandMesh", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0]))],
            [
                NodeJson("Arm", children: [1], translation: [1, 0, 0]),
                NodeJson("Joint", children: [2]),
                NodeJson(null, children: [3]),
                NodeJson("Hand", mesh: 0, translation: [2, 0, 0]),
            ],
            [0]
        );
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };

        var arm = (Group3D)model.Children.Single();
        var joint = (Group3D)arm.Children.Single();
        Assert.Multiple(() =>
        {
            Assert.That(joint.Name.Value, Is.EqualTo("Joint"));
            Assert.That(joint.Children.Single().Name.Value, Is.EqualTo("Hand"));
        });
    }

    // The second node mirrors. With a shear in the third one the whole file is imported flat.
    [TestCase(false)]
    [TestCase(true)]
    public void Baked_tangents_follow_the_texture_on_the_transformed_surface(bool sheared)
    {
        string path = Path.Combine(_root, "textured.gltf");
        WriteGltf(
            path,
            [MeshDef("Textured", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 1], textureCoordinates: [0, 0, 1, 0.5f, 0, 1]))],
            [
                NodeJson("Stretched", mesh: 0, scale: [2, 3, 0.5f]),
                NodeJson("Mirrored", mesh: 0, scale: [-2, 3, 0.5f]),
                NodeJson("Third", mesh: 0, matrix: [1, 0, 0, 0, sheared ? 0.5f : 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1]),
            ],
            [0, 1, 2]
        );
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        Assert.That(source.HasNodeTree, Is.EqualTo(!sheared));

        var signs = new List<float>();
        for (int i = 0; i < source.MeshCount; i++)
        {
            var vertices = source.GetMeshData(i).Vertices;
            Vector3 edge1 = vertices[1].Position - vertices[0].Position;
            Vector3 edge2 = vertices[2].Position - vertices[0].Position;
            Vector2 uv1 = vertices[1].TexCoord - vertices[0].TexCoord;
            Vector2 uv2 = vertices[2].TexCoord - vertices[0].TexCoord;
            float area = (uv1.X * uv2.Y) - (uv2.X * uv1.Y);
            Vector3 alongU = Vector3.Normalize(((edge1 * uv2.Y) - (edge2 * uv1.Y)) / area);
            Vector3 alongV = Vector3.Normalize(((edge2 * uv1.X) - (edge1 * uv2.X)) / area);
            Vector4 tangent = vertices[0].Tangent;
            var direction = new Vector3(tangent.X, tangent.Y, tangent.Z);
            AssertVector(direction, alongU, $"tangent of mesh {i}", 1e-3f);
            signs.Add(MathF.Sign(Vector3.Dot(Vector3.Cross(vertices[0].Normal, direction) * tangent.W, alongV)));
        }

        Assert.That(signs.Distinct().Count(), Is.EqualTo(1), "A mirrored surface keeps the side of its bitangent.");
    }

    [Test]
    public void A_named_root_without_a_transform_stays_a_group()
    {
        string path = Path.Combine(_root, "rig.gltf");
        WriteGltf(
            path,
            [MeshDef("PartMesh", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0]))],
            [NodeJson("Rig", children: [1]), NodeJson("Part", mesh: 0)],
            [0]
        );
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };

        var rig = (Group3D)model.Children.Single();
        Assert.That(rig.Name.Value, Is.EqualTo("Rig"));
        Assert.That(rig.Children.Single().Name.Value, Is.EqualTo("Part"));
    }

    [Test]
    public void Names_that_another_format_makes_up_are_kept_and_unnamed_meshes_have_none()
    {
        string path = Path.Combine(_root, "names.gltf");
        WriteGltf(
            path,
            [
                MeshDef("Panel", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0])),
                MeshDef(null, Primitive([0, 0, 0, 1, 0, 0, 0, 1, 1])),
            ],
            [NodeJson("defaultobject", mesh: 0), NodeJson("3DSMesh_1", mesh: 0), NodeJson(null, mesh: 1)],
            [0, 1, 2]
        );
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };

        Assert.That(
            model.Children.Select(child => child.Name.Value),
            Is.EqualTo(new[] { "defaultobject", "3DSMesh_1", "" })
        );
    }

    [Test]
    public void Relink_to_a_file_with_its_nodes_in_another_order_keeps_each_part_with_its_shape()
    {
        GltfMeshDef small = MeshDef("SmallMesh", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0]));
        GltfMeshDef large = MeshDef("LargeMesh", Primitive([0, 0, 0, 5, 0, 0, 0, 5, 0]));
        string path = Path.Combine(_root, "order.gltf");
        WriteGltf(
            path,
            [small, large],
            [NodeJson("A", mesh: 0, translation: [10, 0, 0]), NodeJson("B", mesh: 1, translation: [20, 0, 0])],
            [0, 1]
        );
        string reordered = Path.Combine(_root, "reordered.gltf");
        WriteGltf(
            reordered,
            [small, large],
            [
                NodeJson("New", mesh: 0),
                NodeJson("B", mesh: 1, translation: [20, 0, 0]),
                NodeJson("A", mesh: 0, translation: [10, 0, 0]),
            ],
            [0, 1, 2]
        );
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };
        Guid[] ids = [.. model.Children.Select(child => child.Id.Value)];
        var saved = new Uri(Path.Combine(_root, "order.json"));
        CoreSerializer.StoreToUri(model, saved);
        model = CoreSerializer.RestoreFromUri<Model3D>(saved);

        var loaded = new ModelSource();
        loaded.ReadFrom(new Uri(reordered));
        model.Source.Value!.RelinkFrom(loaded);
        model.SynchronizeSourceGeometry();

        Assert.That(model.Children, Has.Count.EqualTo(3));
        Assert.Multiple(() =>
        {
            Assert.That(model.Children.Take(2).Select(child => child.Id.Value), Is.EqualTo(ids));
            Assert.That(Width(model.Children[0]), Is.EqualTo(1));
            Assert.That(Width(model.Children[1]), Is.EqualTo(5));
            Assert.That(Width(model.Children[2]), Is.EqualTo(1));
        });

        static float Width(Object3D obj) =>
            ((ModelMesh)((MeshObject3D)obj).Mesh.Value!).Vertices.Value.Max(vertex => vertex.Position.X);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Relink_keeps_the_edits_of_a_renamed_part_only_when_its_shape_stayed(bool otherShape)
    {
        GltfMeshDef first = MeshDef("FirstMesh", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0]));
        GltfMeshDef second = MeshDef("SecondMesh", Primitive([0, 0, 0, 5, 0, 0, 0, 0.1f, 0.7f]));
        GltfMeshDef third = MeshDef("ThirdMesh", Primitive([0, 0, 0, 9, 0, 0, 0, 9, 0]));
        string path = Path.Combine(_root, "names.gltf");
        WriteGltf(
            path,
            [first, second],
            [NodeJson("A", mesh: 0), NodeJson("B", mesh: 1, translation: [20, 0, 0])],
            [0, 1]
        );
        string renamed = Path.Combine(_root, "renamed.gltf");
        WriteGltf(
            renamed,
            [first, otherShape ? third : second],
            [NodeJson("A", mesh: 0), NodeJson("C", mesh: 1, translation: [20, 0, 0])],
            [0, 1]
        );
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };
        model.Children[1].Name.Value = "Edited";
        Guid id = model.Children[1].Id.Value;
        var saved = new Uri(Path.Combine(_root, "names.json"));
        CoreSerializer.StoreToUri(model, saved);
        model = CoreSerializer.RestoreFromUri<Model3D>(saved);

        var loaded = new ModelSource();
        loaded.ReadFrom(new Uri(renamed));
        model.Source.Value!.RelinkFrom(loaded);
        model.SynchronizeSourceGeometry();

        Assert.That(model.Children, Has.Count.EqualTo(2));
        Assert.That(model.Children[1].Id.Value == id, Is.EqualTo(!otherShape));
        Assert.That(model.Children[1].Name.Value, Is.EqualTo(otherShape ? "ThirdMesh" : "Edited"));
    }

    [Test]
    public void A_tiny_scale_is_not_rounded_away()
    {
        float tiny = MathF.Pow(2, -17);
        string path = Path.Combine(_root, "tiny.gltf");
        WriteGltf(
            path,
            [MeshDef("TinyMesh", Primitive([0, 0, 0, 65536, 0, 0, 0, 1, 1]))],
            [NodeJson("Tiny", mesh: 0, scale: [tiny, 1, 1])],
            [0]
        );
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };

        Assert.That(model.Children.Single().Scale.Value.X, Is.EqualTo(tiny).Within(1e-3f * tiny));
    }

    [Test]
    public void A_surface_that_survives_a_zero_scale_gets_its_new_normal()
    {
        string path = Path.Combine(_root, "flattened.gltf");
        WriteGltf(
            path,
            [MeshDef("FlatMesh", Primitive([0, 0, 0, 1, 1, 0, 0, 0, 1]))],
            [NodeJson("Flat", mesh: 0, scale: [0, 1, 1])],
            [0]
        );
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));

        foreach (Vertex3D vertex in source.GetMeshData(0).Vertices)
            Assert.That(MathF.Abs(vertex.Normal.X), Is.EqualTo(1).Within(1e-4f));
    }

    [TestCase(1)]
    [TestCase(100)]
    [TestCase(2.54f)]
    public void Fbx_units_set_the_initial_scale_and_leave_a_saved_scale_alone(float centimeters)
    {
        string path = WritePivotFbx(_root);
        File.WriteAllText(
            path,
            File.ReadAllText(path)
                .Replace(
                    "\"UnitScaleFactor\", \"double\", \"Number\", \"\",1",
                    "\"UnitScaleFactor\", \"double\", \"Number\", \"\","
                        + centimeters.ToString(CultureInfo.InvariantCulture)
                )
        );
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };
        Assert.That(model.Scale.Value, Is.EqualTo(new Vector3(centimeters)));

        model.Scale.Value = new Vector3(100);
        var saved = new Uri(Path.Combine(_root, "model.json"));
        CoreSerializer.StoreToUri(model, saved);
        model = CoreSerializer.RestoreFromUri<Model3D>(saved);
        Assert.That(model.Scale.Value, Is.EqualTo(new Vector3(100)));
        model.Source.Value!.RelinkFrom(source);
        model.SynchronizeSourceGeometry();
        Assert.That(model.Scale.Value, Is.EqualTo(new Vector3(100)));
    }

    [TestCase("float", 2.54f)]
    [TestCase("double", 2.54f)]
    public void Fbx_units_are_read_from_float_or_double_metadata(string numericType, float centimeters)
    {
        string path = WritePivotFbx(_root);
        File.WriteAllText(
            path,
            File.ReadAllText(path)
                .Replace(
                    "\"UnitScaleFactor\", \"double\", \"Number\", \"\",1",
                    $"\"UnitScaleFactor\", \"{numericType}\", \"Number\", \"\",{centimeters.ToString(CultureInfo.InvariantCulture)}"
                )
        );
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };

        Assert.That(model.Scale.Value, Is.EqualTo(new Vector3(centimeters)));
    }

    [TestCase(1f)]
    [TestCase(100f)]
    public void An_explicit_scale_before_the_first_source_is_kept(float explicitScale)
    {
        string path = WritePivotFbx(_root);
        File.WriteAllText(
            path,
            File.ReadAllText(path)
                .Replace(
                    "\"UnitScaleFactor\", \"double\", \"Number\", \"\",1",
                    "\"UnitScaleFactor\", \"double\", \"Number\", \"\",2.54"
                )
        );
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D();
        model.Scale.Value = new Vector3(explicitScale);
        model.Source.Value = source;

        Assert.That(model.Scale.Value, Is.EqualTo(new Vector3(explicitScale)));
    }

    [Test]
    public void Fbx_without_unit_metadata_keeps_the_default_scale()
    {
        string path = WritePivotFbx(_root);
        File.WriteAllText(
            path,
            File.ReadAllText(path).Replace("P: \"UnitScaleFactor\", \"double\", \"Number\", \"\",1", "")
        );
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };

        Assert.That(model.Scale.Value, Is.EqualTo(new Vector3(100)));
    }

    [Test]
    public void Clearing_the_source_does_not_make_the_scale_automatic_again()
    {
        string path = WritePivotFbx(_root);
        File.WriteAllText(
            path,
            File.ReadAllText(path)
                .Replace(
                    "\"UnitScaleFactor\", \"double\", \"Number\", \"\",1",
                    "\"UnitScaleFactor\", \"double\", \"Number\", \"\",2.54"
                )
        );
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };
        Assert.That(model.Scale.Value, Is.EqualTo(new Vector3(2.54f)));

        model.Source.Value = null;
        var other = new ModelSource();
        other.ReadFrom(new Uri(path));
        model.Source.Value = other;

        Assert.That(model.Scale.Value, Is.EqualTo(new Vector3(2.54f)));
    }

    [TestCase(-1f)]
    public void Invalid_fbx_units_keep_the_default_scale(float centimeters)
    {
        string path = WritePivotFbx(_root);
        File.WriteAllText(
            path,
            File.ReadAllText(path)
                .Replace(
                    "\"UnitScaleFactor\", \"double\", \"Number\", \"\",1",
                    "\"UnitScaleFactor\", \"double\", \"Number\", \"\","
                        + centimeters.ToString(CultureInfo.InvariantCulture)
                )
        );
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };

        Assert.That(model.Scale.Value, Is.EqualTo(new Vector3(100)));
    }

    // The first node has every rotation, offset and pivot of an FBX node, with a child below them.
    [Test]
    public void Fbx_pivots_keep_every_vertex_in_place_and_leave_no_helper_groups()
    {
        string path = WritePivotFbx(_root);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };

        Vector3[][] expected = ImportWithTransformsAppliedByAssimp(path);
        Assert.That(source.MeshCount, Is.EqualTo(expected.Length));
        for (int i = 0; i < expected.Length; i++)
        {
            Vector3[] actual = [.. source.GetMeshData(i).Vertices.Select(vertex => vertex.Position)];
            Assert.That(actual, Has.Length.EqualTo(expected[i].Length));
            for (int v = 0; v < actual.Length; v++)
                AssertVector(actual[v], expected[i][v], $"mesh {i} vertex {v}: {actual[v]} != {expected[i][v]}", 1e-3f);
        }

        Assert.That(source.HasNodeTree, Is.True);
        var pivoted = (Group3D)model.Children.Single();
        Assert.Multiple(() =>
        {
            Assert.That(pivoted.Name.Value, Is.EqualTo("Pivoted"));
            Assert.That(pivoted.Children, Has.Count.EqualTo(2));
            Assert.That(pivoted.Children, Has.All.TypeOf<MeshObject3D>());
            Assert.That(pivoted.Children[1].Name.Value, Is.EqualTo("Child"));
        });
    }

    [Test]
    public void A_slightly_sheared_node_in_small_units_imports_flat()
    {
        string path = Path.Combine(_root, "small.gltf");
        WriteGltf(
            path,
            [MeshDef("SmallMesh", Primitive([0, 0, 0, 1000, 0, 0, 0, 1000, 0]))],
            [
                NodeJson(
                    "Small",
                    mesh: 0,
                    matrix: [0.001f, 0, 0, 0, 0.00005f, 0.001f, 0, 0, 0, 0, 0.001f, 0, 0, 0, 0, 1]
                ),
            ],
            [0]
        );
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));

        Assert.That(source.HasNodeTree, Is.False);
        AssertVector(source.GetMeshData(0).Vertices[2].Position, new Vector3(0.05f, -1, 0));
    }

    [TestCase(89.9f, 30, 45)]
    [TestCase(89.993f, 0, 170)]
    public void A_nearly_vertical_node_keeps_its_rotation(float pitch, float yaw, float roll)
    {
        const float toRadians = MathF.PI / 180;
        string path = Path.Combine(_root, "vertical.gltf");
        WriteGltf(
            path,
            [MeshDef("PartMesh", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 1]))],
            [
                NodeJson(
                    "Part",
                    mesh: 0,
                    rotation: Quaternion.CreateFromYawPitchRoll(yaw * toRadians, pitch * toRadians, roll * toRadians)
                ),
            ],
            [0]
        );
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };

        Assert.That(source.HasNodeTree, Is.True);
        AssertVector(model.Children.Single().Rotation.Value, new Vector3(pitch, -yaw, -roll), tolerance: 0.2f);
        AssertCreatedObjectsMatchBaked(model, source);
    }

    [Test]
    public void Saved_model_reopens_with_same_structure_world_positions_and_local_mark()
    {
        string path = WriteNestedTransformGltf(_root);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };
        string savedPath = Path.Combine(_root, "saved.json");
        CoreSerializer.StoreToUri(model, new Uri(savedPath));

        Model3D restored = CoreSerializer.RestoreFromUri<Model3D>(new Uri(savedPath));

        Assert.That(restored.Source.Value!.HasNodeTree, Is.True);
        Assert.That(restored.Children, Has.Count.EqualTo(model.Children.Count));
        AssertSameObject(model.Children[0], restored.Children[0]);
        Assert.That(
            CoreSerializer.SerializeToJsonObject(restored.Children[0]).ToJsonString(),
            Does.Contain("\"IsLocal\":true")
        );
        AssertCreatedObjectsMatchBaked(restored, restored.Source.Value!);
    }

    [Test]
    public void Relink_of_a_new_model_keeps_group_part_and_material_edits_and_uses_file_vertices()
    {
        string path = WriteNestedTransformGltf(_root);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };
        var group = (Group3D)model.Children.Single();
        var part = (MeshObject3D)((Group3D)group.Children.Single()).Children.Single();
        var originalMesh = (ModelMesh)part.Mesh.Value!;
        var originalVertices = originalMesh.Vertices.Value;
        var customMaterial = new PBRMaterial { Albedo = { Value = Colors.Red } };
        group.Position.Value = new Vector3(7, 8, 9);
        part.Name.Value = "CustomTip";
        part.Material.Value = customMaterial;
        part.Rotation.Value = new Vector3(15, 25, 35);

        string newPath = WriteNestedTransformGltf(_root, [0, 0, 0, 2, 0, 0, 0, 2, 1], "nested-updated.gltf");
        var loaded = new ModelSource();
        loaded.ReadFrom(new Uri(newPath));
        source.RelinkFrom(loaded);
        model.SynchronizeSourceGeometry();

        Assert.Multiple(() =>
        {
            Assert.That(model.Children.Single(), Is.SameAs(group));
            Assert.That(group.Position.Value, Is.EqualTo(new Vector3(7, 8, 9)));
            Assert.That(part.Name.Value, Is.EqualTo("CustomTip"));
            Assert.That(part.Material.Value, Is.SameAs(customMaterial));
            Assert.That(part.Rotation.Value, Is.EqualTo(new Vector3(15, 25, 35)));
            Assert.That(part.Mesh.Value, Is.SameAs(originalMesh));
            Assert.That(originalMesh.IsLocal, Is.True);
            Assert.That(originalMesh.Vertices.Value, Is.Not.EqualTo(originalVertices));
            Assert.That(originalMesh.Vertices.Value, Is.EqualTo(loaded.GetLocalMeshData(0).Vertices));
            Assert.That(originalMesh.Indices.Value, Is.EqualTo(loaded.GetLocalMeshData(0).Indices));
        });
    }

    // The axes that point up, to the front and to the right, with their signs.
    [TestCase(1, 1, 2, 1, 0, 1, TestName = "Fbx_with_Y_up_stands_upright")]
    [TestCase(2, 1, 1, -1, 0, 1, TestName = "Fbx_with_Z_up_stands_upright")]
    [TestCase(2, -1, 1, 1, 0, 1, TestName = "Fbx_with_negative_Z_up_stands_upright")]
    [TestCase(0, 1, 2, 1, 1, -1, TestName = "Fbx_with_X_up_stands_upright")]
    public void Fbx_stands_upright(int up, int upSign, int front, int frontSign, int right, int rightSign)
    {
        var upVertex = Vector3.Zero;
        upVertex[up] = 2 * upSign;
        var rightVertex = Vector3.Zero;
        rightVertex[right] = rightSign;
        string path = Path.Combine(_root, "axes.fbx");
        File.WriteAllText(
            path,
            FormattableString.Invariant(
                $$"""
                ; FBX 7.4.0 project file
                FBXHeaderExtension:  {
                	FBXHeaderVersion: 1003
                	FBXVersion: 7400
                }
                GlobalSettings:  {
                	Version: 1000
                	Properties70:  {
                		P: "UpAxis", "int", "Integer", "",{{up}}
                		P: "UpAxisSign", "int", "Integer", "",{{upSign}}
                		P: "FrontAxis", "int", "Integer", "",{{front}}
                		P: "FrontAxisSign", "int", "Integer", "",{{frontSign}}
                		P: "CoordAxis", "int", "Integer", "",{{right}}
                		P: "CoordAxisSign", "int", "Integer", "",{{rightSign}}
                	}
                }
                Objects:  {
                	Geometry: 1000, "Geometry::Part", "Mesh" {
                		Vertices: *9 {
                			a: 0,0,0,{{rightVertex.X}},{{rightVertex.Y}},{{rightVertex.Z}},{{upVertex.X}},{{upVertex.Y}},{{upVertex.Z}}
                		}
                		PolygonVertexIndex: *3 {
                			a: 0,1,-3
                		}
                		GeometryVersion: 124
                	}
                	Model: 2000, "Model::Part", "Mesh" {
                		Version: 232
                	}
                }
                Connections:  {
                	C: "OO",2000,0
                	C: "OO",1000,2000
                }
                """
            )
        );
        var source = new ModelSource();

        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };

        Assert.That(model.Scale.Value, Is.EqualTo(new Vector3(100)));
        Vector3[] expected = [Vector3.Zero, new(1, 0, 0), new(0, -2, 0)];
        Vector3[] actual = [.. source.GetMeshData(0).Vertices.Select(vertex => vertex.Position)];
        for (int i = 0; i < expected.Length; i++)
            Assert.That(Vector3.Distance(actual[i], expected[i]), Is.LessThan(1e-5f), $"{actual[i]} != {expected[i]}");
    }

    [TestCase("zup-3ds", true, true)]
    [TestCase("zup-3ds", false, false)]
    [TestCase("zup-dae", true, false, Description = "Never laid down, so the file itself was turned.")]
    public void Relink_keeps_only_the_turn_of_a_file_that_an_older_version_laid_down(
        string file,
        bool sameShape,
        bool keepsTurn
    )
    {
        var source = new ModelSource();
        source.ReadFrom(new Uri(WriteFile(file)));
        MeshData data = source.GetMeshData(0);
        ImmutableArray<Vertex3D> laidDown =
        [
            .. data.Vertices.Select(vertex => new Vertex3D(
                LayDown(vertex.Position),
                LayDown(vertex.Normal),
                vertex.TexCoord,
                new Vector4(LayDown(vertex.Tangent.AsVector3()), vertex.Tangent.W)
            )),
        ];
        var child = new MeshObject3D();
        var mesh = new ModelMesh
        {
            // With other texture coordinates than the file has now.
            Vertices =
            {
                Value =
                [
                    .. laidDown.Select(vertex =>
                        vertex with
                        {
                            Position = vertex.Position + (sameShape ? Vector3.Zero : new Vector3(0, 0.5f, 0)),
                            TexCoord = new Vector2(9, 9),
                        }
                    ),
                ],
            },
            Indices = { Value = data.Indices },
            SourceChildId = child.Id.Value,
            SourceMeshIndex = 0,
        };
        child.Mesh.Value = mesh;
        var model = new Model3D { Source = { Value = source } };
        model.Children.Clear();
        model.Children.Add(child);

        model.SynchronizeSourceGeometry();

        Assert.That(model.Children.Single(), Is.SameAs(child));
        Assert.That(mesh.Vertices.Value, Is.EqualTo(keepsTurn ? laidDown : data.Vertices));

        static Vector3 LayDown(Vector3 value) => new(value.X, value.Z, -value.Y);
    }

    [Test]
    public void Relink_of_an_old_project_keeps_baked_world_positions_and_flat_children()
    {
        string path = WriteNestedTransformGltf(_root);
        string jsonText = OldProjectJson.Replace("__SOURCE__", new Uri(path).AbsoluteUri);
        var json = (JsonObject)JsonNode.Parse(jsonText)!;
        var model = (Model3D)CoreSerializer.DeserializeFromJsonObject(json, typeof(Model3D))!;
        var source = model.Source.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(source.HasNodeTree, Is.True);
            Assert.That(model.Children, Has.Count.EqualTo(1));
        });
        var child = (MeshObject3D)model.Children.Single();
        var mesh = (ModelMesh)child.Mesh.Value!;
        var material = child.Material.Value;
        Guid childId = child.Id.Value;
        Guid meshId = mesh.Id.Value;
        Guid sourceChildId = mesh.SourceChildId;
        int sourceMeshIndex = mesh.SourceMeshIndex;
        var beforePositions = mesh.Vertices.Value.Select(vertex => vertex.Position).ToArray();
        Assert.That(mesh.IsLocal, Is.False);

        string copyPath = Path.Combine(_root, "nested-copy.gltf");
        File.Copy(path, copyPath);
        var loaded = new ModelSource();
        loaded.ReadFrom(new Uri(copyPath));
        source.RelinkFrom(loaded);
        model.SynchronizeSourceGeometry();

        MeshData baked = loaded.GetMeshData(0);
        MeshData local = loaded.GetLocalMeshData(0);
        Assert.Multiple(() =>
        {
            Assert.That(model.Children.Single(), Is.SameAs(child));
            Assert.That(child.Name.Value, Is.EqualTo("TipMesh"));
            Assert.That(child.Id.Value, Is.EqualTo(childId));
            Assert.That(child.Material.Value, Is.SameAs(material));
            Assert.That(child.Position.Value, Is.EqualTo(Vector3.Zero));
            Assert.That(child.Rotation.Value, Is.EqualTo(Vector3.Zero));
            Assert.That(child.Scale.Value, Is.EqualTo(Vector3.One));
            Assert.That(mesh.Id.Value, Is.EqualTo(meshId));
            Assert.That(mesh.SourceChildId, Is.EqualTo(sourceChildId));
            Assert.That(mesh.SourceMeshIndex, Is.EqualTo(sourceMeshIndex));
            Assert.That(mesh.IsLocal, Is.False);
            Assert.That(mesh.Vertices.Value, Has.Length.EqualTo(baked.Vertices.Length));
            Assert.That(mesh.Indices.Value, Is.EqualTo(baked.Indices));
        });
        for (int i = 0; i < baked.Vertices.Length; i++)
        {
            AssertVector(mesh.Vertices.Value[i].Position, beforePositions[i]);
            AssertVector(mesh.Vertices.Value[i].Position, baked.Vertices[i].Position);
            AssertVector(mesh.Vertices.Value[i].Normal, baked.Vertices[i].Normal);
        }
        Assert.That(mesh.Vertices.Value[0].Position, Is.Not.EqualTo(local.Vertices[0].Position));
    }

    [Test]
    public void Relink_adds_a_missing_mesh_and_removes_a_surplus_mesh()
    {
        string onePath = WriteOneObjectObj(_root);
        string twoPath = WriteTwoObjectObj(_root);
        var source = new ModelSource();
        source.ReadFrom(new Uri(onePath));
        var model = new Model3D { Source = { Value = source } };
        var existing = (MeshObject3D)model.Children.Single();
        existing.Name.Value = "Edited part";
        var existingMesh = (ModelMesh)existing.Mesh.Value!;
        var existingMaterial = existing.Material.Value;

        var two = new ModelSource();
        two.ReadFrom(new Uri(twoPath));
        source.RelinkFrom(two);
        model.SynchronizeSourceGeometry();

        Assert.That(model.Children, Has.Count.EqualTo(2));
        Assert.That(model.Children[0], Is.SameAs(existing));
        var added = (MeshObject3D)model.Children[1];
        var addedMesh = (ModelMesh)added.Mesh.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(existing.Name.Value, Is.EqualTo("Edited part"));
            Assert.That(existing.Material.Value, Is.SameAs(existingMaterial));
            Assert.That(existingMesh.IsLocal, Is.True);
            Assert.That(added.Name.Value, Is.EqualTo("Beta"));
            Assert.That(added.Position.Value, Is.EqualTo(Vector3.Zero));
            Assert.That(added.Rotation.Value, Is.EqualTo(Vector3.Zero));
            Assert.That(added.Scale.Value, Is.EqualTo(Vector3.One));
            Assert.That(addedMesh.IsLocal, Is.False);
            Assert.That(addedMesh.SourceMeshIndex, Is.EqualTo(1));
            Assert.That(addedMesh.SourceChildId, Is.EqualTo(added.Id.Value));
            Assert.That(addedMesh.Vertices.Value, Is.EqualTo(two.GetMeshData(1).Vertices));
            Assert.That(addedMesh.Indices.Value, Is.EqualTo(two.GetMeshData(1).Indices));
        });

        var one = new ModelSource();
        one.ReadFrom(new Uri(onePath));
        source.RelinkFrom(one);
        model.SynchronizeSourceGeometry();

        Assert.Multiple(() =>
        {
            Assert.That(model.Children, Has.Count.EqualTo(1));
            Assert.That(model.Children.Single(), Is.SameAs(existing));
            Assert.That(existing.Name.Value, Is.EqualTo("Edited part"));
            Assert.That(existing.Mesh.Value, Is.SameAs(existingMesh));
            Assert.That(existingMesh.IsLocal, Is.True);
            Assert.That(existingMesh.Vertices.Value, Is.EqualTo(one.GetLocalMeshData(0).Vertices));
        });
    }

    [Test]
    public void Rollback_restores_a_nested_model_completely()
    {
        string nestedPath = WriteNestedTransformGltf(_root);
        var source = new ModelSource();
        source.ReadFrom(new Uri(nestedPath));
        var model = new Model3D { Source = { Value = source } };
        var arm = (Group3D)model.Children.Single();
        string before = SerializeChildren(model);
        Action rollback = model.CaptureGeometryRollback();

        var shared = new ModelSource();
        shared.ReadFrom(new Uri(WriteSharedAndMultiPrimitiveGltf(_root)));
        source.RelinkFrom(shared);
        model.SynchronizeSourceGeometry();
        Assert.That(SerializeChildren(model), Is.Not.EqualTo(before));
        Assert.That(model.Children, Has.Count.EqualTo(5));

        rollback();
        Assert.That(SerializeChildren(model), Is.EqualTo(before));
        Assert.That(model.Children.Single(), Is.SameAs(arm));
        Assert.That(arm.Children.Single(), Is.TypeOf<Group3D>());
        Assert.That(((Group3D)arm.Children.Single()).Children.Single(), Is.TypeOf<MeshObject3D>());
    }

    [Test]
    public void Rollback_restores_lists_and_mark_after_a_fewer_mesh_relink()
    {
        string sharedPath = WriteSharedAndMultiPrimitiveGltf(_root);
        var source = new ModelSource();
        source.ReadFrom(new Uri(sharedPath));
        var model = new Model3D { Source = { Value = source } };
        string before = SerializeChildren(model);
        Action rollback = model.CaptureGeometryRollback();

        var nested = new ModelSource();
        nested.ReadFrom(new Uri(WriteNestedTransformGltf(_root, fileName: "other.gltf")));
        source.RelinkFrom(nested);
        model.SynchronizeSourceGeometry();
        Assert.That(SerializeChildren(model), Is.Not.EqualTo(before));

        rollback();
        Assert.That(SerializeChildren(model), Is.EqualTo(before));
        Assert.That(((ModelMesh)((MeshObject3D)model.Children[0]).Mesh.Value!).IsLocal, Is.True);
        Assert.That(model.Children, Has.Count.EqualTo(4));
        Assert.That(((Group3D)model.Children[2]).Children, Has.Count.EqualTo(2));
    }

    [Test]
    public void Source_exposes_the_recorded_node_tree_and_local_mesh_data()
    {
        string path = WriteNestedTransformGltf(_root);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));

        ModelNode root = source.RootNode!;
        ModelNode finger = root.Children.Single();
        ModelNode tip = finger.Children.Single();
        Assert.Multiple(() =>
        {
            Assert.That(root.Name, Is.EqualTo("Arm"));
            Assert.That(root.Position, Is.EqualTo(new Vector3(10, -20, -30)));
            Assert.That(root.Rotation, Is.EqualTo(new Vector3(45, -30, -60)));
            Assert.That(root.Scale, Is.EqualTo(new Vector3(2, 2, 2)));
            Assert.That(finger.Name, Is.EqualTo("Finger"));
            Assert.That(tip.Name, Is.EqualTo("Tip"));
            Assert.That(tip.MeshIndices, Is.EqualTo(new[] { 0 }));
            Assert.That(source.GetLocalMeshData(0).Indices, Is.EqualTo(new uint[] { 2, 1, 0 }));
        });
    }

    private string WriteFile(string file) =>
        file switch
        {
            "nested" => WriteNestedTransformGltf(_root),
            "mirror" => WriteMirrorGltf(_root),
            "shared" => WriteSharedAndMultiPrimitiveGltf(_root),
            "two-objects" => WriteTwoObjectObj(_root),
            "two-materials" => WriteTwoMaterialObj(_root),
            "zup-dae" => WriteZUpCollada(_root),
            "zup-3ds" => WriteZUp3ds(_root),
            _ => throw new ArgumentOutOfRangeException(nameof(file), file, null),
        };

    private string WriteFallbackFile(string kind) =>
        kind switch
        {
            "shear" => WriteShearGltf(_root),
            "zero-scale" => WriteZeroScaleGltf(_root),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
        };

    private static MeshExpectation[] Expectations(string file) =>
        file switch
        {
            "nested" =>
            [
                new(
                    "TipMesh",
                    0,
                    [new(10, -20, -30), new(14.435194f, -23.674234f, -31.68198f), new(13, -17.171574f, -28.26795f)],
                    [s_nestedNormal, s_nestedNormal, s_nestedNormal],
                    [2, 1, 0]
                ),
            ],
            "mirror" =>
            [
                new(
                    "OuterMesh",
                    0,
                    [new(1, -2, -3), new(0, -2, -3), new(1, -3, -4)],
                    [new(0, 0.7071068f, -0.7071068f), new(0, 0.7071068f, -0.7071068f), new(0, 0.7071068f, -0.7071068f)],
                    [0, 1, 2]
                ),
                new(
                    "ChildMesh",
                    0,
                    [new(-2, -6, -3), new(-2, -6.5f, -3), new(-1.5f, -6, -4)],
                    [
                        new(-0.89442724f, 0, -0.44721362f),
                        new(-0.89442724f, 0, -0.44721362f),
                        new(-0.89442724f, 0, -0.44721362f),
                    ],
                    [0, 1, 2]
                ),
                new(
                    "InnerMesh",
                    0,
                    [new(-1, -6, -3), new(-1, -5.75f, -3), new(-0.75f, -6, -4)],
                    [
                        new(-0.97014254f, 0, -0.24253564f),
                        new(-0.97014254f, 0, -0.24253564f),
                        new(-0.97014254f, 0, -0.24253564f),
                    ],
                    [2, 1, 0]
                ),
            ],
            "shared" =>
            [
                new(
                    "SharedMesh",
                    0,
                    [new(1, 0, 0), new(2, 0, 0), new(1, -1, -1)],
                    [new(0, 0.7071068f, -0.7071068f), new(0, 0.7071068f, -0.7071068f), new(0, 0.7071068f, -0.7071068f)],
                    [2, 1, 0]
                ),
                new(
                    "SharedMesh",
                    0,
                    [new(-1, 0, 0), new(0, 0, 0), new(-1, -1, -1)],
                    [new(0, 0.7071068f, -0.7071068f), new(0, 0.7071068f, -0.7071068f), new(0, 0.7071068f, -0.7071068f)],
                    [2, 1, 0]
                ),
                new(
                    "Panel-0",
                    0,
                    [new(0, 0, 0), new(1, 0, 0), new(0, -1, 0)],
                    [new(0, 0, -1), new(0, 0, -1), new(0, 0, -1)],
                    [2, 1, 0]
                ),
                new(
                    "Panel-1",
                    0,
                    [new(0, 0, -1), new(1, 0, -1), new(0, -1, -1)],
                    [new(0, 0, -1), new(0, 0, -1), new(0, 0, -1)],
                    [2, 1, 0]
                ),
                new(
                    "UnnamedHolderMesh",
                    0,
                    [new(0, 0, 0), new(0.5f, 0, 0), new(0, -0.5f, -0.5f)],
                    [new(0, 0.7071068f, -0.7071068f), new(0, 0.7071068f, -0.7071068f), new(0, 0.7071068f, -0.7071068f)],
                    [2, 1, 0]
                ),
            ],
            "two-objects" =>
            [
                new(
                    "Alpha",
                    0,
                    [new(0, 0, 0), new(1, 0, 0), new(0, -1, 0)],
                    [new(0, 0, -1), new(0, 0, -1), new(0, 0, -1)],
                    [2, 1, 0]
                ),
                new(
                    "Beta",
                    0,
                    [new(2, 0, 0), new(3, 0, 0), new(2, -1, 0)],
                    [new(0, 0, -1), new(0, 0, -1), new(0, 0, -1)],
                    [2, 1, 0]
                ),
            ],
            "two-materials" =>
            [
                new(
                    "Multi",
                    1,
                    [new(0, 0, 0), new(1, 0, 0), new(0, -1, 0)],
                    [new(0, 0, -1), new(0, 0, -1), new(0, 0, -1)],
                    [2, 1, 0]
                ),
                new(
                    "Green",
                    2,
                    [new(2, 0, 0), new(3, 0, 0), new(2, -1, 0)],
                    [new(0, 0, -1), new(0, 0, -1), new(0, 0, -1)],
                    [2, 1, 0]
                ),
            ],
            "zup-dae" =>
            [
                new(
                    "tri-mesh",
                    0,
                    [new(11, -33, 22), new(12, -33, 22), new(11, -33, 23)],
                    [new(0, -1, 0), new(0, -1, 0), new(0, -1, 0)],
                    [2, 1, 0]
                ),
            ],
            "zup-3ds" =>
            [
                new(
                    "0",
                    0,
                    [new(0, 0, 0), new(1, 0, 0), new(0, -2, 1)],
                    [
                        new(0, -0.44721362f, -0.8944272f),
                        new(0, -0.44721362f, -0.8944272f),
                        new(0, -0.44721362f, -0.8944272f),
                    ],
                    [2, 1, 0]
                ),
            ],
            _ => throw new ArgumentOutOfRangeException(nameof(file), file, null),
        };

    private static void AssertBakedData(ModelSource source, MeshExpectation[] expected)
    {
        Assert.That(source.MeshCount, Is.EqualTo(expected.Length));
        for (int i = 0; i < expected.Length; i++)
        {
            MeshData mesh = source.GetMeshData(i);
            MeshExpectation exp = expected[i];
            Assert.Multiple(() =>
            {
                Assert.That(mesh.Name, Is.EqualTo(exp.Name), $"mesh {i} name");
                Assert.That(mesh.MaterialIndex, Is.EqualTo(exp.Material), $"mesh {i} material");
                Assert.That(mesh.Vertices, Has.Length.EqualTo(exp.Positions.Length), $"mesh {i} vertices");
                Assert.That(mesh.Indices, Is.EqualTo(exp.Indices), $"mesh {i} indices");
            });
            for (int v = 0; v < exp.Positions.Length; v++)
            {
                AssertVector(mesh.Vertices[v].Position, exp.Positions[v], $"mesh {i} vertex {v} position");
                AssertVector(mesh.Vertices[v].Normal, exp.Normals[v], $"mesh {i} vertex {v} normal");
            }
        }
    }

    private static void AssertWindingConsistent(MeshData mesh)
    {
        if (mesh.Indices.Length < 3)
            return;
        Vector3 a = mesh.Vertices[(int)mesh.Indices[0]].Position;
        Vector3 b = mesh.Vertices[(int)mesh.Indices[1]].Position;
        Vector3 c = mesh.Vertices[(int)mesh.Indices[2]].Position;
        Vector3 normal = mesh.Vertices[(int)mesh.Indices[0]].Normal;
        Assert.That(
            Vector3.Dot(Vector3.Normalize(Vector3.Cross(b - a, c - a)), normal),
            Is.EqualTo(-1f).Within(0.0001f),
            mesh.Name ?? "<unnamed>"
        );
    }

    private static void AssertWindingConsistent(ReadOnlySpan<Vertex3D> vertices, ReadOnlySpan<uint> indices)
    {
        if (indices.Length < 3)
            return;
        Vector3 a = vertices[(int)indices[0]].Position;
        Vector3 b = vertices[(int)indices[1]].Position;
        Vector3 c = vertices[(int)indices[2]].Position;
        Vector3 normal = vertices[(int)indices[0]].Normal;
        Assert.That(
            Vector3.Dot(Vector3.Normalize(Vector3.Cross(b - a, c - a)), normal),
            Is.EqualTo(-1f).Within(0.0001f)
        );
    }

    private static void AssertCreatedObjectsMatchBaked(Model3D model, ModelSource source)
    {
        var seen = new HashSet<int>();
        void Visit(Object3D obj, Matrix4x4 parentWorld)
        {
            Vector3 scale = obj.Scale.Value;
            Assert.That(scale.X, Is.GreaterThan(0f), $"{obj.Name.Value} scale X");
            Assert.That(scale.Y, Is.GreaterThan(0f), $"{obj.Name.Value} scale Y");
            Assert.That(scale.Z, Is.GreaterThan(0f), $"{obj.Name.Value} scale Z");
            using var resource = (Object3D.Resource)obj.ToResource(CompositionContext.Default);
            Matrix4x4 world = resource.GetWorldMatrix() * parentWorld;
            if (obj is MeshObject3D meshObject)
            {
                var modelMesh = (ModelMesh)meshObject.Mesh.Value!;
                int index = modelMesh.SourceMeshIndex;
                Assert.That(seen.Add(index), Is.True, $"mesh {index} appears once");
                Assert.That(modelMesh.IsLocal, Is.True, $"mesh {index} is local");
                MeshData expected = source.GetMeshData(index);
                Mesh.Resource? meshResource = resource.GetMesh();
                Assert.That(meshResource, Is.Not.Null, $"mesh {index} resource");
                ReadOnlySpan<Vertex3D> vertices = meshResource!.GetVertices();
                ReadOnlySpan<uint> indices = meshResource.GetIndices();
                Assert.That(vertices.Length, Is.EqualTo(expected.Vertices.Length), $"mesh {index} vertex count");
                Assert.That(indices.ToArray(), Is.EqualTo(expected.Indices), $"mesh {index} indices");
                Assert.That(Matrix4x4.Invert(world, out Matrix4x4 inverse), Is.True);
                Matrix4x4 normalMatrix = Matrix4x4.Transpose(inverse);
                for (int v = 0; v < vertices.Length; v++)
                {
                    Vector3 point = Vector3.Transform(vertices[v].Position, world);
                    AssertVector(point, expected.Vertices[v].Position, $"mesh {index} vertex {v} world position");
                    Vector3 normal = Vector3.TransformNormal(vertices[v].Normal, normalMatrix);
                    AssertVector(
                        Vector3.Normalize(normal),
                        expected.Vertices[v].Normal,
                        $"mesh {index} vertex {v} world normal"
                    );
                }
                AssertWindingConsistent(vertices, indices);
            }
            if (obj is Group3D group)
            {
                foreach (Object3D child in group.Children)
                    Visit(child, world);
            }
        }
        foreach (Object3D child in model.Children)
            Visit(child, Matrix4x4.Identity);
        Assert.That(seen, Is.EquivalentTo(Enumerable.Range(0, source.MeshCount)));
    }

    private static void AssertSameObject(Object3D expected, Object3D actual)
    {
        Assert.That(actual.GetType(), Is.EqualTo(expected.GetType()));
        Assert.That(actual.Id.Value, Is.EqualTo(expected.Id.Value));
        Assert.That(actual.Name.Value, Is.EqualTo(expected.Name.Value));
        Assert.That(actual.Position.Value, Is.EqualTo(expected.Position.Value));
        Assert.That(actual.Rotation.Value, Is.EqualTo(expected.Rotation.Value));
        Assert.That(actual.Scale.Value, Is.EqualTo(expected.Scale.Value));
        if (expected is MeshObject3D expectedMesh)
        {
            var actualMesh = (MeshObject3D)actual;
            var em = (ModelMesh)expectedMesh.Mesh.Value!;
            var am = (ModelMesh)actualMesh.Mesh.Value!;
            Assert.That(am.Id.Value, Is.EqualTo(em.Id.Value));
            Assert.That(am.SourceMeshIndex, Is.EqualTo(em.SourceMeshIndex));
            Assert.That(am.SourceChildId, Is.EqualTo(em.SourceChildId));
            Assert.That(am.IsLocal, Is.EqualTo(em.IsLocal));
            Assert.That(am.Vertices.Value, Has.Length.EqualTo(em.Vertices.Value.Length));
            Assert.That(am.Indices.Value, Is.EqualTo(em.Indices.Value));
            for (int i = 0; i < em.Vertices.Value.Length; i++)
            {
                AssertVector(am.Vertices.Value[i].Position, em.Vertices.Value[i].Position);
                AssertVector(am.Vertices.Value[i].Normal, em.Vertices.Value[i].Normal);
            }
            Assert.That(actualMesh.Material.Value?.Id.Value, Is.EqualTo(expectedMesh.Material.Value?.Id.Value));
        }
        else if (expected is Group3D expectedGroup)
        {
            var actualGroup = (Group3D)actual;
            Assert.That(actualGroup.Children, Has.Count.EqualTo(expectedGroup.Children.Count));
            for (int i = 0; i < expectedGroup.Children.Count; i++)
                AssertSameObject(expectedGroup.Children[i], actualGroup.Children[i]);
        }
    }

    private static string SerializeChildren(Model3D model) =>
        new JsonArray([.. model.Children.Select(child => CoreSerializer.SerializeToJsonObject(child))]).ToJsonString();

    private static void AssertVector(
        Vector3 actual,
        Vector3 expected,
        string? message = null,
        float tolerance = 1e-4f
    ) => Assert.That(Vector3.Distance(actual, expected), Is.LessThan(tolerance), message ?? $"{actual} != {expected}");

    private static string WriteNestedTransformGltf(
        string dir,
        float[]? positions = null,
        string fileName = "nested.gltf"
    )
    {
        Quaternion parentRotation = Quaternion.CreateFromYawPitchRoll(MathF.PI / 6, MathF.PI / 4, MathF.PI / 3);
        Quaternion childRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2);
        var nodes = new[]
        {
            NodeJson("Arm", children: [1], translation: [10, 20, 30], rotation: parentRotation, scale: [2, 2, 2]),
            NodeJson("Finger", children: [2], rotation: childRotation, scale: [3, 1, 2]),
            NodeJson("Tip", mesh: 0),
        };
        string path = Path.Combine(dir, fileName);
        WriteGltf(path, [MeshDef("TipMesh", Primitive(positions ?? [0, 0, 0, 1, 0, 0, 0, 1, 1]))], nodes, [0]);
        return path;
    }

    private static string WriteMirrorGltf(string dir)
    {
        var nodes = new[]
        {
            NodeJson("MirrorRoot", mesh: 0, children: [1], translation: [1, 2, 3], scale: [-1, 1, 1]),
            NodeJson(
                "Pivot",
                mesh: 1,
                children: [2],
                translation: [3, 4, 0],
                rotation: Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2)
            ),
            NodeJson("InnerMirror", mesh: 2, translation: [0, 1, 0], scale: [-1, 1, 1]),
        };
        var meshes = new[]
        {
            MeshDef("OuterMesh", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 1])),
            MeshDef("ChildMesh", Primitive([0, 0, 0, 0.5f, 0, 0, 0, 0.5f, 1])),
            MeshDef("InnerMesh", Primitive([0, 0, 0, 0.25f, 0, 0, 0, 0.25f, 1])),
        };
        string path = Path.Combine(dir, "mirror.gltf");
        WriteGltf(path, meshes, nodes, [0]);
        return path;
    }

    private static string WriteSharedAndMultiPrimitiveGltf(string dir)
    {
        var nodes = new[]
        {
            NodeJson("InstanceA", mesh: 0, translation: [1, 0, 0]),
            NodeJson("InstanceB", mesh: 0, translation: [-1, 0, 0]),
            NodeJson("MultiPart", mesh: 1),
            NodeJson("Empty"),
            NodeJson(null, mesh: 2),
        };
        var meshes = new[]
        {
            MeshDef("SharedMesh", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 1])),
            new GltfMeshDef("Panel", [Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0]), Primitive([0, 0, 1, 1, 0, 1, 0, 1, 1])]),
            MeshDef("UnnamedHolderMesh", Primitive([0, 0, 0, 0.5f, 0, 0, 0, 0.5f, 0.5f])),
        };
        string path = Path.Combine(dir, "shared.gltf");
        WriteGltf(path, meshes, nodes, [0, 1, 2, 3, 4]);
        return path;
    }

    private static string WriteTwoObjectObj(string dir)
    {
        string path = Path.Combine(dir, "two-objects.obj");
        File.WriteAllText(
            path,
            """
            o Alpha
            v 0 0 0
            v 1 0 0
            v 0 1 0
            f 1 2 3
            o Beta
            v 2 0 0
            v 3 0 0
            v 2 1 0
            f 4 5 6
            """
        );
        return path;
    }

    private static string WriteOneObjectObj(string dir)
    {
        string path = Path.Combine(dir, "one-object.obj");
        File.WriteAllText(
            path,
            """
            o Only
            v 0 0 0
            v 1 0 0
            v 0 1 0
            f 1 2 3
            """
        );
        return path;
    }

    private static string WriteTwoMaterialObj(string dir)
    {
        File.WriteAllText(
            Path.Combine(dir, "two.mtl"),
            """
            newmtl Red
            Kd 1 0 0
            newmtl Green
            Kd 0 1 0
            """
        );
        string path = Path.Combine(dir, "two-materials.obj");
        File.WriteAllText(
            path,
            """
            mtllib two.mtl
            o Multi
            v 0 0 0
            v 1 0 0
            v 0 1 0
            v 2 0 0
            v 3 0 0
            v 2 1 0
            usemtl Red
            f 1 2 3
            usemtl Green
            f 4 5 6
            """
        );
        return path;
    }

    private static string WriteUnnamedObj(string dir)
    {
        string path = Path.Combine(dir, "unnamed.obj");
        File.WriteAllText(
            path,
            """
            v 0 0 0
            v 1 0 0
            v 0 1 0
            f 1 2 3
            """
        );
        return path;
    }

    private static string WriteZUpCollada(string dir)
    {
        string path = Path.Combine(dir, "zup.dae");
        File.WriteAllText(
            path,
            """
            <?xml version="1.0" encoding="utf-8"?>
            <COLLADA xmlns="http://www.collada.org/2005/11/COLLADASchema" version="1.4.1">
              <asset><up_axis>Z_UP</up_axis></asset>
              <library_geometries>
                <geometry id="tri-mesh" name="Tri">
                  <mesh>
                    <source id="tri-positions">
                      <float_array id="tri-positions-array" count="9">0 0 0 1 0 0 0 1 0</float_array>
                      <technique_common>
                        <accessor source="#tri-positions-array" count="3" stride="3">
                          <param name="X" type="float"/><param name="Y" type="float"/><param name="Z" type="float"/>
                        </accessor>
                      </technique_common>
                    </source>
                    <vertices id="tri-vertices">
                      <input semantic="POSITION" source="#tri-positions"/>
                    </vertices>
                    <triangles count="1">
                      <input semantic="VERTEX" source="#tri-vertices" offset="0"/>
                      <p>0 1 2</p>
                    </triangles>
                  </mesh>
                </geometry>
              </library_geometries>
              <library_visual_scenes>
                <visual_scene id="Scene" name="Scene">
                  <node id="Parent" name="Parent">
                    <translate>10 20 30</translate>
                    <node id="Child" name="Child">
                      <translate>1 2 3</translate>
                      <instance_geometry url="#tri-mesh"/>
                    </node>
                  </node>
                </visual_scene>
              </library_visual_scenes>
              <scene><instance_visual_scene url="#Scene"/></scene>
            </COLLADA>
            """
        );
        return path;
    }

    private static string WriteZUp3ds(string dir)
    {
        string path = Path.Combine(dir, "zup.3ds");
        byte[] vertices = new byte[2 + 36];
        BitConverter.GetBytes((ushort)3).CopyTo(vertices, 0);
        float[] xyz = [0, 0, 0, 1, 0, 0, 0, 1, 2];
        for (int i = 0; i < xyz.Length; i++)
            BitConverter.GetBytes(xyz[i]).CopyTo(vertices, 2 + i * 4);
        byte[] faces = new byte[2 + 8];
        BitConverter.GetBytes((ushort)1).CopyTo(faces, 0);
        BitConverter.GetBytes((ushort)0).CopyTo(faces, 2);
        BitConverter.GetBytes((ushort)1).CopyTo(faces, 4);
        BitConverter.GetBytes((ushort)2).CopyTo(faces, 6);
        BitConverter.GetBytes((ushort)0).CopyTo(faces, 8);
        byte[] nameBytes = Encoding.ASCII.GetBytes("Tri\0");
        byte[] meshData = [.. nameBytes, .. Chunk(0x4100, [.. Chunk(0x4110, vertices), .. Chunk(0x4120, faces)])];
        byte[] editor = Chunk(0x3D3D, Chunk(0x4000, meshData));
        File.WriteAllBytes(path, Chunk(0x4D4D, editor));
        return path;
    }

    private static byte[] Chunk(ushort id, byte[] data)
    {
        byte[] result = new byte[data.Length + 6];
        BitConverter.GetBytes(id).CopyTo(result, 0);
        BitConverter.GetBytes((uint)result.Length).CopyTo(result, 2);
        data.CopyTo(result, 6);
        return result;
    }

    private static string WritePivotFbx(string dir)
    {
        string path = Path.Combine(dir, "pivot.fbx");
        File.WriteAllText(
            path,
            """
            ; FBX 7.4.0 project file
            FBXHeaderExtension:  {
            	FBXHeaderVersion: 1003
            	FBXVersion: 7400
            }
            GlobalSettings:  {
            	Version: 1000
            	Properties70:  {
            		P: "UpAxis", "int", "Integer", "",1
            		P: "UpAxisSign", "int", "Integer", "",1
            		P: "FrontAxis", "int", "Integer", "",2
            		P: "FrontAxisSign", "int", "Integer", "",1
            		P: "CoordAxis", "int", "Integer", "",0
            		P: "CoordAxisSign", "int", "Integer", "",1
            		P: "UnitScaleFactor", "double", "Number", "",1
            	}
            }
            Objects:  {
            	Geometry: 1000, "Geometry::PivotedMesh", "Mesh" {
            		Vertices: *9 {
            			a: 0,0,0,1,0,0,0,1,1
            		}
            		PolygonVertexIndex: *3 {
            			a: 0,1,-3
            		}
            		GeometryVersion: 124
            	}
            	Geometry: 1001, "Geometry::ChildMesh", "Mesh" {
            		Vertices: *9 {
            			a: 0,0,0,2,0,0,0,3,1
            		}
            		PolygonVertexIndex: *3 {
            			a: 0,1,-3
            		}
            		GeometryVersion: 124
            	}
            	Model: 2000, "Model::Pivoted", "Mesh" {
            		Version: 232
            		Properties70:  {
            			P: "RotationOffset", "Vector3D", "Vector", "",0.5,0,0
            			P: "RotationPivot", "Vector3D", "Vector", "",1,2,3
            			P: "ScalingOffset", "Vector3D", "Vector", "",0,0.25,0
            			P: "ScalingPivot", "Vector3D", "Vector", "",1,0,1
            			P: "RotationActive", "bool", "", "",1
            			P: "PreRotation", "Vector3D", "Vector", "",15,0,0
            			P: "PostRotation", "Vector3D", "Vector", "",0,0,30
            			P: "Lcl Translation", "Lcl Translation", "", "A",5,6,7
            			P: "Lcl Rotation", "Lcl Rotation", "", "A",10,20,30
            			P: "Lcl Scaling", "Lcl Scaling", "", "A",2,2,2
            		}
            		Shading: T
            		Culling: "CullingOff"
            	}
            	Model: 2001, "Model::Child", "Mesh" {
            		Version: 232
            		Properties70:  {
            			P: "RotationActive", "bool", "", "",1
            			P: "PostRotation", "Vector3D", "Vector", "",0,40,0
            			P: "Lcl Translation", "Lcl Translation", "", "A",1,2,3
            			P: "GeometricTranslation", "Vector3D", "Vector", "",0,1,0
            		}
            		Shading: T
            		Culling: "CullingOff"
            	}
            }
            Connections:  {
            	C: "OO",2000,0
            	C: "OO",2001,2000
            	C: "OO",1000,2000
            	C: "OO",1001,2001
            }
            """
        );
        return path;
    }

    // The positions Assimp gives when it applies the transforms of the nodes itself, in Beutl's space.
    private static unsafe Vector3[][] ImportWithTransformsAppliedByAssimp(string path)
    {
        using AssimpApi assimp = AssimpApi.GetApi();
        Silk.NET.Assimp.PropertyStore* properties = assimp.CreatePropertyStore();
        assimp.SetImportPropertyInteger(properties, "PP_PTV_KEEP_HIERARCHY", 1);
        Silk.NET.Assimp.Scene* scene = assimp.ImportFileExWithProperties(
            path,
            (uint)(
                PostProcessSteps.Triangulate
                | PostProcessSteps.JoinIdenticalVertices
                | PostProcessSteps.PreTransformVertices
            ),
            null,
            properties
        );
        try
        {
            Assert.That(scene != null, assimp.GetErrorStringS());
            var meshes = new Vector3[scene->MNumMeshes][];
            for (int i = 0; i < meshes.Length; i++)
            {
                Silk.NET.Assimp.Mesh* mesh = scene->MMeshes[i];
                meshes[i] = new Vector3[mesh->MNumVertices];
                for (int v = 0; v < meshes[i].Length; v++)
                    meshes[i][v] = CoordinateSystem3D.FromYUp(mesh->MVertices[v]);
            }

            return meshes;
        }
        finally
        {
            assimp.ReleaseImport(scene);
            assimp.ReleasePropertyStore(properties);
        }
    }

    private static string WriteShearGltf(string dir)
    {
        var nodes = new[] { NodeJson("Sheared", mesh: 0, matrix: [1, 0, 0, 0, 0.5f, 1, 0, 0, 0, 0, 1, 0, 5, 6, 7, 1]) };
        string path = Path.Combine(dir, "shear.gltf");
        WriteGltf(path, [MeshDef("ShearMesh", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0]))], nodes, [0]);
        return path;
    }

    private static string WriteZeroScaleGltf(string dir)
    {
        var nodes = new[] { NodeJson("ZeroScale", mesh: 0, translation: [1, 2, 3], scale: [0, 1, 1]) };
        string path = Path.Combine(dir, "zero-scale.gltf");
        WriteGltf(path, [MeshDef("ZeroMesh", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0]))], nodes, [0]);
        return path;
    }

    private static GltfPrimitive Primitive(
        float[] positions,
        float[]? normals = null,
        int material = -1,
        float[]? textureCoordinates = null
    ) => new(positions, normals, material, textureCoordinates);

    private static GltfMeshDef MeshDef(string? name, params GltfPrimitive[] primitives) => new(name, primitives);

    private static JsonObject NodeJson(
        string? name,
        int? mesh = null,
        int[]? children = null,
        float[]? translation = null,
        Quaternion? rotation = null,
        float[]? scale = null,
        float[]? matrix = null
    )
    {
        var node = new JsonObject();
        if (name != null)
            node["name"] = name;
        if (mesh != null)
            node["mesh"] = mesh.Value;
        if (children != null)
            node["children"] = new JsonArray([.. children.Select(c => (JsonNode)c)]);
        if (translation != null)
            node["translation"] = new JsonArray([.. translation.Select(v => (JsonNode)v)]);
        if (rotation != null)
        {
            Quaternion q = rotation.Value;
            node["rotation"] = new JsonArray(q.X, q.Y, q.Z, q.W);
        }
        if (scale != null)
            node["scale"] = new JsonArray([.. scale.Select(v => (JsonNode)v)]);
        if (matrix != null)
            node["matrix"] = new JsonArray([.. matrix.Select(v => (JsonNode)v)]);
        return node;
    }

    private sealed record GltfPrimitive(float[] Positions, float[]? Normals, int Material, float[]? TextureCoordinates);

    private sealed record GltfMeshDef(string? Name, GltfPrimitive[] Primitives);

    private static void WriteGltf(string path, GltfMeshDef[] meshes, JsonObject[] nodes, int[] roots)
    {
        var buffer = new List<byte>();
        var bufferViews = new JsonArray();
        var accessors = new JsonArray();
        var gltfMeshes = new JsonArray();
        var materials = new JsonArray();
        bool hasMaterials = false;
        foreach (GltfMeshDef meshDef in meshes)
        {
            var primitives = new JsonArray();
            foreach (GltfPrimitive primitive in meshDef.Primitives)
            {
                var attributes = new JsonObject();
                attributes["POSITION"] = AddAccessor(primitive.Positions, bufferViews, accessors, buffer);
                if (primitive.Normals is { } normals)
                    attributes["NORMAL"] = AddAccessor(normals, bufferViews, accessors, buffer);
                if (primitive.TextureCoordinates is { } textureCoordinates)
                    attributes["TEXCOORD_0"] = AddAccessor(
                        textureCoordinates,
                        bufferViews,
                        accessors,
                        buffer,
                        stride: 2
                    );
                var prim = new JsonObject { ["attributes"] = attributes, ["mode"] = 4 };
                if (primitive.Material >= 0)
                {
                    prim["material"] = primitive.Material;
                    hasMaterials = true;
                }
                primitives.Add(prim);
            }
            var gltfMesh = new JsonObject { ["primitives"] = primitives };
            if (meshDef.Name != null)
                gltfMesh["name"] = meshDef.Name;
            gltfMeshes.Add(gltfMesh);
        }
        var root = new JsonObject
        {
            ["asset"] = new JsonObject { ["version"] = "2.0" },
            ["scene"] = 0,
            ["scenes"] = new JsonArray(
                new JsonObject { ["nodes"] = new JsonArray([.. roots.Select(r => (JsonNode)r)]) }
            ),
            ["nodes"] = new JsonArray([.. nodes.Select(n => (JsonNode)n)]),
            ["meshes"] = gltfMeshes,
            ["buffers"] = new JsonArray(
                new JsonObject
                {
                    ["uri"] = "data:application/octet-stream;base64," + Convert.ToBase64String(buffer.ToArray()),
                    ["byteLength"] = buffer.Count,
                }
            ),
            ["bufferViews"] = bufferViews,
            ["accessors"] = accessors,
        };
        if (hasMaterials)
        {
            for (int i = 0; i < Math.Max(1, meshes.SelectMany(m => m.Primitives).Max(p => p.Material) + 1); i++)
            {
                materials.Add(
                    new JsonObject
                    {
                        ["pbrMetallicRoughness"] = new JsonObject
                        {
                            ["baseColorFactor"] = new JsonArray(1, 1, 1, 1),
                            ["roughnessFactor"] = 0.5,
                            ["metallicFactor"] = 0,
                        },
                    }
                );
            }
            root["materials"] = materials;
        }
        File.WriteAllText(path, root.ToJsonString());
    }

    private static int AddAccessor(
        float[] values,
        JsonArray bufferViews,
        JsonArray accessors,
        List<byte> buffer,
        int stride = 3
    )
    {
        byte[] bytes = values.SelectMany(BitConverter.GetBytes).ToArray();
        int offset = buffer.Count;
        buffer.AddRange(bytes);
        var view = new JsonObject
        {
            ["buffer"] = 0,
            ["byteOffset"] = offset,
            ["byteLength"] = bytes.Length,
            ["target"] = 34962,
        };
        bufferViews.Add(view);
        int viewIndex = bufferViews.Count - 1;
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        if (stride == 3)
        {
            for (int i = 0; i < values.Length; i += 3)
            {
                var v = new Vector3(values[i], values[i + 1], values[i + 2]);
                min = Vector3.Min(min, v);
                max = Vector3.Max(max, v);
            }
        }
        var accessor = new JsonObject
        {
            ["bufferView"] = viewIndex,
            ["componentType"] = 5126,
            ["count"] = values.Length / stride,
            ["type"] = stride == 2 ? "VEC2" : "VEC3",
        };
        if (stride == 3)
        {
            accessor["min"] = new JsonArray(min.X, min.Y, min.Z);
            accessor["max"] = new JsonArray(max.X, max.Y, max.Z);
        }
        accessors.Add(accessor);
        return accessors.Count - 1;
    }

    private const string OldProjectJson = """
        {"IsEnabled":true,"Id":"dbc6553e-0ab8-4925-abf7-e8bf9f085f45","Name":"","Animations":{},"Expressions":{},"Source":"__SOURCE__","Children":[{"IsEnabled":true,"Id":"02053ae0-9fe9-4c1a-9513-0483a1698035","Name":"TipMesh","Animations":{},"Expressions":{},"Mesh":{"IsEnabled":true,"Id":"b56e46a3-b27f-49fc-bd88-6df370817b65","Name":"","Animations":{},"Expressions":{},"Vertices":["10,-20,-30; -0.059874468,-0.4743416,0.8783024; 0,0","14.435194,-23.674234,-31.68198; -0.059874468,-0.4743416,0.8783024; 0,0","13,-17.171574,-28.26795; -0.059874468,-0.4743416,0.8783024; 0,0"],"Indices":[2,1,0],"SourceChildId":"02053ae0-9fe9-4c1a-9513-0483a1698035","SourceMeshIndex":0,"$type":"[Beutl.Engine]Beutl.Graphics3D.Models:ModelMesh"},"Position":"0,0,0","Rotation":"0,0,0","Scale":"1,1,1","Material":{"IsEnabled":true,"Id":"92795381-fabd-4bff-abde-025693104f8e","Name":"","Animations":{},"Expressions":{},"Albedo":"#ff999999","AlbedoMap":null,"Metallic":0,"Roughness":0.5,"MetallicRoughnessMap":null,"AmbientOcclusion":1,"AOMap":null,"Emissive":"Black","EmissiveIntensity":1,"EmissiveMap":null,"NormalMap":null,"NormalMapStrength":1,"AlphaCutoff":0,"DoubleSided":false,"$type":"[Beutl.Engine]Beutl.Graphics3D.Materials:PBRMaterial"},"CastShadows":true,"ReceiveShadows":true,"$type":"[Beutl.Engine]Beutl.Graphics3D.Models:MeshObject3D"}],"Position":"0,0,0","Rotation":"0,0,0","Scale":"100,100,100","Material":null,"CastShadows":true,"ReceiveShadows":true,"$type":"[Beutl.Engine]Beutl.Graphics3D.Models:Model3D"}
        """;
}
