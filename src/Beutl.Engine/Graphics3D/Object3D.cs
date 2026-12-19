using System.ComponentModel.DataAnnotations;
using System.Numerics;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Meshes;
using Beutl.Graphics3D.Textures;
using Beutl.Language;
using Beutl.Utilities;

namespace Beutl.Graphics3D;

/// <summary>
/// Base class for all 3D objects in a scene.
/// </summary>
public abstract partial class Object3D : EngineObject
{
    public Object3D()
    {
        ScanProperties<Object3D>();
        Material.Value = new PBRMaterial();
    }

    public override CompositionTarget GetCompositionTarget() => CompositionTarget.Graphics;

    internal static Matrix4x4 ComposeWorldMatrix(
        Matrix4x4 contentMatrix, Vector3 contentOffset, Vector3 position, Vector3 rotation, Vector3 scale)
    {
        var scaleMatrix = Matrix4x4.CreateScale(scale);
        var rotationMatrix = Matrix4x4.CreateFromYawPitchRoll(
            MathUtilities.Deg2Rad(rotation.Y),
            MathUtilities.Deg2Rad(rotation.X),
            MathUtilities.Deg2Rad(rotation.Z));
        var translationMatrix = Matrix4x4.CreateTranslation(position + contentOffset);
        return contentMatrix * scaleMatrix * rotationMatrix * translationMatrix;
    }

    /// <summary>
    /// Gets the position of the object in world space.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Position), ResourceType = typeof(GraphicsStrings))]
    [NumberStep(1, 0.1)]
    public IExpressionProperty<Vector3> Position { get; } = Property.CreateAnimatable(Vector3.Zero);

    /// <summary>
    /// Gets the rotation of the object as Euler angles in degrees (X=Pitch, Y=Yaw, Z=Roll).
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Rotation), ResourceType = typeof(GraphicsStrings))]
    [Unit(PropertyUnit.Degrees)]
    public IExpressionProperty<Vector3> Rotation { get; } = Property.CreateAnimatable(Vector3.Zero);

    /// <summary>
    /// Gets the scale of the object.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Scale), ResourceType = typeof(GraphicsStrings))]
    [NumberStep(0.1, 0.01)]
    [Unit(PropertyUnit.Ratio)]
    public IExpressionProperty<Vector3> Scale { get; } = Property.CreateAnimatable(Vector3.One);

    /// <summary>
    /// Gets the material applied to this object.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Object3D_Material), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<Material3D?> Material { get; } = Property.CreateExpression<Material3D?>();

    /// <summary>
    /// Gets whether this object casts shadows.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Object3D_CastShadows), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> CastShadows { get; } = Property.CreateAnimatable(true);

    /// <summary>
    /// Gets whether this object receives shadows.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Object3D_ReceiveShadows), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> ReceiveShadows { get; } = Property.CreateAnimatable(true);

    public abstract partial class Resource
    {
        /// <summary>
        /// Gets the world transformation matrix for this object.
        /// </summary>
        public Matrix4x4 GetWorldMatrix()
        {
            return ComposeWorldMatrix(ContentMatrix, ContentOffset, Position, Rotation, Scale);
        }

        /// <summary>Shapes the object's own geometry before <see cref="Scale"/> and <see cref="Rotation"/> apply.</summary>
        internal virtual Matrix4x4 ContentMatrix => Matrix4x4.Identity;

        /// <summary>
        /// Moves the object from its <see cref="Position"/> after rotation, so <see cref="Rotation"/> and
        /// <see cref="Scale"/> keep acting about the content rather than the origin.
        /// </summary>
        internal virtual Vector3 ContentOffset => Vector3.Zero;

        /// <summary>
        /// Whether a hit at <paramref name="localPoint"/> on the object's mesh lands on something it shows.
        /// </summary>
        internal virtual bool HitTestContent(Vector3 localPoint) => true;

        /// <summary>
        /// Lays out the 2D content the object is built from on a 2D canvas of <paramref name="canvasSize"/>, as a 2D
        /// scene of that size would.
        /// </summary>
        /// <param name="canvasSize">The logical size of the 3D scene, which is the size of the 2D canvas.</param>
        /// <param name="density">The density the scene is rendered at.</param>
        /// <remarks>The scene calls this for every enabled object before it renders or hit tests them.</remarks>
        internal virtual void UpdateLayout(Size canvasSize, float density)
        {
        }

        /// <summary>
        /// How many parts the object draws, each a mesh with its own material. Most objects are one part:
        /// <see cref="GetMesh"/> drawn with <see cref="Material"/>.
        /// </summary>
        /// <remarks>Parts are drawn in index order, so of two at the same depth the earlier is drawn first.</remarks>
        internal virtual int PartCount => 1;

        /// <summary>The mesh of part <paramref name="index"/>, or null when the part draws nothing.</summary>
        internal virtual Mesh.Resource? GetPartMesh(int index) => GetMesh();

        /// <summary>
        /// The material of part <paramref name="index"/>. A part without one is drawn with the renderer's default
        /// opaque material.
        /// </summary>
        internal virtual Material3D.Resource? GetPartMaterial(int index) => Material;

        /// <summary>
        /// A color map the object supplies for part <paramref name="index"/>, shown in place of the color map of the
        /// part's material. Its alpha is coverage, not opacity: its color shows at full strength wherever it has
        /// any, and the material's own color where it has none.
        /// </summary>
        /// <remarks>
        /// The map belongs to the part, not to the material, so parts that share a material can differ in it. Only
        /// the built-in materials show it.
        /// </remarks>
        internal virtual TextureSource.Resource? GetPartColorMap(int index) => null;

        /// <summary>
        /// Whether the color map of part <paramref name="index"/> is always read where the part covers the pixel, and
        /// not at the pixel's center, which can lie beside the part.
        /// </summary>
        /// <remarks>
        /// That suits a part that follows a line of the map, such as a wall: beside the part it would show what the map
        /// holds off the line. A part that shows an area of the map is read at the center, so each texel stays in its
        /// place.
        /// </remarks>
        internal virtual bool ReadsPartColorMapWhereCovered(int index) => false;

        /// <summary>
        /// What cuts holes in part <paramref name="index"/>. A part that supplies its color map takes none from its
        /// material, whose own map is not shown there.
        /// </summary>
        internal AlphaCutout? GetPartCutout(int index)
            => GetPartColorMap(index) is null ? GetPartMaterial(index)?.Cutout : null;

        /// <summary>
        /// Whether the object casts shadows and part <paramref name="index"/> draws something that could cast them.
        /// </summary>
        internal bool PartCastsVisibleShadow(int index) => CastShadows && GetPartMaterial(index)?.IsInvisible != true;

        /// <summary>
        /// Gets the mesh resource for this object.
        /// </summary>
        /// <returns>The mesh resource, or null if not available.</returns>
        /// <remarks>
        /// The renderer reads meshes through <see cref="GetPartMesh"/>, whose one default part is this mesh.
        /// </remarks>
        public abstract Mesh.Resource? GetMesh();

        /// <summary>
        /// Gets the child resources of this object.
        /// </summary>
        /// <returns>The child resources, or an empty list if this object has no children.</returns>
        public virtual IReadOnlyList<Resource> GetChildResources() => [];
    }
}
