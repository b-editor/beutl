using Beutl.Composition;
using Beutl.Graphics.Backend;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Meshes;
using Beutl.Graphics3D.Models;
using Beutl.Graphics3D.Nodes;
using Moq;

namespace Beutl.UnitTests.Engine.Graphics3D;

[TestFixture]
public sealed class DetachedMeshResourceTests
{
    [Test]
    public void ADetachedCube_GeneratesTheSameMeshAsItsAttachedCounterpart()
    {
        using var detached = new CubeMesh.Resource
        {
            Width = 2,
            Height = 3,
            Depth = 4,
        };
        using Mesh.Resource attached = new CubeMesh
        {
            Width = { Value = 2 },
            Height = { Value = 3 },
            Depth = { Value = 4 },
        }.ToResource(CompositionContext.Default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(detached.GetVertices().ToArray(), Is.EqualTo(attached.GetVertices().ToArray()).AsCollection);
            Assert.That(detached.GetIndices().ToArray(), Is.EqualTo(attached.GetIndices().ToArray()).AsCollection);
            Assert.That(detached.GetBoundingBox().Min, Is.EqualTo(attached.GetBoundingBox().Min));
            Assert.That(detached.GetBoundingBox().Max, Is.EqualTo(attached.GetBoundingBox().Max));
        }
    }

    private static IEnumerable<TestCaseData> RoundMeshes()
    {
        yield return new TestCaseData(
            (Func<Mesh.Resource>)(
                () =>
                    new CylinderMesh.Resource
                    {
                        Radius = 2,
                        Height = 3,
                        Segments = 5,
                        Capped = false,
                    }
            ),
            (Func<Mesh>)(
                () =>
                    new CylinderMesh
                    {
                        Radius = { Value = 2 },
                        Height = { Value = 3 },
                        Segments = { Value = 5 },
                        Capped = { Value = false },
                    }
            )
        ).SetArgDisplayNames(nameof(CylinderMesh));
        yield return new TestCaseData(
            (Func<Mesh.Resource>)(
                () =>
                    new ConeMesh.Resource
                    {
                        Radius = 2,
                        Height = 3,
                        Segments = 5,
                        Capped = false,
                    }
            ),
            (Func<Mesh>)(
                () =>
                    new ConeMesh
                    {
                        Radius = { Value = 2 },
                        Height = { Value = 3 },
                        Segments = { Value = 5 },
                        Capped = { Value = false },
                    }
            )
        ).SetArgDisplayNames(nameof(ConeMesh));
        yield return new TestCaseData(
            (Func<Mesh.Resource>)(
                () =>
                    new TorusMesh.Resource
                    {
                        Radius = 3,
                        TubeRadius = 1,
                        Segments = 5,
                        TubeSegments = 4,
                    }
            ),
            (Func<Mesh>)(
                () =>
                    new TorusMesh
                    {
                        Radius = { Value = 3 },
                        TubeRadius = { Value = 1 },
                        Segments = { Value = 5 },
                        TubeSegments = { Value = 4 },
                    }
            )
        ).SetArgDisplayNames(nameof(TorusMesh));
        yield return new TestCaseData(
            (Func<Mesh.Resource>)(
                () =>
                    new CapsuleMesh.Resource
                    {
                        Radius = 1,
                        Height = 5,
                        Segments = 5,
                        Rings = 3,
                    }
            ),
            (Func<Mesh>)(
                () =>
                    new CapsuleMesh
                    {
                        Radius = { Value = 1 },
                        Height = { Value = 5 },
                        Segments = { Value = 5 },
                        Rings = { Value = 3 },
                    }
            )
        ).SetArgDisplayNames(nameof(CapsuleMesh));
    }

    [TestCaseSource(nameof(RoundMeshes))]
    public void ADetachedRoundMesh_GeneratesTheSameMeshAsItsAttachedCounterpart(
        Func<Mesh.Resource> createDetached,
        Func<Mesh> createAttached
    )
    {
        using Mesh.Resource detached = createDetached();
        using var attached = (Mesh.Resource)createAttached().ToResource(CompositionContext.Default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(detached.GetVertices().ToArray(), Is.EqualTo(attached.GetVertices().ToArray()).AsCollection);
            Assert.That(detached.GetIndices().ToArray(), Is.EqualTo(attached.GetIndices().ToArray()).AsCollection);
            Assert.That(detached.GetBoundingBox().Min, Is.EqualTo(attached.GetBoundingBox().Min));
            Assert.That(detached.GetBoundingBox().Max, Is.EqualTo(attached.GetBoundingBox().Max));
        }
    }

