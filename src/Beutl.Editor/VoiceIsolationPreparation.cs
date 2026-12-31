using Beutl.Audio.Effects;
using Beutl.Audio.VoiceIsolation;
using Beutl.Engine;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Mattes;
using Beutl.ProjectSystem;

namespace Beutl.Editor;

/// <summary>
/// What a render that writes its output does before it mixes the sound, when voices are isolated: it waits for the model, so that the
/// noise is not left in. The preview plays the sound as it is meanwhile.
/// </summary>
internal static class VoiceIsolationPreparation
{
    /// <summary>Has the model ready, if it is not and the sound of <paramref name="range"/> needs it.</summary>
    /// <returns>Whether the model has come, so that what was measured of the sound before is of another one.</returns>
    /// <exception cref="VoiceIsolationException">The model cannot be had.</exception>
    public static async Task<bool> PrepareAsync(
        Scene scene, TimeRange range, DecoderRegistry decoders, IProgress<BackgroundMattePreparationProgress>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(decoders);
        if (decoders.VoiceIsolation is not { IsAvailable: true } voices)
            return false;

        // The scene is walked on the thread that owns it, as the checks of what an export reads are.
        bool isNeeded = await RenderThread.Dispatcher.InvokeAsync(() => FindElements(scene, range).Any(), ct: cancellationToken).ConfigureAwait(false);
        if (!isNeeded)
            return false;

        // Also asked when the model is there, as one that cannot be loaded leaves the noise in too.
        bool wasReady = voices.IsReady;
        await voices.PrepareAsync(progress is null ? null : new Reports(progress), cancellationToken).ConfigureAwait(false);
        return !wasReady;
    }

    /// <summary>The elements of <paramref name="scene"/> that play voices in <paramref name="range"/> which are isolated, also in a scene that they show.</summary>
    public static IEnumerable<Element> FindElements(Scene scene, TimeRange range)
        => scene.Children.Where(element => element.IsEnabled.Value && element.Range.Intersects(range) && IsolatesVoices(element));

    private static bool IsolatesVoices(Element element)
    {
        var visited = new HashSet<IHierarchical>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<IHierarchical>();
        pending.Push(element);
        while (pending.TryPop(out IHierarchical? current))
        {
            if (!visited.Add(current) || current is EngineObject { IsEnabled.Value: false } or Element { IsEnabled.Value: false })
                continue;
            if (current is NoiseReductionEffect { Keep.Value: NoiseReductionKeep.VoiceOnly })
                return true;

            foreach (IHierarchical child in current.HierarchicalChildren)
                pending.Push(child);
            if (current is not EngineObject owner)
                continue;

            // A scene that is shown by its name is no child, and one that changes over time may be any.
            foreach (IExpressionProperty<Scene?> shown in owner.Properties.OfType<IExpressionProperty<Scene?>>())
            {
                if (SceneReference.IsDynamic(shown))
                    return true;
                if (SceneReference.Find(owner, shown) is { } inner)
                    pending.Push(inner);
            }
        }

        return false;
    }

    private sealed class Reports(IProgress<BackgroundMattePreparationProgress> progress) : IProgress<VoiceIsolationProgress>
    {
        public void Report(VoiceIsolationProgress value)
            => progress.Report(new BackgroundMattePreparationProgress(0, 0, DownloadedBytes: value.DownloadedBytes, DownloadSize: value.DownloadSize));
    }
}
