using Beutl.AgentToolkit.NodeGraphs;
using Beutl.Editor;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics3D;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Models;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Rendering;

public sealed partial class StillRenderer(DecoderRegistry decoders)
{
    public async ValueTask<RenderStillResponse> RenderAsync(
        Scene scene,
        MediaTime time,
        string outputPath,
        float renderScale,
        CancellationToken cancellationToken,
        FontManager fonts
    )
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        string? directory = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // What a node graph failed on while it drew is read before the renderer goes, which takes it back.
        (Bitmap rendered, IReadOnlyList<string> graphFailures) = await RenderRenderedFrameAsync(
                scene,
                time,
                renderScale,
                static (renderedScene, renderer, _) => (renderer.Snapshot(), CollectRenderFailures(renderedScene)),
                fonts,
                cancellationToken
            )
            .ConfigureAwait(false);
        using Bitmap snapshot = rendered;

        if (!snapshot.Save(outputPath, EncodedImageFormat.Png))
        {
            throw new IOException($"Failed to write still image to '{outputPath}'.");
        }

        StillFrameVisibilityAnalysis analysis = AnalyzeFrameVisibility(snapshot);
        // What the pages of HTML clips reported is bounded as it is in a storyboard and an export: a render keeps so many distinct warnings.
        var kept = new RenderWarningSet();
        kept.AddRange(analysis.Warnings);
        kept.AddRange(graphFailures);
        List<string> warnings = [.. kept.ToList()];
        // A render that waited for CEF to be downloaded says so, since it took far longer than a render does.
        if (HtmlClipDiagnostics.TakeInstallNote(decoders) is { } installNote)
        {
            warnings.Add(installNote);
        }

