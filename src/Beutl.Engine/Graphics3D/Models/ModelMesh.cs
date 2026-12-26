using System.Collections.Immutable;
using System.ComponentModel.DataAnnotations;
using Beutl.Engine;
using Beutl.Graphics3D.Meshes;
using Beutl.Language;
using Beutl.Serialization;

namespace Beutl.Graphics3D.Models;

/// <summary>
/// A mesh loaded from a 3D model file.
/// </summary>
[Display(Name = nameof(GraphicsStrings.ModelMesh), ResourceType = typeof(GraphicsStrings))]
public sealed partial class ModelMesh : Mesh
{
    internal Guid SourceChildId { get; set; }
    internal int SourceMeshIndex { get; set; } = -1;

    // The mesh by the names of its nodes, which stay when a file lists its meshes in another order.
    internal string? SourceNode { get; set; }

    // The vertices are in the space of the object. Otherwise the transforms of the file are baked into them, as in
    // projects saved before the nodes were imported.
    internal bool IsLocal { get; set; }

    public override void Serialize(ICoreSerializationContext context)
    {
        base.Serialize(context);
        if (SourceChildId != Guid.Empty)
        {
            context.SetValue(nameof(SourceChildId), SourceChildId);
            context.SetValue(nameof(SourceMeshIndex), SourceMeshIndex);
            if (SourceNode != null)
                context.SetValue(nameof(SourceNode), SourceNode);
        }
        if (IsLocal)
            context.SetValue(nameof(IsLocal), IsLocal);
    }

    public override void Deserialize(ICoreSerializationContext context)
    {
        base.Deserialize(context);
        SourceChildId = context.GetValue<Guid>(nameof(SourceChildId));
        SourceMeshIndex = context.GetValue<Optional<int>>(nameof(SourceMeshIndex)).GetValueOrDefault(-1);
        SourceNode = context.GetValue<string?>(nameof(SourceNode));
        IsLocal = context.GetValue<Optional<bool>>(nameof(IsLocal)).GetValueOrDefault(false);
    }

    public ModelMesh()
    {
        ScanProperties<ModelMesh>();
    }

    [Display(Name = nameof(GraphicsStrings.ModelMesh_Vertices), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<ImmutableArray<Vertex3D>> Vertices { get; } =
        Property.CreateExpression<ImmutableArray<Vertex3D>>([]);

    [Display(Name = nameof(GraphicsStrings.ModelMesh_Indices), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<ImmutableArray<uint>> Indices { get; } =
        Property.CreateExpression<ImmutableArray<uint>>([]);

    public partial class Resource
    {
        /// <inheritdoc />
        public override void ApplyTo(out Vertex3D[] vertices, out uint[] indices)
        {
            vertices = [.. Vertices];
            indices = [.. Indices];
        }
    }
}
