using System.ComponentModel.DataAnnotations;
using System.Reactive;
using Beutl.Collections.Pooled;
using Beutl.Graphics.Rendering;
using Beutl.Language;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.Graphics.Effects;

[Display(Name = nameof(GraphicsStrings.PartsSplitEffect), ResourceType = typeof(GraphicsStrings))]
public partial class PartsSplitEffect : FilterEffect
{
    internal override bool MakesParts => true;

    private static void ApplyCore((Unit Unit, TargetAnalysisCache<SplitParts> Parts) data, CustomFilterEffectContext context)
    {
        // Each target is replaced by its parts, so what each one holds is read before any of them is replaced.
        int count = context.Targets.Count;
        object?[] identities = context.GetInputIdentities();

        for (int i = 0, original = 0; i < context.Targets.Count; i++, original++)
        {
            EffectTarget target = context.Targets[i];
            RenderTarget srcRenderTarget = target.RenderTarget!;
            // A target the renderer can tell holds what it held is not split again.
            SplitParts parts = data.Parts.GetOrAnalyze(
                original,
                identities[original],
                () => SplitParts.Find(srcRenderTarget));

            var newTargets = new EffectTargets();
            try
            {
                if (!TryRenderParts(context, target, srcRenderTarget, parts.Paths, newTargets))
                {
                    newTargets.Dispose();
                    continue;
                }

                int inserted = newTargets.Count;
                context.Targets.ReplaceAt(i, newTargets);
                i += inserted - 1;
            }
            catch
            {
                newTargets.Dispose();
                throw;
            }
        }

        data.Parts.Trim(count);
    }

    /// <summary>The parts of a target's content, each with its holes cut out, in the target's device px.</summary>
    internal sealed class SplitParts(IReadOnlyList<SKPath> paths) : IDisposable
    {
        public IReadOnlyList<SKPath> Paths { get; } = paths;

        public static SplitParts Find(RenderTarget source)
        {
            using Bitmap src = source.SnapshotAlpha();
            ContourTracer.FindContoursWithHierarchy(src, out var points, out var parentIndices);
            using (points)
            using (parentIndices)
            {
                var pathes = new List<(SKPath Path, int Parent, int Index)>(points.Count);
                try
                {
                    AppendContourPaths(points, parentIndices, pathes);
                    MergeHolesIntoParents(pathes);
                    return new SplitParts(pathes.Select(static path => path.Path).ToArray());
                }
                catch
                {
                    foreach (var path in pathes)
                        path.Path.Dispose();
                    throw;
                }
            }
        }

        public void Dispose()
        {
            foreach (SKPath path in Paths)
                path.Dispose();
        }
    }

    private static void AppendContourPaths(
        Contours points,
        PooledList<int> parentIndices,
        List<(SKPath Path, int Parent, int Index)> pathes)
    {
        for (int i1 = 0; i1 < points.Count; i1++)
        {
            ReadOnlySpan<PixelPoint> inner = points[i1];
            int parent = parentIndices[i1];
            using var builder = new SKPathBuilder();
            ContourPaths.AddClosedPolyline(builder, inner);
            pathes.Add((builder.Detach(), parent, i1));
        }
    }

    /// <summary>Cuts every hole out of the contour that encloses it, so a part keeps its holes.</summary>
    private static void MergeHolesIntoParents(List<(SKPath Path, int Parent, int Index)> pathes)
    {
        for (int j = 0; j < pathes.Count; j++)
        {
            (SKPath Path, int Parent, int Index) item = pathes[j];
            if (0 <= item.Parent)
            {
                int parentIndex = pathes.FindIndex(v => v.Index == item.Parent);
                if (parentIndex >= 0)
                {
                    (SKPath, int Parent, int Index) parent = pathes[parentIndex];
                    SKPath? newPath = parent.Item1.Op(item.Path, SKPathOp.Xor);
                    if (newPath != null)
                    {
                        item.Path.Dispose();
                        parent.Item1.Dispose();
                        pathes[parentIndex] = (newPath, parent.Parent, parent.Index);

                        pathes.RemoveAt(j);
                        if (parentIndex < j)
                        {
                            j--;
                        }
                    }
                }
            }
        }
    }

    /// <summary>Renders one target per part, clipped to the part's path.</summary>
    /// <returns><see langword="false"/> when a part's target could not be allocated.</returns>
    private static bool TryRenderParts(
        CustomFilterEffectContext context,
        EffectTarget target,
        RenderTarget srcRenderTarget,
        IReadOnlyList<SKPath> pathes,
        EffectTargets newTargets)
    {
        // Contours are device px; convert path bounds to logical (/ w).
        float w = context.WorkingScale;
        // A lone part has nothing to be cut away from, so it needs no mask.
        bool alone = pathes.Count == 1;
        foreach (SKPath skpath in pathes)
        {
            // The outline runs through pixel indices, so the last column and row it reaches end one past it.
            SKRect pathBounds = skpath.TightBounds;
            pathBounds.Right += 1;
            pathBounds.Bottom += 1;
            var bounds = new Rect(
                target.Bounds.X + pathBounds.Left / w,
                target.Bounds.Y + pathBounds.Top / w,
                pathBounds.Width / w,
                pathBounds.Height / w);
            EffectTarget newTarget = context.CreateTarget(bounds);
            if (newTarget.IsEmpty)
            {
                newTarget.Dispose();
                return false;
            }

            newTargets.Add(newTarget);
            // Clip path and source blit are device px; enter device space.
            using (ImmediateCanvas newCanvas = context.Open(newTarget))
            using (newCanvas.PushDeviceSpace())
            using (newCanvas.PushTransform(Matrix.CreateTranslation(-pathBounds.Left, -pathBounds.Top)))
            {
                newCanvas.Clear();
                if (!alone)
                    DrawMask(newCanvas.Canvas, skpath);

                using (alone ? default : newCanvas.PushDirectBlendMode(BlendMode.SrcIn))
                    newCanvas.DrawRenderTarget(srcRenderTarget, default);
            }
        }

        return true;
    }

    // Paints the pixels a part holds. The outline runs through the centres of its edge pixels, and another part's
    // pixels lie at least 1.4 px from it, which the stroke cannot reach.
    private static void DrawMask(SKCanvas canvas, SKPath outline)
    {
        using var paint = new SKPaint { Color = SKColors.White, IsAntialias = false };
        int count = canvas.Save();
        canvas.Translate(0.5f, 0.5f);
        canvas.DrawPath(outline, paint);
        paint.Style = SKPaintStyle.Stroke;
        paint.StrokeWidth = 1.25f;
        paint.StrokeJoin = SKStrokeJoin.Round;
        paint.StrokeCap = SKStrokeCap.Round;
        canvas.DrawPath(outline, paint);
        canvas.RestoreToCount(count);
    }

    public new partial class Resource
    {
        // Lives as long as the resource, so content that stays the same is split once rather than every frame.
        private readonly TargetAnalysisCache<SplitParts> _parts = new();

        internal TargetAnalysisCache<SplitParts> Parts => _parts;

        protected override void ApplyTo(FilterEffectContext context)
        {
            // Every traced contour comes from the source's own alpha, so no part leaves the incoming extent.
            context.CustomEffect(
                (Unit.Default, _parts),
                ApplyCore,
                static (_, bounds) => bounds,
                CustomFilterEffectOptions.KeepsPlacement | CustomFilterEffectOptions.ReusesWorkForUnchangedInput);
        }

        partial void PostDispose(bool disposing) => _parts.Dispose();
    }
}
