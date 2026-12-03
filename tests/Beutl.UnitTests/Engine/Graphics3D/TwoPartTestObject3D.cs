using Beutl.Engine;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Meshes;
using Beutl.Graphics3D.Textures;

namespace Beutl.UnitTests.Engine.Graphics3D;

/// <summary>
/// A 3D object of two parts, as an extruded shape draws its faces and its side walls: <see cref="FirstMesh"/>
/// with <see cref="Object3D.Material"/>, and <see cref="SecondMesh"/> with <see cref="SecondMaterial"/>, or with
/// Material when that is null. <see cref="FirstColorMap"/> is a color map the object supplies for its first part.
/// </summary>
internal sealed partial class TwoPartTestObject3D : Object3D
{
    public TwoPartTestObject3D()
    {
        ScanProperties<TwoPartTestObject3D>();
    }

    public IExpressionProperty<Mesh?> FirstMesh { get; } = Property.CreateExpression<Mesh?>();

    public IExpressionProperty<Mesh?> SecondMesh { get; } = Property.CreateExpression<Mesh?>();

    public IExpressionProperty<Material3D?> SecondMaterial { get; } = Property.CreateExpression<Material3D?>();

    public IExpressionProperty<TextureSource?> FirstColorMap { get; } = Property.CreateExpression<TextureSource?>();

    public partial class Resource
    {
        internal override int PartCount => 2;

        internal override Mesh.Resource? GetPartMesh(int index) => index == 0 ? FirstMesh : SecondMesh;

        internal override Material3D.Resource? GetPartMaterial(int index)
            => index == 0 ? Material : SecondMaterial ?? Material;

        internal override TextureSource.Resource? GetPartColorMap(int index) => index == 0 ? FirstColorMap : null;

        public override Mesh.Resource? GetMesh() => FirstMesh;
    }
}
