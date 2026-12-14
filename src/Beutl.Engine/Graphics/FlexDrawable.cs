using System.ComponentModel.DataAnnotations;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics.Rendering;
using Beutl.Language;
using Beutl.Media;

namespace Beutl.Graphics;

/// <summary>The axis along which a <see cref="FlexDrawable"/> lays out its children.</summary>
public enum FlexDirection
{
    [Display(Name = nameof(GraphicsStrings.FlexDirection_Column), ResourceType = typeof(GraphicsStrings))]
    Column,

    [Display(Name = nameof(GraphicsStrings.FlexDirection_Row), ResourceType = typeof(GraphicsStrings))]
    Row,

    [Display(Name = nameof(GraphicsStrings.FlexDirection_ColumnReverse), ResourceType = typeof(GraphicsStrings))]
    ColumnReverse,

    [Display(Name = nameof(GraphicsStrings.FlexDirection_RowReverse), ResourceType = typeof(GraphicsStrings))]
    RowReverse,
}

/// <summary>How a flex line distributes spare main-axis space between its children.</summary>
public enum FlexJustifyContent
{
    [Display(Name = nameof(GraphicsStrings.FlexJustifyContent_Start), ResourceType = typeof(GraphicsStrings))]
    Start,

    [Display(Name = nameof(GraphicsStrings.FlexJustifyContent_Center), ResourceType = typeof(GraphicsStrings))]
    Center,

    [Display(Name = nameof(GraphicsStrings.FlexJustifyContent_End), ResourceType = typeof(GraphicsStrings))]
    End,

    [Display(Name = nameof(GraphicsStrings.FlexJustifyContent_SpaceBetween), ResourceType = typeof(GraphicsStrings))]
    SpaceBetween,

    [Display(Name = nameof(GraphicsStrings.FlexJustifyContent_SpaceAround), ResourceType = typeof(GraphicsStrings))]
    SpaceAround,

    [Display(Name = nameof(GraphicsStrings.FlexJustifyContent_SpaceEvenly), ResourceType = typeof(GraphicsStrings))]
    SpaceEvenly,
}

/// <summary>How each child aligns along its flex line's cross axis.</summary>
public enum FlexAlignItems
{
    [Display(Name = nameof(GraphicsStrings.FlexAlignItems_Start), ResourceType = typeof(GraphicsStrings))]
    Start,

    [Display(Name = nameof(GraphicsStrings.FlexAlignItems_Center), ResourceType = typeof(GraphicsStrings))]
    Center,

    [Display(Name = nameof(GraphicsStrings.FlexAlignItems_End), ResourceType = typeof(GraphicsStrings))]
    End,

    // A drawable's size comes from its own properties and cannot be stretched by its container,
    // so Stretch places the child at the cross-axis start, like Start.
    [Display(Name = nameof(GraphicsStrings.FlexAlignItems_Stretch), ResourceType = typeof(GraphicsStrings))]
    Stretch,
}

/// <summary>Whether children that exceed the container's main-axis size continue on a new flex line.</summary>
public enum FlexWrap
{
    [Display(Name = nameof(GraphicsStrings.FlexWrap_NoWrap), ResourceType = typeof(GraphicsStrings))]
    NoWrap,

    [Display(Name = nameof(GraphicsStrings.FlexWrap_Wrap), ResourceType = typeof(GraphicsStrings))]
    Wrap,
}

/// <summary>
/// An auto-layout container that measures its children and places each one in a computed slot, so cards,
/// badges, and lower-thirds built from several drawables never overlap or drift when a child changes size.
/// Unlike <see cref="DrawableGroup"/>, whose children keep absolute positions, a <see cref="FlexDrawable"/>'s
/// children are positioned purely by <see cref="Direction"/>, <see cref="Gap"/>, <see cref="Padding"/>,
/// <see cref="JustifyContent"/>, <see cref="AlignItems"/>, and <see cref="Wrap"/>. A <see cref="Width"/> or
/// <see cref="Height"/> of 0 sizes that axis to its content; a positive value fixes the container box so
/// justification and wrapping work within it. Children keep their own Transform, Opacity, FilterEffect, and
/// BlendMode: layout only supplies the slot each child is drawn into.
/// </summary>
[Display(Name = nameof(GraphicsStrings.FlexDrawable), ResourceType = typeof(GraphicsStrings))]
public sealed partial class FlexDrawable : Drawable, IFlowInputOperator
{
    public FlexDrawable()
    {
        ScanProperties<FlexDrawable>();
    }

    [SuppressResourceClassGeneration]
    [Display(Name = nameof(GraphicsStrings.Children), ResourceType = typeof(GraphicsStrings))]
    public IListProperty<Drawable> Children { get; } = Property.CreateList<Drawable>();

