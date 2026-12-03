using System.ComponentModel.DataAnnotations;
using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Meshes;
using Beutl.Graphics3D.Models;
using Beutl.Language;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.Graphics3D;

/// <summary>
/// Extrudes the outline of 2D shapes and text into a solid with depth.
/// </summary>
/// <remarks>
/// <para>
/// It takes the drawables that come before it in the flow, or its own <see cref="Children"/>, lays them out as a 2D
/// scene the size of the 3D scene would, and extrudes the area they paint, fill and stroke, by <see cref="Depth"/>.
/// The area is taken before filter effects; clips, masks, images and video add nothing to it.
/// </para>
/// <para>
/// With the default camera the front face lies at z = 0 where the drawables are in 2D, and the solid extends away
/// from the viewer. <see cref="Object3D.Rotation"/> and <see cref="Object3D.Scale"/> act about the solid's center.
/// <see cref="Object3D.Material"/> covers the front and back faces, and <see cref="SideMaterial"/> the side walls.
/// </para>
/// </remarks>
[Display(Name = nameof(GraphicsStrings.Extrusion3D), ResourceType = typeof(GraphicsStrings))]
public sealed partial class Extrusion3D : Object3D, IFlowInputOperator
{
    public Extrusion3D()
    {
        ScanProperties<Extrusion3D>();
    }

    /// <summary>
    /// Gets how far the solid extends along Z.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Depth), ResourceType = typeof(GraphicsStrings))]
    [Range(0.001f, float.MaxValue), NumberStep(1, 0.1)]
    public IExpressionProperty<float> Depth { get; } = Property.CreateAnimatable(40f);

    /// <summary>
    /// Gets the material of the side walls. When it is null, the walls use <see cref="Object3D.Material"/>.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Extrusion3D_SideMaterial), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<Material3D?> SideMaterial { get; } = Property.CreateExpression<Material3D?>();

    [SuppressResourceClassGeneration]
    [Display(Name = nameof(GraphicsStrings.Children), ResourceType = typeof(GraphicsStrings))]
    public IListProperty<Drawable> Children { get; } = Property.CreateList<Drawable>();

    FlowInputKind IFlowInputOperator.RequiredInput => FlowInputKind.Drawable;

    bool IFlowInputOperator.HasNestedInput => Children.Count > 0;

    string IFlowInputOperator.MissingInputMessage => MessageStrings.FlowInputMissingDrawable;

    public partial class Resource
    {
        private readonly FlowChildren _children = new(keepsFlowInputs: false);

        // The faces and the walls of the solid at unit depth, in canvas coordinates. They belong to this resource
        // alone, so nothing reconciles them and a rebuild bumps their versions itself.
        private readonly ModelMesh.Resource _faces = new() { Vertices = [], Indices = [] };
        private readonly ModelMesh.Resource _walls = new() { Vertices = [], Indices = [] };

        private FontManager? _fonts;

        // Moves whenever reconciliation changes the children, so a layout can tell that the outline may differ.
        private int _childrenRevision;

        // What the last layout read. While it stays as it is, the drawables paint what they painted then.
        private (int Children, Size Canvas, long Fonts)? _laidOutFrom;

        // The paths the meshes were built from, or null before the first layout.
        private PaintedPaths? _builtFrom;

        private bool _hasOutline;
        private Vector2 _center;
        private Size _canvasSize;

        public List<Drawable.Resource> Children
        {
            get => _children.Items;
            set => _children.Items = value;
        }

        // The mesh is built at unit depth around the outline's center, so Depth only scales Z and never rebuilds it.
        internal override Matrix4x4 ContentMatrix
            => Matrix4x4.CreateTranslation(-_center.X, -_center.Y, 0) * Matrix4x4.CreateScale(1, 1, ClampedDepth);

        // Places the solid's center where the drawables sit on the canvas and half the depth behind z = 0, so the
        // front face lies at z = 0 and Rotation and Scale act about the center.
        internal override Vector3 ContentOffset
            => _hasOutline
                ? new Vector3(
                    _center.X - (_canvasSize.Width / 2),
                    _center.Y - (_canvasSize.Height / 2),
                    ClampedDepth / 2)
                : Vector3.Zero;

        private float ClampedDepth => Math.Max(Depth, 0.001f);

        internal override int PartCount => 2;

        internal override Mesh.Resource? GetPartMesh(int index)
        {
            if (!_hasOutline)
                return null;

            return index == 0 ? _faces : _walls;
        }

        internal override Material3D.Resource? GetPartMaterial(int index)
            => index == 0 ? Material : SideMaterial ?? Material;

        public override Mesh.Resource? GetMesh() => _hasOutline ? _faces : null;

        /// <summary>
        /// Lays the drawables out on a 2D canvas of <paramref name="canvasSize"/> and rebuilds the solid when the
        /// paths they paint have changed.
        /// </summary>
        internal override void UpdateLayout(Size canvasSize, float density)
        {
            // The children's versions miss a font revision that reshapes text before the text reconciles again.
            (int, Size, long) key = (_childrenRevision, canvasSize, _fonts?.Revision ?? 0);
            if (_laidOutFrom == key)
                return;

            // The key also moves when the drawables paint the paths they painted before, as with an animated fill
            // color or a canvas resized around drawables aligned to its top-left corner. Building is the slow part,
            // so the meshes stay until the paths themselves differ.
            PaintedPaths painted = Children.Count > 0 && canvasSize.Width > 0 && canvasSize.Height > 0
                ? PaintedArea.CollectPaths(Children, canvasSize)
                : new PaintedPaths();
            if (_builtFrom is { } built && painted.Matches(built))
            {
                painted.Dispose();
            }
            else
            {
                Build(painted);
                _builtFrom?.Dispose();
                _builtFrom = painted;
            }

            _canvasSize = canvasSize;
            _laidOutFrom = key;
        }

        private void Build(PaintedPaths painted)
        {
            using SKPath? area = painted.Unite();
            ExtrusionOutline? outline = area != null ? ExtrusionOutline.Create(area) : null;
            if (outline == null)
            {
                _hasOutline = false;
                _center = default;
                SetGeometry(_faces, ExtrusionMeshPart.Empty);
                SetGeometry(_walls, ExtrusionMeshPart.Empty);
                return;
            }

            Point center = outline.Bounds.Center;
            _hasOutline = true;
            _center = new Vector2(center.X, center.Y);
            SetGeometry(_faces, ExtrusionMeshBuilder.BuildFaces(outline));
            SetGeometry(_walls, ExtrusionMeshBuilder.BuildWalls(outline));
        }

        private static void SetGeometry(ModelMesh.Resource mesh, ExtrusionMeshPart part)
        {
            mesh.Vertices = ImmutableCollectionsMarshal.AsImmutableArray(part.Vertices);
            mesh.Indices = ImmutableCollectionsMarshal.AsImmutableArray(part.Indices);
            mesh.Version++;
        }

        partial void PreReconcile(Extrusion3D obj, CompositionContext context)
        {
            _fonts = context.Fonts;
            if (_children.Reconcile(context, obj.Children, obj))
            {
                _childrenRevision++;
                Version++;
            }
        }

        partial void PostDispose(bool disposing)
        {
            if (disposing)
            {
                _children.Dispose();
                _builtFrom?.Dispose();
                _faces.Dispose();
                _walls.Dispose();
            }
        }
    }
}
