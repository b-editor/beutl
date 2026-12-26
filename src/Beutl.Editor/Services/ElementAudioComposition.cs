using System.Text.Json;
using Beutl.Audio;
using Beutl.Audio.Composing;
using Beutl.Audio.Graph;
using Beutl.Engine;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Threading;

namespace Beutl.Editor.Services;

// One element's audio, composed on the compose thread from a copy of its scene, so that later edits do not reach it.
// A scene that cannot be copied is composed on the thread that owns it.
internal sealed class ElementAudioComposition : IAsyncDisposable
{
    private readonly Element _element;
    private readonly Composer _composer;
    private readonly bool _isolated;
    private readonly TaskScheduler _owner;
    private readonly Action<Action>? _invokeOnOwner;
    private SceneCompositor _compositor = null!;

    private ElementAudioComposition(
        Element element,
        Composer composer,
        bool isolated,
        TaskScheduler owner,
        Action<Action>? invokeOnOwner
    )
    {
        _element = element;
        _composer = composer;
        _isolated = isolated;
        _owner = owner;
        _invokeOnOwner = invokeOnOwner;
    }

    // Call on the thread that owns the scene: it is read before the first await.
    internal static async Task<ElementAudioComposition> CreateAsync(
        FontManager fonts,
        Scene scene,
        Element element,
        int sampleRate,
        DecoderRegistry? decoders,
        CancellationToken cancellationToken,
        Action<Scene>? observeScene = null,
        Action<Action>? invokeOnOwner = null
    )
    {
        TaskScheduler owner = SynchronizationContext.Current is null
            ? TaskScheduler.Current
            : TaskScheduler.FromCurrentSynchronizationContext();
        AudioChannelLayout channelLayout = scene.GetChannelLayout();

        // Capture on the document thread, before yielding. The serializer's visitor includes scene
        // references and sound groups without maintaining a second audio-dependency walker.
        bool canCopy = true;
        var timing = new Dictionary<Guid, (TimeRange Range, int Layer)>();
        var inspected = new HashSet<Scene>();
        var pending = new Queue<Scene>();
        pending.Enqueue(scene);
        while (pending.TryDequeue(out Scene? current))
        {
            if (inspected.Contains(current))
                continue;
            CoreSerializer.Visit(current, visit =>
            {
                if (visit.Value is EngineObject obj)
                {
                    timing[obj.Id.Value] = (obj.TimeRange.Value, obj.ZIndex.Value);
                    // Expressions can read outside the saved scene graph. Keep their live lookup
                    // context and compose one window at a time on its owner, as for custom objects.
                    if (obj.Properties.OfType<IExpressionProperty>().Any(p => p.HasExpression))
                    {
                        canCopy = false;
                    }
                }
                if (visit.Value is Scene referenced)
                {
                    observeScene?.Invoke(referenced);
                    if (inspected.Add(referenced))
                        foreach (Scene target in SceneSnapshot.EnumerateReferenceTargets(referenced).OfType<Scene>())
                            if (!inspected.Contains(target))
                                pending.Enqueue(target);
                    for (var parent = visit.Parent; parent != null; parent = parent.Parent)
                        if (ReferenceEquals(parent.Value, referenced))
                            canCopy = false;
                }
                if (visit.Value is MediaSource { HasUri: false } or IFallback)
                    canCopy = false;
                return false;
            });
        }
        SceneSnapshot.SceneCapture? capture = null;
        if (canCopy)
        {
            try
            {
                capture = SceneSnapshot.Capture(scene);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException) { }
        }
        bool isolated = false;
        if (capture != null)
        {
            Guid elementId = element.Id.Value;
            Scene? snapshot = await Task.Run(
                    () =>
                    {
                        try
                        {
                            Scene copy = SceneSnapshot.Materialize(capture);
                            if (CoreSerializer.Visit(copy, visit =>
                                {
                                    // Flow children can have evaluated timing that is not persisted unless
                                    // they are time anchors. Keep the captured composition window intact.
                                    if (
                                        visit.Value is EngineObject obj
                                        && timing.TryGetValue(obj.Id.Value, out var time)
                                    )
                                    {
                                        obj.TimeRange.Value = time.Range;
                                        obj.ZIndex.Value = time.Layer;
                                    }
                                    return visit.Value is IFallback;
                                }))
                                return null;
                            return copy;
                        }
                        catch (Exception ex)
                            when (ex is JsonException or InvalidOperationException or NotSupportedException)
                        {
                            return null;
                        }
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
            if (snapshot != null)
            {
                scene = snapshot;
                element = snapshot.Children.Single(e => e.Id.Value == elementId);
                isolated = true;
            }
        }

        var composition = new ElementAudioComposition(
            element,
            new Composer { SampleRate = sampleRate, ChannelLayout = channelLayout },
            isolated,
            owner,
            invokeOnOwner
        );
        var services = new SceneRenderServices(fonts, decoders);
        SceneCompositor Create() => new(scene, services) { ForceOriginalSource = true };
        try
        {
            composition._compositor = isolated
                ? Create()
                : await composition.RunOnOwner(Create, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            composition._composer.Dispose();
            throw;
        }

        return composition;
    }

    // The mix of the element over window, or null when it has no audio there. Throws when audio could not be read.
    internal Task<AudioBuffer?> ComposeAsync(TimeRange window, CancellationToken cancellationToken)
    {
        AudioBuffer? ComposeWindow()
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var reads = new AudioReadScope();
            var buffer = _composer.Compose(window, _compositor.EvaluateElementAudio(_element, window));
            if (!reads.HasFailures && !cancellationToken.IsCancellationRequested)
                return buffer;
            buffer?.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidDataException("Audio could not be read.");
        }

        // A cyclic, incomplete or custom object need not round-trip. Preserve its normal
        // composition on the owning thread; never let fallback analysis race live edits.
        return _isolated
            ? ComposeThread.Dispatcher.InvokeAsync(ComposeWindow, DispatchPriority.Low, cancellationToken)
            : RunOnOwner(ComposeWindow, cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (_isolated)
        {
            DisposeGraph();
            return;
        }

        bool entered = false;
        try
        {
            await RunOnOwner(
                    () =>
                    {
                        entered = true;
                        DisposeGraph();
                        return true;
                    },
                    CancellationToken.None
                )
                .ConfigureAwait(false);
        }
        finally
        {
            // A file session may have closed before dispatching cleanup of its old scene.
            if (_invokeOnOwner != null && !entered)
                DisposeGraph();
        }
    }

    private void DisposeGraph()
    {
        try
        {
            _composer.Dispose();
        }
        finally
        {
            _compositor.Dispose();
        }
    }

    private Task<T> RunOnOwner<T>(Func<T> action, CancellationToken token)
    {
        if (_invokeOnOwner == null)
            return Task.Factory.StartNew(action, token, TaskCreationOptions.DenyChildAttach, _owner);

        // File sessions have a lock in place of a synchronization context.
        return Task.Run(
            () =>
            {
                T result = default!;
                _invokeOnOwner(() =>
                {
                    token.ThrowIfCancellationRequested();
                    result = action();
                });
                return result;
            },
            token
        );
    }
}
