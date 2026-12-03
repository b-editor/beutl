using System.ComponentModel.DataAnnotations;
using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Meshes;
using Beutl.Graphics3D.Models;
using Beutl.Graphics3D.Textures;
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
/// With <see cref="ShowPaintOnFaces"/> the faces show the drawables as 2D draws them, in place of the material's
/// color map.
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
    /// Gets whether the front and back faces show the drawables as 2D draws them.
    /// </summary>
    /// <remarks>
    /// The drawables' own rendering, fills, gradients and strokes, takes the place of the color map of
    /// <see cref="Object3D.Material"/> on both faces, and the material's color multiplies it. The side walls are
    /// unchanged. The paint's opacity is not carried: the solid stays opaque, and the paint shows at full strength
    /// wherever it covers a face.
    /// </remarks>
    [Display(Name = nameof(GraphicsStrings.Extrusion3D_ShowPaintOnFaces), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> ShowPaintOnFaces { get; } = Property.CreateAnimatable(false);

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

        // What 2D draws of the drawables over _paintBounds of the canvas, which the faces show as their color map.
        private readonly DrawableContentTexture _paint = new();

        private FontManager? _fonts;

        // Moves whenever reconciliation changes the children, so a layout can tell that the outline may differ.
        private int _childrenRevision;

        // What the last layout read. While it stays as it is, the drawables paint what they painted then.
        private (int Children, Size Canvas, long Fonts, bool ShowsPaint)? _laidOutFrom;

        // The paths the meshes were built from, or null before the first layout.
        private PaintedPaths? _builtFrom;

        // Whether the faces were built to show the paint: their texture coordinates differ.
        private bool _builtForPaint;

        private bool _hasOutline;
        private Vector2 _center;
        private Rect _paintBounds;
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

        // The faces show the paint once they are built for it. The walls never do.
        internal override TextureSource.Resource? GetPartColorMap(int index)
            => index == 0 && _hasOutline && _builtForPaint ? _paint : null;

        public override Mesh.Resource? GetMesh() => _hasOutline ? _faces : null;

        /// <summary>
        /// Lays the drawables out on a 2D canvas of <paramref name="canvasSize"/> and rebuilds the solid when the
        /// paths they paint have changed, or when the faces start or stop showing the paint.
        /// </summary>
        internal override void UpdateLayout(Size canvasSize, float density)
        {
            // The paint is recorded after every layout, also one that returns here, and draws these as they are then.
            _paint.Drawables = Children;

            // The children's versions miss a font revision that reshapes text before the text reconciles again.
            (int, Size, long, bool) key = (_childrenRevision, canvasSize, _fonts?.Revision ?? 0, ShowPaintOnFaces);
            if (_laidOutFrom == key)
                return;

            // The key also moves when the drawables paint the paths they painted before, as with an animated fill
            // color or a canvas resized around drawables aligned to its top-left corner. Building is the slow part,
            // so the meshes stay until the paths themselves differ.
            PaintedPaths painted = Children.Count > 0 && canvasSize.Width > 0 && canvasSize.Height > 0
                ? PaintedArea.CollectPaths(Children, canvasSize)
                : new PaintedPaths();
            if (_builtFrom is { } built && _builtForPaint == ShowPaintOnFaces && painted.Matches(built))
            {
                painted.Dispose();
            }
            else
            {
                Build(painted, ShowPaintOnFaces);
                _builtFrom?.Dispose();
                _builtFrom = painted;
                _builtForPaint = ShowPaintOnFaces;
            }

            _canvasSize = canvasSize;
            // The canvas can change around paths that stay, so the paint follows it apart from the meshes.
            _paint.SetLayout(canvasSize, _paintBounds);
            _laidOutFrom = key;
        }

        private void Build(PaintedPaths painted, bool forPaint)
        {
            using SKPath? area = painted.Unite();
            ExtrusionOutline? outline = area != null ? ExtrusionOutline.Create(area) : null;
            if (outline == null)
            {
                _hasOutline = false;
                _center = default;
                _paintBounds = default;
                SetGeometry(_faces, ExtrusionMeshPart.Empty);
                SetGeometry(_walls, ExtrusionMeshPart.Empty);
                return;
            }

            Point center = outline.Bounds.Center;
            _hasOutline = true;
            _center = new Vector2(center.X, center.Y);
            _paintBounds = ToPaintGrid(outline.Bounds);
            SetGeometry(_faces, ExtrusionMeshBuilder.BuildFaces(outline, forPaint ? _paintBounds : null));
            SetGeometry(_walls, ExtrusionMeshBuilder.BuildWalls(outline));
        }

        // The bounds grown outward to multiples of four canvas units. A texture over them has, at density 1 and at
        // the preview's half and quarter, a texel for each pixel of a 2D render, so an unmoved solid shows the paint
        // as sharply as 2D does; whole units alone would leave it half a pixel off at half density. They follow the
        // outline alone, never the density or a filter effect, as the texture coordinates built into the faces must.
        private static Rect ToPaintGrid(Rect bounds)
        {
            const float Step = 4;
            float left = MathF.Floor(bounds.Left / Step) * Step;
            float top = MathF.Floor(bounds.Top / Step) * Step;
            float right = MathF.Ceiling(bounds.Right / Step) * Step;
            float bottom = MathF.Ceiling(bounds.Bottom / Step) * Step;
            return new Rect(left, top, right - left, bottom - top);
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
                _paint.Dispose();
                _faces.Dispose();
                _walls.Dispose();
            }
        }
    }
}
