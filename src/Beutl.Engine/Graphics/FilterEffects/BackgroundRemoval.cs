using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics.Rendering;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Mattes;
using SkiaSharp;

namespace Beutl.Graphics.Effects;

/// <summary>Keeps the subjects of a picture and makes the rest transparent, without a green screen.</summary>
/// <remarks>
/// Directly on a video or an image, the matte belongs to the frame of the file, so moving, splitting, copying or speeding up the element
/// does not have it looked for again. Behind another effect, or on anything else, it belongs to what is drawn.
/// </remarks>
[Display(Name = nameof(GraphicsStrings.BackgroundRemoval), ResourceType = typeof(GraphicsStrings))]
public sealed partial class BackgroundRemoval : FilterEffect
{
    public BackgroundRemoval()
    {
        ScanProperties<BackgroundRemoval>();
        // The preview picks them, and the panel's choice between them comes with that.
        HideProperty(Subjects);
        HideProperty(Picks);
        // The brush of the preview paints them.
        HideProperty(Strokes);
    }

    [Display(Name = nameof(GraphicsStrings.BackgroundRemoval_Subjects), ResourceType = typeof(GraphicsStrings))]
    [Browsable(false)]
    [SettingKind(SettingKind.Content)]
    public IProperty<BackgroundRemovalSubjects> Subjects { get; } = Property.CreateValue(BackgroundRemovalSubjects.All);

    // A file can say null, which is no click as well.
    [Browsable(false)]
    [SettingKind(SettingKind.Content)]
    public IProperty<BackgroundRemovalPicks> Picks { get; } = new ValueOnlyProperty<BackgroundRemovalPicks>(BackgroundRemovalPicks.Empty)
    {
        Coerce = static (_, value) => value ?? BackgroundRemovalPicks.Empty,
    };

    // What the model gets wrong is painted over. A file can say null, which is no stroke as well.
    [Browsable(false)]
    [SettingKind(SettingKind.Content)]
    public IProperty<BackgroundRemovalStrokes> Strokes { get; } = new ValueOnlyProperty<BackgroundRemovalStrokes>(BackgroundRemovalStrokes.Empty)
    {
        Coerce = static (_, value) => value ?? BackgroundRemovalStrokes.Empty,
    };

