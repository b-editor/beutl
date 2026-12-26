using System.Runtime.InteropServices;
using Beutl.Graphics.Backend;
using Beutl.Graphics3D.Meshes;

namespace Beutl.Graphics3D.Nodes;

internal static class MeshBufferUploadHelper
{
    public static void Ensure(IGraphicsContext context, Mesh.Resource meshResource)
    {
        // Ensure cached geometry and BuffersDirty reflect any mesh version bumps
        // even when nothing read vertices, indices, or bounds before drawing.
        _ = meshResource.VertexCount;
        if (!meshResource.BuffersDirty)
            return;

        var vertices = meshResource.GetVertices();
        var indices = meshResource.GetIndices();

        if (vertices.Length == 0 || indices.Length == 0)
        {
            // Leaving the previous topology's buffers in place would let a later draw bind them for a mesh
            // that no longer has them.
            meshResource.ReleaseUploadedBuffers();
            meshResource.BuffersDirty = false;
            return;
        }

        ulong vertexSize = (ulong)(vertices.Length * Marshal.SizeOf<Vertex3D>());
        ulong indexSize = (ulong)(indices.Length * sizeof(uint));

        meshResource.VertexBuffer?.Dispose();
        meshResource.IndexBuffer?.Dispose();

        var vertexBuffer = context.CreateBuffer(
            vertexSize,
            BufferUsage.VertexBuffer | BufferUsage.TransferDestination,
            MemoryProperty.DeviceLocal
        );

        var indexBuffer = context.CreateBuffer(
            indexSize,
            BufferUsage.IndexBuffer | BufferUsage.TransferDestination,
            MemoryProperty.DeviceLocal
        );

        using var vertexStaging = context.CreateBuffer(
            vertexSize,
            BufferUsage.TransferSource,
            MemoryProperty.HostVisible | MemoryProperty.HostCoherent
        );

        using var indexStaging = context.CreateBuffer(
            indexSize,
            BufferUsage.TransferSource,
            MemoryProperty.HostVisible | MemoryProperty.HostCoherent
        );

        vertexStaging.Upload(vertices);
        indexStaging.Upload(indices);

        context.CopyBuffer(vertexStaging, vertexBuffer, vertexSize);
        context.CopyBuffer(indexStaging, indexBuffer, indexSize);

        meshResource.VertexBuffer = vertexBuffer;
        meshResource.IndexBuffer = indexBuffer;
        meshResource.UploadedIndexCount = indices.Length;
        meshResource.BuffersDirty = false;
    }
}