        return new RenderStillResponse(
            outputPath,
            snapshot.Width,
            snapshot.Height,
            time.ToTimeSpan().ToString("c"),
            warnings,
            analysis,
            CreateActiveElementSummaries(scene, time)
        );
    }

    // What a node graph or an HTML clip failed on while the scene was drawn, which the render itself did not stop on, and what the
    // pages of the HTML clips reported while they were drawn.
    private static IReadOnlyList<string> CollectRenderFailures(Scene scene) =>
        [.. NodeGraphDiagnostics.CollectRenderFailures(scene), .. HtmlClipDiagnostics.CollectRenderReports(scene)];

    public ValueTask<Bitmap> RenderBitmapAsync(
        Scene scene,
        MediaTime time,
        float renderScale,
        CancellationToken cancellationToken,
        FontManager fonts
    )
    {
        return RenderRenderedFrameAsync(
            scene,
            time,
            renderScale,
            static (_, renderer, _) => renderer.Snapshot(),
            fonts,
            cancellationToken
        );
    }

    public async ValueTask<RenderedFrameAnalysis> RenderFrameAnalysisAsync(
        Scene scene,
        MediaTime time,
        float renderScale,
        CancellationToken cancellationToken,
        FontManager fonts
    )
    {
        RenderedFrameAnalysis analysis = await RenderRenderedFrameAsync(
                scene,
                time,
                renderScale,
                static (renderedScene, renderer, renderedTime) =>
                {
                    IReadOnlyList<RenderedTextBounds> textBounds = CreateRenderedTextBounds(
                        renderedScene,
                        renderer,
                        renderedTime
                    );
                    Bitmap snapshot = renderer.Snapshot();
                    IReadOnlyList<string> graphFailures = CollectRenderFailures(renderedScene);
                    return new RenderedFrameAnalysis(renderedTime, snapshot, textBounds, graphFailures);
                },
                fonts,
                cancellationToken
            )
            .ConfigureAwait(false);

        // A frame that waited for CEF to be downloaded says so, as a still does, so that a storyboard reports it with the warnings of
        // its frames. The new analysis takes the bitmap over.
        return HtmlClipDiagnostics.TakeInstallNote(decoders) is { } installNote
            ? new RenderedFrameAnalysis(
                analysis.Time,
                analysis.Bitmap,
                analysis.TextBounds,
                [.. analysis.Warnings, installNote]
            )
            : analysis;
    }

    private async ValueTask<TResult> RenderRenderedFrameAsync<TResult>(
        Scene scene,
        MediaTime time,
        float renderScale,
        Func<Scene, SceneRenderer, MediaTime, TResult> project,
        FontManager fonts,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(scene);
        await ThrowIfGpuContextUnavailableAsync(scene, time, cancellationToken).ConfigureAwait(false);

        // A page of an HTML clip is not left empty for want of its browser: the render waits for it here, off the render thread, which
        // the editor's preview draws on and which a download must not hold up.
        await HtmlOutputPreparation
            .PrepareAsync(
                scene,
                new TimeRange(time + scene.Start.Value, MediaTime.Zero),
                frameRate: null,
                decoders,
                cancellationToken
            )
            .ConfigureAwait(false);

        float normalizedScale = float.IsFinite(renderScale) && renderScale > 0f ? renderScale : 1f;
        return await RenderThread
            .Dispatcher.InvokeAsync(
                () =>
                {
                    // What an earlier render found is not this render's to report: only a clip drawn below says why it failed.
                    HtmlClipDiagnostics.ForgetRenderReports(scene);
                    using var renderer = ExportRendererFactory.Create(scene, fonts, decoders, normalizedScale);

                    ThrowIfSourcesMissing(scene, time + scene.Start.Value);
                    var frame = renderer.Compositor.EvaluateGraphics(time + scene.Start.Value);
                    renderer.Render(frame);
                    return project(scene, renderer, time);
                },
                ct: cancellationToken
            )
            .ConfigureAwait(false);
    }

    // relativeTime scopes the check to elements active at that scene-relative sample; null checks window, or else the
    // whole visible window [Scene.Start, Scene.Start + Duration).
    // A Scene3D on a disabled or never-rendered element must not force the GPU requirement.
    internal static bool ContainsGpuOnlyContent(Scene scene, MediaTime? relativeTime = null, TimeRange? window = null)
    {
        TimeRange checkedWindow = window ?? new TimeRange(scene.Start.Value, scene.Duration.Value);
        return scene
            .Children.Where(element => element.IsEnabled.Value)
            .Where(element =>
                relativeTime is { } time
                    ? element.Range.Contains(time + scene.Start.Value)
                    : checkedWindow.Duration <= MediaTime.Zero
                        || (
                            element.Start.Value < checkedWindow.End
                            && element.Start.Value + element.Length.Value > checkedWindow.Start
                        )
            )
            .SelectMany(element => element.Objects)
            .Any(ContainsEnabledGpuContent);
    }

    // A final render forces original media (no proxy fallback), so a moved/deleted original that a Ready
    // proxy would have stood in for during preview renders a blank frame instead of failing. Preflight the
    // frame's renderable sources on the render thread and fail fast, matching the save-frame/export guard.
    private static void ThrowIfSourcesMissing(Scene scene, MediaTime sceneTime)
    {
        IReadOnlyList<string> missing = Beutl.Editor.ExportSourceValidator.GetMissingPaths(
            Beutl.Editor.ExportSourceValidator.CollectRenderableSources(scene, sceneTime)
        );
        if (missing.Count > 0)
        {
            throw new RenderingUnavailableException(
                $"Missing source files required to render: {string.Join(", ", missing)}"
            );
        }
    }

    // The renderer skips a disabled object (EngineObject.IsEnabled) and everything under it, so a
    // disabled Scene3D — or a Scene3D under a disabled group — must not force the GPU requirement.
    // EnumerateAllChildren walks disabled subtrees, so recurse manually and prune them.
    private static bool ContainsEnabledGpuContent(IHierarchical node)
    {
        return ContainsEnabledGpuContent(node, new HashSet<IHierarchical>(ReferenceEqualityComparer.Instance));
    }

    private static bool ContainsEnabledGpuContent(IHierarchical node, HashSet<IHierarchical> visited)
    {
        if (!visited.Add(node))
        {
            return false;
        }

        if (node is EngineObject { IsEnabled.Value: false })
        {
            return false;
        }

        if (node is Scene3D)
        {
            return true;
        }

        foreach (IHierarchical child in node.HierarchicalChildren)
        {
            if (ContainsEnabledGpuContent(child, visited))
            {
                return true;
            }
        }

        // A referenced scene is not a hierarchical child: follow a Drawable's known scene-reference properties
        // (direct ObjectId of the referenced type only, guarded against cycles) to find its 3D content.
        if (node is Drawable drawable && drawable.FindHierarchicalRoot() is ICoreObject lookupRoot)
        {
            foreach (IProperty property in drawable.Properties)
            {
                if (
                    Common.ReferenceProperties.Describe(property) is { } descriptor
                    && property
                        is IExpressionProperty
                        {
                            Expression: IReferenceExpression { HasPropertyPath: false } referenceExpression
                        }
                    && ReferenceScope.Find(drawable, referenceExpression.ObjectId, lookupRoot)
                        is IHierarchical expressionTarget
                    && descriptor.ReferencedType.IsInstanceOfType(expressionTarget)
                    && ContainsEnabledGpuContent(expressionTarget, visited)
                )
                {
                    return true;
                }
            }
        }

        return false;
    }

    // relativeTime has the same meaning as in ContainsGpuOnlyContent: a still checks its sample, an
    // export passes null to check the range it renders.
    internal static async ValueTask ThrowIfGpuContextUnavailableAsync(
        Scene scene,
        MediaTime? relativeTime,
        CancellationToken cancellationToken
    )
    {
        TimeRange? window = relativeTime is null ? ExportRange.From(scene) : null;
        if (
            ContainsGpuOnlyContent(scene, relativeTime, window)
            && !await Has3DGraphicsContextAsync(cancellationToken).ConfigureAwait(false)
        )
        {
            throw new RenderingUnavailableException(
                "The scene contains 3D content, but no GPU context with 3D rendering support is available."
            );
        }
    }

    internal static async ValueTask<bool> Has3DGraphicsContextAsync(CancellationToken cancellationToken)
    {
        return await RenderThread
            .Dispatcher.InvokeAsync(
                () => GraphicsContextFactory.GetOrCreateShared()?.Supports3DRendering == true,
                ct: cancellationToken
            )
            .ConfigureAwait(false);
    }

    internal static IReadOnlyList<RenderStillActiveElement> CreateActiveElementSummaries(Scene scene, MediaTime time)
    {
        // The frame is rendered at time + scene.Start (EvaluateGraphics), so element activity must be
        // filtered at the same absolute time or a non-zero Scene.Start reports the wrong elements.
        MediaTime renderTime = time + scene.Start.Value;
        return scene
            .Children.Where(element => element.IsEnabled.Value && element.Range.Contains(renderTime))
            .OrderBy(element => element.ZIndex.Value)
            .Select(element => new RenderStillActiveElement(
                element.Id.Value.ToString(),
                element.Name.Value,
                element.Start.Value.ToTimeSpan().ToString("c"),
                element.Length.Value.ToTimeSpan().ToString("c"),
                element.ZIndex.Value,
                element.Objects.Count
            ))
            .ToArray();
    }

    private static IReadOnlyList<RenderedTextBounds> CreateRenderedTextBounds(
        Scene scene,
        SceneRenderer renderer,
        MediaTime time
    )
    {
        MediaTime renderTime = time + scene.Start.Value;
        var result = new List<RenderedTextBounds>();
        foreach (Element element in scene.Children)
        {
            if (!element.IsEnabled.Value || !element.Range.Contains(renderTime))
            {
                continue;
            }

            foreach (EngineObject obj in element.Objects)
            {
                CollectRenderedTextBounds(element, obj, renderer, result);
            }
        }

        return result;
    }

    // Flow operators (DrawableGroup / DrawableDecorator) render their children, so text nested under
    // a group (e.g. after duplicate_object(wrapInGroup:true)) must still be measured — otherwise
    // rendered contrast / eye-trace checks ignore grouped text that is actually on screen.
    private static void CollectRenderedTextBounds(
        Element element,
        EngineObject obj,
        SceneRenderer renderer,
        List<RenderedTextBounds> result
    )
    {
        // Bounds an effect makes as large as the frame say nothing about where the text is.
        if (
            obj is TextBlock textBlock
            && textBlock.IsEnabled.Value
            && renderer.GetBoundary(textBlock) is { } bounds
            && bounds.Width > 0
            && bounds.Height > 0
        )
        {
            // Attribute the bound to the TextBlock's own owning element, not the outer loop element:
            // a grouped/portaled child can originate from a different element, and downstream
            // focal-point selection ranks by RenderedTextBounds.Element.ZIndex.
            Element owner = textBlock.FindHierarchicalParent<Element>() ?? element;
            result.Add(new RenderedTextBounds(owner, textBlock, bounds));
        }

        IEnumerable<EngineObject> children = obj switch
        {
            DrawableGroup group => group.Children,
            DrawableDecorator decorator => decorator.Children,
            _ => [],
        };

        foreach (EngineObject child in children)
        {
            CollectRenderedTextBounds(element, child, renderer, result);
        }
    }
}