    [Display(Name = nameof(GraphicsStrings.BackgroundRemoval_Accuracy), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<BackgroundRemovalAccuracy> Accuracy { get; } = Property.CreateExpression(BackgroundRemovalAccuracy.Standard);

    [Display(Name = nameof(GraphicsStrings.BackgroundRemoval_Expansion), ResourceType = typeof(GraphicsStrings))]
    [Range(-100f, 100f)]
    [Unit(PropertyUnit.Pixels)]
    public IExpressionProperty<float> Expansion { get; } = Property.CreateAnimatable(0f);

    [Display(Name = nameof(GraphicsStrings.BackgroundRemoval_Feather), ResourceType = typeof(GraphicsStrings))]
    [Range(0f, 100f)]
    [Unit(PropertyUnit.Pixels)]
    public IExpressionProperty<float> Feather { get; } = Property.CreateAnimatable(1f);

    [Display(Name = nameof(GraphicsStrings.BackgroundRemoval_ReduceFlicker), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> ReduceFlicker { get; } = Property.CreateExpression(true);

    [Display(Name = nameof(GraphicsStrings.Invert), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> Invert { get; } = Property.CreateAnimatable(false);

    // A project that keeps every subject, as the model finds them, is saved as before.
    internal override bool SavesProperty(IProperty property)
        => (!ReferenceEquals(property, Subjects) || Subjects.Value != BackgroundRemovalSubjects.All)
            && (!ReferenceEquals(property, Picks) || Picks.Value.Count > 0)
            && (!ReferenceEquals(property, Strokes) || Strokes.Value.Count > 0)
            && base.SavesProperty(property);

    // The provider and the request are what a picture that is drawn is looked up with, once the callback has it.
    private readonly record struct Cut(
        BackgroundMatte? Matte,
        Rect Area,
        IBackgroundMatteProvider Provider,
        BackgroundMatteRequest Request,
        bool IsDrawnPicture,
        float Expansion,
        float Feather,
        bool Invert);

    private static void Apply(Cut cut, CustomFilterEffectContext context)
    {
        for (int i = 0; i < context.Targets.Count; i++)
        {
            EffectTarget target = context.Targets[i];
            if (target.RenderTarget is not { } picture)
                continue;

            BackgroundMatte? matte = cut.Matte;
            Rect area = cut.Area;
            if (cut.IsDrawnPicture)
            {
                using Bitmap bitmap = picture.Snapshot();
                matte = cut.Provider.FindForPicture(
                    bitmap, cut.Request with { Waits = context.Intent == RenderIntent.Delivery });
                area = target.Bounds;
            }

            // Not looked for yet: the picture stays as it is.
            if (matte == null)
                continue;

            EffectTarget result = context.CreateTarget(target.Bounds, target);
            if (result.IsEmpty)
            {
                result.Dispose();
                continue;
            }

            using (ImmediateCanvas canvas = context.Open(result))
            {
                canvas.Clear();
                target.Draw(canvas);
                DrawMatte(canvas.Canvas, matte, area.Translate(-target.Bounds.Position), cut);
            }

            context.Targets[i] = result;
        }
    }

    private static void DrawMatte(SKCanvas canvas, BackgroundMatte matte, Rect area, in Cut cut)
    {
        // Beyond its edges the matte goes on as it is at the edge. A subject that the frame cuts off would otherwise fade out, or shrink,
        // along the edge of the picture.
        float margin = MathF.Ceiling(MathF.Abs(cut.Expansion) + cut.Feather * 3) + 2;
        SKMatrix placement = SKMatrix.CreateScale(area.Width / matte.Width, area.Height / matte.Height);
        placement.TransX = area.X;
        placement.TransY = area.Y;
        using SKShader shader = matte.Image.ToShader(
            SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), placement);
        using SKImageFilter? moved = cut.Expansion switch
        {
            > 0 => SKImageFilter.CreateDilate(cut.Expansion, cut.Expansion),
            < 0 => SKImageFilter.CreateErode(-cut.Expansion, -cut.Expansion),
            _ => null,
        };
        using SKImageFilter? feathered = cut.Feather > 0 ? SKImageFilter.CreateBlur(cut.Feather, cut.Feather, moved) : null;
        using var paint = new SKPaint
        {
            Shader = shader,
            ImageFilter = feathered ?? moved,
            BlendMode = cut.Invert ? SKBlendMode.DstOut : SKBlendMode.DstIn,
        };
        canvas.DrawRect(area.Inflate(margin).ToSKRect(), paint);
    }

    public new partial class Resource
    {
        private IBackgroundMatteProvider? _provider;
        private string? _folder;
        private CancellationToken _cancellationToken;

        // What the node that is being recorded draws, where that is a frame of a file. The callback has no way to the node.
        private BackgroundRemovalRenderNode.Picture? _picture;
        private RenderIntent _intent;

        partial void PostReconcile(BackgroundRemoval obj, CompositionContext context)
        {
            _cancellationToken = context.CancellationToken;
            IBackgroundMatteProvider? provider = context.Decoders?.BackgroundMattes;
            string? folder = Media.ProjectFolder.Find(obj);
            if (!ReferenceEquals(provider, _provider) || folder != _folder)
            {
                _provider = provider;
                _folder = folder;
                Version++;
            }
        }

        // The folder that the mattes are kept with.
        internal string? ProjectFolder => _folder;

        // The clicks that pick what to keep. Until one of them adds a subject, every subject is kept.
        internal BackgroundRemovalPicks? KeptPicks
            => Subjects == BackgroundRemovalSubjects.Picked && Picks.Any(static pick => pick.Adds) ? Picks : null;

        // The strokes that correct the mattes, or null without any.
        internal BackgroundRemovalStrokes? PaintedStrokes => Strokes.Count > 0 ? Strokes : null;

        public override FilterEffectRenderNode CreateRenderNode() => new BackgroundRemovalRenderNode(this);

        internal void SetPicture(BackgroundRemovalRenderNode.Picture? picture, RenderIntent intent)
        {
            _picture = picture;
            _intent = intent;
        }

        protected override void ApplyTo(FilterEffectContext context)
        {
            // A host without a model leaves the picture as it is.
            if (_provider is not { } provider)
                return;

            var request = new BackgroundMatteRequest(
                _folder, Accuracy, ReduceFlicker, Waits: _intent == RenderIntent.Delivery, _cancellationToken, KeptPicks,
                PaintedStrokes);
            BackgroundMatte? matte = null;
            if (_picture is { } picture)
            {
                matte = Find(provider, picture, request);
                if (matte == null)
                    return;
            }

            context.CustomEffect(
                new Cut(matte, _picture?.Area ?? default, provider, request, _picture is null, Expansion, Feather, Invert),
                Apply,
                static (_, bounds) => bounds,
                CustomFilterEffectOptions.KeepsPlacement);
        }

        private static BackgroundMatte? Find(
            IBackgroundMatteProvider provider, in BackgroundRemovalRenderNode.Picture picture, in BackgroundMatteRequest request)
        {
            // A picture that is made of two frames has a matte that is made of theirs, in the same way.
            if (picture is { Interpolation: { Moment: { Phase: > 0 } moment } interpolation, Video: { } video }
                && provider.FindForFile(picture.Frame with { Index = moment.Frame }, request) is { } before
                && provider.FindForFile(picture.Frame with { Index = moment.Frame + 1 }, request) is { } after
                && video.InterpolateMatte(interpolation, request.Waits, before, after) is { } between)
            {
                return between;
            }

            return provider.FindForFile(picture.Frame, request);
        }
    }
}
