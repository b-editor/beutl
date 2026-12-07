using System.Collections.Immutable;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.Graphics.Rendering.Requests;

internal sealed partial class RenderRequestExecutor
{
    private sealed partial class RenderRequestExecutionState
    {
        public void PrepareBuiltInBackdropCaptures()
        {
            if (_backdropCaptures is not { Count: > 0 } captures)
                return;

            int publicationStart = _pendingBackdropPublications?.Count ?? 0;
            try
            {
                foreach ((IBuiltInBackdropCaptureSink sink, MaterializedRenderValue value) in captures)
                {
                    if (sink.GetType() == typeof(SnapshotBackdropRenderNode)
                        && value.Target.RawValue.Context is { } gpuContext)
                    {
                        var snapshotSink = (SnapshotBackdropRenderNode)sink;
                        RenderTarget? staging = snapshotSink.AcquireStagingGpuTarget(
                            value.Target.Width,
                            value.Target.Height,
                            gpuContext);
                        if (staging is not null
                            && staging.RawValue.Context is { } stagingContext
                            && stagingContext.Handle == gpuContext.Handle)
                        {
                            try
                            {
                                ImmediateCanvas copyCanvas = ImmediateCanvas.CreateExecutorManaged(
                                    staging,
                                    1f,
                                    _options.MaxWorkingScale,
                                    new Size(staging.Width, staging.Height),
                                    _options.Intent);
                                try
                                {
                                    copyCanvas.Clear();
                                    copyCanvas.DrawRenderTargetPixelsWithoutFlush(value.Target, 0, 0);
                                }
                                finally
                                {
                                    copyCanvas.CloseWithoutFlush();
                                }
                            }
                            catch
                            {
                                snapshotSink.ReturnUnusedStagingGpuTarget(staging);
                                throw;
                            }

                            (_pendingBackdropPublications ??= []).Add(new PendingBackdropPublication(
                                sink,
                                bitmap: null,
                                gpuTarget: staging,
                                value.EffectiveScale.Value));
                            continue;
                        }

                        staging?.Dispose();
                    }

                    Bitmap bitmap = value.Target.Snapshot();
                    (_pendingBackdropPublications ??= []).Add(new PendingBackdropPublication(
                        sink,
                        bitmap,
                        gpuTarget: null,
                        value.EffectiveScale.Value));
                }
            }
            catch
            {
                if (_pendingBackdropPublications is { } publications)
                {
                    for (int index = publicationStart; index < publications.Count; index++)
                    {
                        publications[index].Bitmap?.Dispose();
                        publications[index].Bitmap = null;
                        if (publications[index].GpuTarget is { } gpuTarget)
                        {
                            publications[index].GpuTarget = null;
                            if (publications[index].Sink is SnapshotBackdropRenderNode snapshotSink)
                                snapshotSink.ReturnUnusedStagingGpuTarget(gpuTarget);
                            else
                                gpuTarget.Dispose();
                        }
                    }
                    publications.RemoveRange(publicationStart, publications.Count - publicationStart);
                    if (publications.Count == 0)
                        _pendingBackdropPublications = null;
                }
                throw;
            }
            finally
            {
                foreach ((_, MaterializedRenderValue value) in captures)
                    ReleaseValueReference(value);
                _backdropCaptures = null;
            }
        }

        public void PublishBuiltInBackdropCaptures()
        {
            // The sink outlives this frame, so a frame that dropped part of itself has nothing fit to commit.
            if (PreviewAllocationDropObserved)
            {
                RejectBuiltInBackdropCaptures();
                return;
            }

            if (_pendingBackdropPublications is not { } publications)
                return;

            foreach (PendingBackdropPublication publication in publications)
            {
                if (publication.GpuTarget is { } gpuTarget)
                {
                    try
                    {
                        bool accepted = ((SnapshotBackdropRenderNode)publication.Sink)
                            .TryCommitGpuBackdropCapture(gpuTarget, publication.Density);
                        publication.GpuTarget = null;
                        if (!accepted)
                            gpuTarget.Dispose();
                    }
                    catch
                    {
                        if (publication.GpuTarget is not null)
                        {
                            publication.GpuTarget = null;
                            gpuTarget.Dispose();
                        }
                        throw;
                    }
                    continue;
                }

                Bitmap bitmap = publication.Bitmap
                    ?? throw new InvalidOperationException("A backdrop capture was already discharged.");
                try
                {
                    bool accepted = publication.Sink.TryCommitBackdropCapture(
                        bitmap,
                        publication.Density);
                    publication.Bitmap = null;
                    if (!accepted)
                        bitmap.Dispose();
                }
                catch
                {
                    if (publication.Bitmap is not null)
                    {
                        publication.Bitmap = null;
                        bitmap.Dispose();
                    }
                    throw;
                }
            }

            _pendingBackdropPublications = null;
        }

        public void RejectBuiltInBackdropCaptures()
        {
            if (_pendingBackdropPublications is not { } publications)
                return;

            _pendingBackdropPublications = null;
            List<Exception>? failures = null;
            foreach (PendingBackdropPublication publication in publications)
            {
                Bitmap? bitmap = publication.Bitmap;
                publication.Bitmap = null;
                if (bitmap is not null)
                {
                    try
                    {
                        bitmap.Dispose();
                    }
                    catch (Exception ex)
                    {
                        (failures ??= []).Add(ex);
                    }
                }

                RenderTarget? gpuTarget = publication.GpuTarget;
                publication.GpuTarget = null;
                if (gpuTarget is not null)
                {
                    try
                    {
                        if (publication.Sink is SnapshotBackdropRenderNode snapshotSink)
                            snapshotSink.ReturnUnusedStagingGpuTarget(gpuTarget);
                        else
                            gpuTarget.Dispose();
                    }
                    catch (Exception ex)
                    {
                        (failures ??= []).Add(ex);
                    }
                }
            }
            CleanupFailures.ThrowIfAny(failures, "One or more staged backdrop captures failed to dispose.");
        }

    }
}
