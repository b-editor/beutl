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
/// Extrudes the outline of 2D shapes, text and, traced from their pixels, other drawables into a solid with depth.
/// </summary>
/// <remarks>
/// <para>
/// It takes the drawables that come before it in the flow, or its own <see cref="Children"/>, lays them out as a 2D
/// scene the size of the 3D scene would, and extrudes the area they paint, fill and stroke, by <see cref="Depth"/>.
/// By default the area is taken before filter effects, and clips, masks, images and video add nothing to it. With
/// <see cref="OutlineSource"/> set to <see cref="ExtrusionOutlineSource.Pixels"/> it is traced from what they draw.
/// </para>
/// <para>
/// With the default camera the front face lies at z = 0 where the drawables are in 2D, and the solid extends away
/// from the viewer. <see cref="Object3D.Rotation"/> and <see cref="Object3D.Scale"/> act about the solid's center.
/// <see cref="Object3D.Material"/> covers the front and back faces, and <see cref="SideMaterial"/> the side walls.
/// With <see cref="ShowPaintOnFaces"/> the faces show the drawables as 2D draws them, in place of the material's
/// color map, and with <see cref="ShowPaintOnSides"/> the side walls show the colors 2D draws along the outline.
/// </para>
/// <para>
/// <see cref="BevelSize"/> and <see cref="BevelDepth"/> bevel the edges of both faces, with a flat chamfer or, by
/// <see cref="BevelProfile"/>, a rounded one. The bevel is cut inward: the silhouette and the solid's placement
/// stay as they are without one, and the flat part of each face shrinks. The bevel belongs to the faces, so it
/// shows what they show.
/// </para>
/// </remarks>
[Display(Name = nameof(GraphicsStrings.Extrusion3D), ResourceType = typeof(GraphicsStrings))]
public sealed partial class Extrusion3D : Object3D, IFlowInputOperator, INestedInputs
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
    /// Gets what the outline the solid is extruded from is taken from.
    /// </summary>
    /// <remarks>
    /// <see cref="ExtrusionOutlineSource.Shapes"/>, the default, takes the outlines of the shapes and text as exact
    /// curves, before filter effects; images, video, masks and clips add nothing.
    /// <see cref="ExtrusionOutlineSource.Pixels"/> traces the opaque part of a 2D render of the drawables at one pixel
    /// per canvas unit, so filter effects, masks, images and video shape the solid too, and its sides follow the edges
    /// of the pixels, also past the canvas's edges. A render longer than 8192 pixels or larger than 4096 by 4096 is
    /// traced scaled down to fit, and specks smaller than four units by four are left out. The render is read back from
    /// the GPU whenever the drawables change, which is slow for video and animated effects.
    /// </remarks>
    [Display(Name = nameof(GraphicsStrings.Extrusion3D_OutlineSource), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<ExtrusionOutlineSource> OutlineSource { get; } =
        Property.CreateExpression(ExtrusionOutlineSource.Shapes);

    /// <summary>
    /// Gets how far the bevel of the front and back edges reaches inward from the outline, in canvas units.
    /// </summary>
    /// <remarks>
    /// Zero, the default, gives no bevel, and so does a size below a twentieth of a unit. Where the shape is
    /// narrower than twice the size, the bevels of its two sides meet in a ridge halfway across, below the face,
    /// and slope as steeply as everywhere else, so that part has no flat face left. Changing the size builds the
    /// faces again, which is slow for long text when it is animated.
    /// </remarks>
    [Display(Name = nameof(GraphicsStrings.Extrusion3D_BevelSize), ResourceType = typeof(GraphicsStrings))]
    [Range(0f, float.MaxValue), NumberStep(1, 0.1)]
    public IExpressionProperty<float> BevelSize { get; } = Property.CreateAnimatable(0f);

    /// <summary>
    /// Gets how far the bevel of the front and back edges reaches along Z, in canvas units.
    /// </summary>
    /// <remarks>
    /// It takes effect once <see cref="BevelSize"/> is above zero, and zero gives no bevel. Each bevel is at most
    /// half of <see cref="Depth"/> deep, where the front and the back bevel meet and no side wall is left.
    /// </remarks>
    [Display(Name = nameof(GraphicsStrings.Extrusion3D_BevelDepth), ResourceType = typeof(GraphicsStrings))]
    [Range(0f, float.MaxValue), NumberStep(1, 0.1)]
    public IExpressionProperty<float> BevelDepth { get; } = Property.CreateAnimatable(4f);

    /// <summary>
    /// Gets the shape of the bevel across its width.
    /// </summary>
    /// <remarks>
    /// <see cref="ExtrusionBevelProfile.Chamfer"/>, the default, is a flat slope.
    /// <see cref="ExtrusionBevelProfile.Round"/> is a quarter of an ellipse whose radii are <see cref="BevelSize"/>
    /// and <see cref="BevelDepth"/>: it leaves the side wall along the wall and arrives on the face along the
    /// face. It is built from a fixed number of flat steps and shaded as the curve, and has several times the
    /// chamfer's triangles.
    /// </remarks>
    [Display(Name = nameof(GraphicsStrings.Extrusion3D_BevelProfile), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<ExtrusionBevelProfile> BevelProfile { get; } =
        Property.CreateExpression(ExtrusionBevelProfile.Chamfer);

    /// <summary>
    /// Gets whether the front and back faces show the drawables as 2D draws them.
    /// </summary>
    /// <remarks>
    /// The drawables' own rendering, fills, gradients and strokes, takes the place of the color map of
    /// <see cref="Object3D.Material"/> on both faces, and the material's color multiplies it. The side walls have
    /// an option of their own, <see cref="ShowPaintOnSides"/>. The paint's opacity is not carried: the solid stays
    /// opaque, and the paint shows at full strength wherever it covers a face.
    /// </remarks>
    [Display(Name = nameof(GraphicsStrings.Extrusion3D_ShowPaintOnFaces), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> ShowPaintOnFaces { get; } = Property.CreateAnimatable(false);

    /// <summary>
    /// Gets whether the side walls show the colors 2D draws along the outline.
    /// </summary>
    /// <remarks>
    /// The color the drawables have at each point of the outline, a stroke's where there is one and the fill's
    /// otherwise, runs straight along the depth. As on the faces, it takes the place of the color map of the walls'
    /// material, the material's color multiplies it, and its opacity is not carried. The other maps of that
    /// material do not vary along the depth while this is on. A bevel belongs to the faces and follows
    /// <see cref="ShowPaintOnFaces"/>.
    /// </remarks>
    [Display(Name = nameof(GraphicsStrings.Extrusion3D_ShowPaintOnSides), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> ShowPaintOnSides { get; } = Property.CreateAnimatable(false);

    /// <summary>
    /// Gets the material of the side walls. When it is null, the walls use <see cref="Object3D.Material"/>.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Extrusion3D_SideMaterial), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<Material3D?> SideMaterial { get; } = Property.CreateExpression<Material3D?>();

    [SuppressResourceClassGeneration]
    [Display(Name = nameof(GraphicsStrings.Children), ResourceType = typeof(GraphicsStrings))]
    public IListProperty<Drawable> Children { get; } = Property.CreateList<Drawable>();

    IEnumerable<EngineObject> INestedInputs.NestedInputs => Children;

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

        // What 2D draws of the drawables over _paintBounds of the canvas, which the faces and the walls show as their
        // color map.
        private readonly DrawableContentTexture _paint = new();

        private FontManager? _fonts;

        // Moves whenever reconciliation changes the children, so a layout can tell that the outline may differ.
        private int _childrenRevision;

        // What the last layout read. While it stays as it is, the drawables paint what they painted then and the
        // solid is bevelled as it was.
        private (
            (int Children, Size Canvas, long Fonts, ExtrusionOutlineSource Source) Collect,
            PaintedParts Painted,
            Bevel Bevel
        )? _laidOutFrom;

        // What the paths in _builtFrom were collected from. The drawables paint the same paths while it stays as it is,
        // so a change to the bevel or to which parts show the paint does not collect them again, which for traced pixels
        // means rendering and reading the drawables back.
        private (int Children, Size Canvas, long Fonts, ExtrusionOutlineSource Source)? _collectedFrom;

        // The paths the outline was built from, or null before the first layout.
        private PaintedPaths? _builtFrom;

        // The outline of _builtFrom, or null when the paths fill nothing.
        private ExtrusionOutline? _outline;

        // The bevel's outlines on _outline for the size in _bevelOutlinesSize, which is null while none were asked
        // for. They are null as well when they could not be built, and the solid is then built without a bevel.
        private ExtrusionBevel? _bevelOutlines;
        private float? _bevelOutlinesSize;

        // What the meshes were built from. They are built from kept outlines, so this is the fast part.
        private (
            ExtrusionOutline? Outline,
            ExtrusionBevel? Bevel,
            float BevelDepth,
            ExtrusionBevelProfile Profile,
            PaintedParts Painted
        )? _meshesBuiltFrom;

        // The parts whose meshes were built to show the paint: their texture coordinates differ.
        private PaintedParts _builtForPaint;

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
        internal override Matrix4x4 ContentMatrix =>
            Matrix4x4.CreateTranslation(-_center.X, -_center.Y, 0) * Matrix4x4.CreateScale(1, 1, ClampedDepth);

        // Places the solid's center where the drawables sit on the canvas and half the depth behind z = 0, so the
        // front face lies at z = 0 and Rotation and Scale act about the center.
        internal override Vector3 ContentOffset =>
            _hasOutline
                ? new Vector3(
                    _center.X - (_canvasSize.Width / 2),
                    _center.Y - (_canvasSize.Height / 2),
                    ClampedDepth / 2
                )
                : Vector3.Zero;

        private float ClampedDepth => Math.Max(Depth, 0.001f);

        internal override int PartCount => 2;

        internal override Mesh.Resource? GetPartMesh(int index)
        {
            if (!_hasOutline)
                return null;

            return index == 0 ? _faces : _walls;
        }

        internal override Material3D.Resource? GetPartMaterial(int index) =>
            index == 0 ? Material : SideMaterial ?? Material;

        // A part shows the paint once it is built for it.
        internal override TextureSource.Resource? GetPartColorMap(int index) =>
            _hasOutline && (index == 0 ? _builtForPaint.Faces : _builtForPaint.Walls) ? _paint : null;

        // The walls follow the paint's outline, which has other colors, or none, on either side of it.
        internal override bool ReadsPartColorMapWhereCovered(int index) => index == 1;

        public override Mesh.Resource? GetMesh() => _hasOutline ? _faces : null;

        // The outline the solid is built from, and the outlines of its bevel, as they are kept between layouts.
        internal ExtrusionOutline? Outline => _outline;

        internal ExtrusionBevel? BevelOutlines => _bevelOutlines;

        /// <summary>
        /// Lays the drawables out on a 2D canvas of <paramref name="canvasSize"/> and rebuilds what has changed of the
        /// solid: its outline when the paths they paint differ, the bevel's outlines when the outline or the bevel's
        /// size does, and the meshes when either of those, the bevel's depth, its profile or which parts show
        /// the paint does.
        /// </summary>
        internal override void UpdateLayout(Size canvasSize, float density)
        {
            // The paint is recorded after every layout, also one that returns here, and draws these as they are then.
            _paint.Drawables = Children;

            // The children's versions miss a font revision that reshapes text before the text reconciles again.
            Bevel bevel = GetBevel();
            var painted = new PaintedParts(ShowPaintOnFaces, ShowPaintOnSides);
            ExtrusionOutlineSource source = OutlineSource;
            (int Children, Size Canvas, long Fonts, ExtrusionOutlineSource Source) collect = (
                _childrenRevision,
                canvasSize,
                _fonts?.Revision ?? 0,
                source
            );
            ((int, Size, long, ExtrusionOutlineSource), PaintedParts, Bevel) key = (collect, painted, bevel);
            if (_laidOutFrom == key)
                return;

            // The key also moves when the drawables paint the paths they painted before, as with an animated fill
            // color or a canvas resized around drawables aligned to its top-left corner. The outlines are the slow
            // part, so each stays until what it is built from differs.
            if (_collectedFrom != collect)
            {
                PaintedPaths paths =
                    Children.Count == 0 || canvasSize.Width <= 0 || canvasSize.Height <= 0 ? new PaintedPaths()
                    : source == ExtrusionOutlineSource.Pixels ? TracedArea.CollectPaths(Children, canvasSize)
                    : PaintedArea.CollectPaths(Children, canvasSize);
                if (_builtFrom is { } built && paths.Matches(built))
                {
                    paths.Dispose();
                }
                else
                {
                    BuildOutline(paths);
                    _builtFrom?.Dispose();
                    _builtFrom = paths;
                }

                _collectedFrom = collect;
            }

            if (_outline == null || bevel.Size == 0)
            {
                _bevelOutlines = null;
                _bevelOutlinesSize = null;
            }
            else if (_bevelOutlinesSize != bevel.Size)
            {
                _bevelOutlines = ExtrusionBevel.Create(_outline, bevel.Size);
                _bevelOutlinesSize = bevel.Size;
            }

            // Without the bevel's outlines the meshes are those of a solid without a bevel, whatever its depth.
            (ExtrusionOutline?, ExtrusionBevel?, float, ExtrusionBevelProfile, PaintedParts) meshes = (
                _outline,
                _bevelOutlines,
                _bevelOutlines != null ? bevel.Depth : 0,
                _bevelOutlines != null ? bevel.Profile : default,
                painted
            );
            if (_meshesBuiltFrom != meshes)
            {
                BuildMeshes(_outline, _bevelOutlines, meshes.Item3, meshes.Item4, painted);
                _meshesBuiltFrom = meshes;
                _builtForPaint = painted;
            }

            _canvasSize = canvasSize;
            // The canvas can change around paths that stay, so the paint follows it apart from the meshes.
            _paint.SetLayout(canvasSize, _paintBounds);
            _laidOutFrom = key;
        }

        // The bevel the properties ask for: its size, its depth as a share of the solid's, which is what the
        // meshes are built with, and its profile. The size and the depth are zero unless both are above zero, so
        // a value that is negative or not a number gives no bevel, and neither Depth nor the profile reaches a
        // solid without one.
        private Bevel GetBevel()
        {
            float size = BevelSize;
            float bevelDepth = BevelDepth;
            if (!(size >= ExtrusionBevel.MinSize) || !float.IsFinite(size) || !float.IsFinite(bevelDepth))
                return default;

            float depth = ClampedDepth;
            float share = Math.Min(bevelDepth, depth / 2) / depth;
            return share > 0 ? new Bevel(size, share, BevelProfile) : default;
        }

        // The outline, and what follows from it alone: the solid's center and the rectangle of the paint. A bevel
        // moves neither.
        private void BuildOutline(PaintedPaths paths)
        {
            _outline = ExtrusionOutline.Create(paths.Paths);
            _bevelOutlines = null;
            _bevelOutlinesSize = null;
            if (_outline == null)
            {
                _hasOutline = false;
                _center = default;
                _paintBounds = default;
                return;
            }

            Point center = _outline.Bounds.Center;
            _hasOutline = true;
            _center = new Vector2(center.X, center.Y);
            _paintBounds = ToPaintGrid(_outline.Bounds);
        }

        private void BuildMeshes(
            ExtrusionOutline? outline,
            ExtrusionBevel? bevel,
            float bevelDepth,
            ExtrusionBevelProfile profile,
            PaintedParts painted
        )
        {
            if (outline == null)
            {
                SetGeometry(_faces, ExtrusionMeshPart.Empty);
                SetGeometry(_walls, ExtrusionMeshPart.Empty);
                return;
            }

            Rect? facesPaint = painted.Faces ? _paintBounds : null;
            Rect? wallsPaint = painted.Walls ? _paintBounds : null;
            SetGeometry(_faces, ExtrusionMeshBuilder.BuildFaces(outline, bevel, bevelDepth, facesPaint, profile));
            SetGeometry(_walls, ExtrusionMeshBuilder.BuildWalls(outline, bevel != null ? bevelDepth : 0, wallsPaint));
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

        // A bevel as the meshes are built with it: its size on the canvas, its depth as a share of the solid's, and
        // its profile. The default is no bevel.
        private readonly record struct Bevel(float Size, float Depth, ExtrusionBevelProfile Profile);

        // Which of the two parts show the paint.
        private readonly record struct PaintedParts(bool Faces, bool Walls);
    }
}
