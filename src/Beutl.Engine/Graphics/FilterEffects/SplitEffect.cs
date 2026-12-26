using System.ComponentModel.DataAnnotations;
using Beutl.Engine;
using Beutl.Graphics.Rendering;
using Beutl.Language;

namespace Beutl.Graphics.Effects;

[Display(Name = nameof(GraphicsStrings.SplitEffect), ResourceType = typeof(GraphicsStrings))]
public partial class SplitEffect : FilterEffect
{
    public SplitEffect()
    {
        ScanProperties<SplitEffect>();
    }

    [Range(1, int.MaxValue)]
    [Display(Name = nameof(GraphicsStrings.SplitEffect_HorizontalDivisions), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<int> HorizontalDivisions { get; } = Property.CreateAnimatable(2);

    [Range(1, int.MaxValue)]
    [Display(Name = nameof(GraphicsStrings.SplitEffect_VerticalDivisions), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<int> VerticalDivisions { get; } = Property.CreateAnimatable(2);

    [Display(Name = nameof(GraphicsStrings.SplitEffect_HorizontalSpacing), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<float> HorizontalSpacing { get; } = Property.CreateAnimatable(0f);

    [Display(Name = nameof(GraphicsStrings.SplitEffect_VerticalSpacing), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<float> VerticalSpacing { get; } = Property.CreateAnimatable(0f);

    /// <summary>
    /// Replaces each target with a grid of tiles cut from it and spread apart by the spacing; a target too small
    /// to divide is dropped.
    /// </summary>
    private static void SplitTargets(
        (int HorizontalDivisions, int VerticalDivisions, float HorizontalSpacing, float VerticalSpacing) d,
        CustomFilterEffectContext effectContext
    )
    {
        for (int i = 0; i < effectContext.Targets.Count; i++)
        {
            EffectTarget t = effectContext.Targets[i];
            RenderTarget renderTarget = t.RenderTarget!;
            // Per-tile crop offset scales by working density.
            float w = effectContext.WorkingScale;

            float divWidth = t.Bounds.Width / d.HorizontalDivisions;
            float divHeight = t.Bounds.Height / d.VerticalDivisions;

            if ((int)divWidth <= 0 || (int)divHeight <= 0)
            {
                effectContext.Targets.RemoveAt(i);
                i--;
            }
            else
            {
                var newBounds = new Rect(
                    0,
                    0,
                    t.Bounds.Width + (d.HorizontalSpacing * (d.HorizontalDivisions - 1)),
                    t.Bounds.Height + (d.VerticalSpacing * (d.VerticalDivisions - 1))
                );
                newBounds = t.Bounds.CenterRect(newBounds);

                var newTargets = new EffectTargets();
                bool allocationFailed = false;

                for (int v = 0; v < d.VerticalDivisions; v++)
                {
                    for (int h = 0; h < d.HorizontalDivisions; h++)
                    {
                        EffectTarget newTarget = effectContext.CreateTarget(
                            new Rect(
                                newBounds.X + (divWidth + d.HorizontalSpacing) * h,
                                newBounds.Y + (divHeight + d.VerticalSpacing) * v,
                                divWidth,
                                divHeight
                            )
                        );
                        if (newTarget.IsEmpty)
                        {
                            newTarget.Dispose();
                            allocationFailed = true;
                            break;
                        }

                        // Crop offset is device px; draw in device space.
                        using (ImmediateCanvas canvas = effectContext.Open(newTarget))
                        using (canvas.PushDeviceSpace())
                        {
                            canvas.Clear();
                            canvas.DrawRenderTarget(renderTarget, new Point(-divWidth * h * w, -divHeight * v * w));
                        }

                        newTargets.Add(newTarget);
                    }

                    if (allocationFailed)
                        break;
                }

                if (allocationFailed)
                {
                    newTargets.Dispose();
                    continue;
                }

                int inserted = newTargets.Count;
                effectContext.Targets.ReplaceAt(i, newTargets);
                i += inserted - 1;
            }
        }
    }

    private static Rect TransformBounds(
        (int HorizontalDivisions, int VerticalDivisions, float HorizontalSpacing, float VerticalSpacing) d,
        Rect bounds
    )
    {
        // Negative spacing walks a tile back past the layout box by a distance that depends on the
        // individual target's width, which the aggregate rectangle cannot bound.
        if (d.HorizontalSpacing < 0 || d.VerticalSpacing < 0)
            return Rect.Invalid;

        if (d.HorizontalDivisions < 1 || d.VerticalDivisions < 1)
            return Rect.Empty;

        return bounds.CenterRect(
            new Rect(
                0,
                0,
                bounds.Width + (d.HorizontalSpacing * (d.HorizontalDivisions - 1)),
                bounds.Height + (d.VerticalSpacing * (d.VerticalDivisions - 1))
            )
        );
    }

    public new partial class Resource
    {
        protected override void ApplyTo(FilterEffectContext context)
        {
            if (HorizontalDivisions == 1 && VerticalDivisions == 1)
                return;

            context.CustomEffect(
                (HorizontalDivisions, VerticalDivisions, HorizontalSpacing, VerticalSpacing),
                SplitTargets,
                TransformBounds
            );
        }
    }
}