    [Test]
    public void AnUploadRecordsWhatItPutOnTheDevice_AndAnEmptyMeshKeepsNothing()
    {
        using var cube = new CubeMesh.Resource
        {
            Width = 1,
            Height = 1,
            Depth = 1,
        };
        IGraphicsContext context = CreateBufferingContext();

        using var populated = new ModelMesh.Resource
        {
            Vertices = [.. cube.GetVertices()],
            Indices = [.. cube.GetIndices()],
        };
        MeshBufferUploadHelper.Ensure(context, populated);

        // The state a resource is left in when its topology drops to nothing after an upload.
        using var emptied = new ModelMesh.Resource { Vertices = [], Indices = [] };
        emptied.VertexBuffer = new StubBuffer(1);
        emptied.IndexBuffer = new StubBuffer(1);
        emptied.UploadedIndexCount = cube.IndexCount;
        emptied.BuffersDirty = true;

        MeshBufferUploadHelper.Ensure(context, emptied);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(populated.UploadedIndexCount, Is.EqualTo(cube.IndexCount));
            Assert.That(emptied.UploadedIndexCount, Is.Zero);
            Assert.That(emptied.VertexBuffer, Is.Null);
            Assert.That(emptied.IndexBuffer, Is.Null);
            Assert.That(emptied.BuffersDirty, Is.False, "An emptied mesh has nothing left to upload.");
        }
    }

    private static IGraphicsContext CreateBufferingContext()
    {
        var context = new Mock<IGraphicsContext>();
        context
            .Setup(x => x.CreateBuffer(It.IsAny<ulong>(), It.IsAny<BufferUsage>(), It.IsAny<MemoryProperty>()))
            .Returns((ulong size, BufferUsage _, MemoryProperty _) => new StubBuffer(size));
        return context.Object;
    }

    [Test]
    public void EveryDetachedBuiltInMesh_ReportsItsCounts()
    {
        using var cube = new CubeMesh.Resource
        {
            Width = 1,
            Height = 1,
            Depth = 1,
        };
        using var plane = new PlaneMesh.Resource
        {
            Width = 2,
            Height = 2,
            WidthSegments = 2,
            HeightSegments = 3,
        };
        using var sphere = new SphereMesh.Resource
        {
            Radius = 1,
            Segments = 8,
            Rings = 4,
        };
        using var cylinder = new CylinderMesh.Resource
        {
            Radius = 1,
            Height = 1,
            Segments = 8,
            Capped = true,
        };
        using var cone = new ConeMesh.Resource
        {
            Radius = 1,
            Height = 1,
            Segments = 8,
            Capped = true,
        };
        using var torus = new TorusMesh.Resource
        {
            Radius = 2,
            TubeRadius = 0.5f,
            Segments = 8,
            TubeSegments = 4,
        };
        using var capsule = new CapsuleMesh.Resource
        {
            Radius = 1,
            Height = 4,
            Segments = 8,
            Rings = 2,
        };
        using var model = new ModelMesh.Resource
        {
            Vertices =
            [
                .. new CubeMesh.Resource
                {
                    Width = 1,
                    Height = 1,
                    Depth = 1,
                }.GetVertices(),
            ],
            Indices =
            [
                .. new CubeMesh.Resource
                {
                    Width = 1,
                    Height = 1,
                    Depth = 1,
                }.GetIndices(),
            ],
        };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cube.VertexCount, Is.EqualTo(24));
            Assert.That(plane.VertexCount, Is.EqualTo(12));
            // 8 vertices at each pole and three rows of 9 between them.
            Assert.That(sphere.VertexCount, Is.EqualTo(43));
            // The side's two rows of 9, and a center and 8 rim vertices for each cap.
            Assert.That(cylinder.VertexCount, Is.EqualTo(36));
            // 8 apex vertices, the base row of 9, and the cap's center and 8 rim vertices.
            Assert.That(cone.VertexCount, Is.EqualTo(26));
            Assert.That(torus.VertexCount, Is.EqualTo(45));
            // Each end: 8 pole vertices and two rows of 9.
            Assert.That(capsule.VertexCount, Is.EqualTo(52));
            Assert.That(model.VertexCount, Is.EqualTo(24));
            Assert.That(model.IndexCount, Is.EqualTo(cube.IndexCount));
        }
    }

    [Test]
    public void RegeneratingAMesh_MarksItsGpuBuffersDirtyAgain()
    {
        using var mesh = new CubeMesh.Resource
        {
            Width = 1,
            Height = 1,
            Depth = 1,
        };
        _ = mesh.GetVertices();
        mesh.BuffersDirty = false;

        mesh.Width = 4;
        mesh.Version++;
        ReadOnlySpan<Vertex3D> regenerated = mesh.GetVertices();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(mesh.GetBoundingBox().Max.X, Is.EqualTo(2));
            Assert.That(regenerated.Length, Is.EqualTo(24));
            Assert.That(mesh.BuffersDirty, Is.True);
        }
    }

    [Test]
    public void AMeshServedFromItsCache_LeavesTheGpuBufferFlagAlone()
    {
        using var mesh = new CubeMesh.Resource
        {
            Width = 1,
            Height = 1,
            Depth = 1,
        };
        _ = mesh.GetVertices();
        mesh.BuffersDirty = false;

        _ = mesh.GetVertices();

        Assert.That(mesh.BuffersDirty, Is.False);
    }

    [Test]
    public void Ensure_UploadsNewBuffers_WhenMeshVersionChangesWithoutPriorVertexRead()
    {
        using var mesh = new CubeMesh.Resource
        {
            Width = 1,
            Height = 1,
            Depth = 1,
        };
        IGraphicsContext context = CreateBufferingContext();

        MeshBufferUploadHelper.Ensure(context, mesh);
        IBuffer? initialVertexBuffer = mesh.VertexBuffer;
        Assert.That(mesh.BuffersDirty, Is.False);

        mesh.Width = 300;
        mesh.Version++;

        MeshBufferUploadHelper.Ensure(context, mesh);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(mesh.BuffersDirty, Is.False);
            Assert.That(mesh.VertexBuffer, Is.Not.Null);
            Assert.That(mesh.VertexBuffer, Is.Not.SameAs(initialVertexBuffer));
        }
    }
}