    [Display(Name = nameof(GraphicsStrings.FlexDrawable_Direction), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<FlexDirection> Direction { get; } = Property.CreateAnimatable(FlexDirection.Column);

    [Display(Name = nameof(GraphicsStrings.FlexDrawable_JustifyContent), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<FlexJustifyContent> JustifyContent { get; } = Property.CreateAnimatable(FlexJustifyContent.Start);

    [Display(Name = nameof(GraphicsStrings.FlexDrawable_AlignItems), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<FlexAlignItems> AlignItems { get; } = Property.CreateAnimatable(FlexAlignItems.Start);

    [Display(Name = nameof(GraphicsStrings.FlexDrawable_Wrap), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<FlexWrap> Wrap { get; } = Property.CreateAnimatable(FlexWrap.NoWrap);

    [Display(Name = nameof(GraphicsStrings.FlexDrawable_Gap), ResourceType = typeof(GraphicsStrings))]
    [Range(0, float.MaxValue)]
    public IExpressionProperty<float> Gap { get; } = Property.CreateAnimatable<float>();

    // RowGap/ColumnGap fall back to Gap while they are 0, so setting only Gap spaces both axes.
    [Display(Name = nameof(GraphicsStrings.FlexDrawable_RowGap), ResourceType = typeof(GraphicsStrings))]
    [Range(0, float.MaxValue)]
    public IExpressionProperty<float> RowGap { get; } = Property.CreateAnimatable<float>();

    [Display(Name = nameof(GraphicsStrings.FlexDrawable_ColumnGap), ResourceType = typeof(GraphicsStrings))]
    [Range(0, float.MaxValue)]
    public IExpressionProperty<float> ColumnGap { get; } = Property.CreateAnimatable<float>();

    [Display(Name = nameof(GraphicsStrings.FlexDrawable_Padding), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<Thickness> Padding { get; } = Property.CreateAnimatable<Thickness>();

    [Display(Name = nameof(GraphicsStrings.Width), ResourceType = typeof(GraphicsStrings))]
    [Range(0, float.MaxValue)]
    [CombinedEditor(nameof(Height), Name = nameof(Strings.Size), ResourceType = typeof(Strings))]
    public IExpressionProperty<float> Width { get; } = Property.CreateAnimatable<float>();

    [Display(Name = nameof(GraphicsStrings.Height), ResourceType = typeof(GraphicsStrings))]
    [Range(0, float.MaxValue)]
    public IExpressionProperty<float> Height { get; } = Property.CreateAnimatable<float>();

    [Display(Name = nameof(GraphicsStrings.FlexDrawable_Background), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<Brush?> Background { get; } = Property.CreateExpression<Brush?>();

    [Display(Name = nameof(GraphicsStrings.FlexDrawable_CornerRadius), ResourceType = typeof(GraphicsStrings))]
    [Range(typeof(CornerRadius), "0", "max")]
    public IExpressionProperty<CornerRadius> CornerRadius { get; } = Property.CreateAnimatable<CornerRadius>();

    FlowInputKind IFlowInputOperator.RequiredInput => FlowInputKind.Drawable;

    bool IFlowInputOperator.HasNestedInput => Children.Count > 0;

    string IFlowInputOperator.MissingInputMessage => MessageStrings.FlowInputMissingDrawable;

    /// <summary>One laid-out child: its resource, slot position in container coordinates, and measured size.</summary>
    internal readonly record struct FlexPlacement(Drawable.Resource Child, Point Position, Size Size);

    public new partial class Resource
    {
        private readonly FlowChildren _children = new(keepsFlowInputs: true);
        private readonly RoundedRectGeometry _backgroundGeometry = new();
        private Geometry.Resource? _backgroundGeometryResource;

        internal override IReadOnlyList<FlowNode> FlowInputs => _children.FlowInputs;

        internal override EngineObject? FlowOwner => _children.FlowOwner;

        public List<Drawable.Resource> Children
        {
            get => _children.Items;
            set => _children.Items = value;
        }

        protected override void RenderCore(GraphicsContext2D context)
        {
            Size availableSize = context.Size;
            Size size = MeasureCore(availableSize);
            var boundsMemory = context.UseMemory<Rect>();
            bool isolatesContent = Opacity != 100f
                                   || EvaluatedBlendMode != Graphics.BlendMode.SrcOver
                                   || Children.Any(static child => child.BlendMode != Graphics.BlendMode.SrcOver);

            using (context.PushBlendMode(BlendMode))
            using (context.PushTransform(GetTransformMatrix(availableSize, size)))
            using (context.PushOpacity(Opacity / 100f))
            using (ContentIsolationRenderNode.Push(context, isolatesContent))
            using (FilterEffect == null ? new() : context.PushFilterEffect(FilterEffect))
            using (DrawableGroup.PushContentBounds(context, boundsMemory))
            {
                OnDraw(context);
            }
        }

        protected override void OnDraw(GraphicsContext2D context)
        {
            (Size containerSize, IReadOnlyList<FlexPlacement> placements) = Arrange(context.Size);

            if (Background != null
                && _backgroundGeometryResource != null
                && containerSize.Width > 0
                && containerSize.Height > 0)
            {
                context.DrawGeometry(_backgroundGeometryResource, Background, null);
            }

            foreach (FlexPlacement placement in placements)
            {
                Drawable.Resource child = placement.Child;
                // A child's own RenderCore centers it on the canvas by its AlignmentX/Y, so the slot
                // translation must first cancel that alignment offset; the child's Transform then pivots
                // around the slot instead of the canvas center.
                Matrix compensation = child is DrawableGroup.Resource or DrawableDecorator.Resource
                    ? Matrix.CreateTranslation(placement.Position)
                    : Matrix.CreateTranslation(
                        placement.Position - CalculateAlignmentTranslate(
                            child.AlignmentX, child.AlignmentY, child.Measure(context.Size), context.Size));

                using (context.PushTransform(compensation))
                {
                    context.DrawDrawable(child);
                }
            }
        }

        protected override Size MeasureCore(Size availableSize)
            => Arrange(availableSize).ContainerSize;

        /// <summary>
        /// Measures the enabled children and computes the container size and each child's slot.
        /// The result depends only on the explicit <see cref="Width"/>/<see cref="Height"/> box, never on
        /// <paramref name="availableSize"/>, so measuring, the background geometry, and drawing always agree.
        /// Disabled children occupy no slot. With <see cref="FlexWrap.Wrap"/>, lines break at the explicit
        /// main-axis size (<see cref="Width"/> for rows, <see cref="Height"/> for columns); an auto main axis
        /// never wraps.
        /// </summary>
        internal (Size ContainerSize, IReadOnlyList<FlexPlacement> Placements) Arrange(Size availableSize)
        {
            bool isRow = Direction is FlexDirection.Row or FlexDirection.RowReverse;
            bool reverse = Direction is FlexDirection.RowReverse or FlexDirection.ColumnReverse;

            float gap = MathF.Max(0, Gap);
            float rowGap = RowGap > 0 ? RowGap : gap;
            float columnGap = ColumnGap > 0 ? ColumnGap : gap;
            float mainGap = isRow ? columnGap : rowGap;
            float crossGap = isRow ? rowGap : columnGap;

            Thickness padding = new(
                MathF.Max(0, Padding.Left),
                MathF.Max(0, Padding.Top),
                MathF.Max(0, Padding.Right),
                MathF.Max(0, Padding.Bottom));

            float explicitWidth = float.IsFinite(Width) && Width > 0 ? Width : 0;
            float explicitHeight = float.IsFinite(Height) && Height > 0 ? Height : 0;
            float innerWidth = explicitWidth > 0
                ? MathF.Max(0, explicitWidth - padding.Left - padding.Right)
                : 0;
            float innerHeight = explicitHeight > 0
                ? MathF.Max(0, explicitHeight - padding.Top - padding.Bottom)
                : 0;

            var measureConstraint = new Size(
                explicitWidth > 0 ? innerWidth : float.PositiveInfinity,
                explicitHeight > 0 ? innerHeight : float.PositiveInfinity);

            var items = new List<(Drawable.Resource Child, Size Size)>();
            foreach (Drawable.Resource child in Children)
            {
                if (!child.IsEnabled)
                    continue;
                Size measured = child.Measure(measureConstraint);
                items.Add((child, new Size(SanitizeExtent(measured.Width), SanitizeExtent(measured.Height))));
            }

            float mainLimit = isRow
                ? explicitWidth > 0 ? innerWidth : float.PositiveInfinity
                : explicitHeight > 0 ? innerHeight : float.PositiveInfinity;
            float explicitMain = isRow ? innerWidth : innerHeight;
            float explicitCross = isRow ? innerHeight : innerWidth;
            bool hasExplicitMain = isRow ? explicitWidth > 0 : explicitHeight > 0;
            bool hasExplicitCross = isRow ? explicitHeight > 0 : explicitWidth > 0;

            var lines = new List<List<(Drawable.Resource Child, Size Size)>>();
            var line = new List<(Drawable.Resource Child, Size Size)>();
            float lineMain = 0;
            foreach ((Drawable.Resource Child, Size Size) item in items)
            {
                float itemMain = MainOf(item.Size, isRow);
                if (Wrap == FlexWrap.Wrap
                    && line.Count > 0
                    && float.IsFinite(mainLimit)
                    && lineMain + mainGap + itemMain > mainLimit)
                {
                    lines.Add(line);
                    line = [];
                    lineMain = 0;
                }

                if (line.Count > 0)
                    lineMain += mainGap;
                lineMain += itemMain;
                line.Add(item);
            }

            if (line.Count > 0)
                lines.Add(line);

            float[] lineMainLengths = new float[lines.Count];
            float[] lineCrossSizes = new float[lines.Count];
            for (int i = 0; i < lines.Count; i++)
            {
                float main = 0;
                float cross = 0;
                foreach ((_, Size size) in lines[i])
                {
                    main += MainOf(size, isRow);
                    cross = MathF.Max(cross, CrossOf(size, isRow));
                }

                lineMainLengths[i] = main + mainGap * MathF.Max(0, lines[i].Count - 1);
                lineCrossSizes[i] = cross;
            }

            float contentMain = hasExplicitMain
                ? explicitMain
                : lines.Count == 0 ? 0 : lineMainLengths.Max();
            float contentCross = hasExplicitCross
                ? explicitCross
                : lines.Count == 0
                    ? 0
                    : lineCrossSizes.Sum() + crossGap * (lines.Count - 1);

            Size containerSize = isRow
                ? new Size(padding.Left + padding.Right + contentMain, padding.Top + padding.Bottom + contentCross)
                : new Size(padding.Left + padding.Right + contentCross, padding.Top + padding.Bottom + contentMain);

            float mainOrigin = isRow ? padding.Left : padding.Top;
            float crossOrigin = isRow ? padding.Top : padding.Left;
            var placements = new List<FlexPlacement>(items.Count);
            float crossCursor = crossOrigin;
            for (int i = 0; i < lines.Count; i++)
            {
                List<(Drawable.Resource Child, Size Size)> currentLine = lines[i];
                // A single line in a fixed cross-axis box spans the box, so Center/End align within it.
                float lineCross = lines.Count == 1 && hasExplicitCross ? contentCross : lineCrossSizes[i];

                float leftover = MathF.Max(0, contentMain - lineMainLengths[i]);
                (float startOffset, float extraBetween) = JustifyContent switch
                {
                    FlexJustifyContent.Center => (leftover / 2, 0),
                    FlexJustifyContent.End => (leftover, 0),
                    FlexJustifyContent.SpaceBetween => currentLine.Count > 1
                        ? (0, leftover / (currentLine.Count - 1))
                        : (0, 0),
                    FlexJustifyContent.SpaceAround => currentLine.Count > 0
                        ? (leftover / currentLine.Count / 2, leftover / currentLine.Count)
                        : (0, 0),
                    FlexJustifyContent.SpaceEvenly => currentLine.Count > 0
                        ? (leftover / (currentLine.Count + 1), leftover / (currentLine.Count + 1))
                        : (0, 0),
                    _ => (0, 0),
                };

                float mainCursor = mainOrigin + startOffset;
                foreach ((Drawable.Resource child, Size size) in currentLine)
                {
                    float itemMain = MainOf(size, isRow);
                    float itemCross = CrossOf(size, isRow);
                    float crossOffset = AlignItems switch
                    {
                        FlexAlignItems.Center => (lineCross - itemCross) / 2,
                        FlexAlignItems.End => lineCross - itemCross,
                        _ => 0,
                    };

                    float positionMain = mainCursor;
                    if (reverse)
                        positionMain = mainOrigin + contentMain - ((mainCursor - mainOrigin) + itemMain);
                    float positionCross = crossCursor + crossOffset;

                    placements.Add(new FlexPlacement(
                        child,
                        isRow ? new Point(positionMain, positionCross) : new Point(positionCross, positionMain),
                        size));
                    mainCursor += itemMain + mainGap + extraBetween;
                }

                crossCursor += lineCross + crossGap;
            }

            return (containerSize, placements);
        }

        private static float MainOf(Size size, bool isRow) => isRow ? size.Width : size.Height;

        private static float CrossOf(Size size, bool isRow) => isRow ? size.Height : size.Width;

        private static float SanitizeExtent(float extent)
            => float.IsFinite(extent) ? MathF.Max(0, extent) : 0;

        partial void PreReconcile(FlexDrawable obj, CompositionContext context)
        {
            if (_children.Reconcile(context, obj.Children, obj))
                Version++;
        }

        partial void PostReconcile(FlexDrawable obj, CompositionContext context)
        {
            Size size = MeasureCore(Size.Infinity);
            _backgroundGeometry.Width.Value = size.Width;
            _backgroundGeometry.Height.Value = size.Height;
            _backgroundGeometry.CornerRadius.Value = CornerRadius;

            bool changed = false;
            ResourceReconciler.ReconcileResource(
                context: context,
                value: _backgroundGeometry,
                field: ref _backgroundGeometryResource,
                changed: ref changed);
            if (changed)
                Version++;
        }

        partial void PostDispose(bool disposing)
        {
            _children.Dispose();
            _backgroundGeometryResource?.Dispose();
        }
    }
}
