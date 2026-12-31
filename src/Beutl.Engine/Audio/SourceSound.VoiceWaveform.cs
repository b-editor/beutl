using System.Runtime.CompilerServices;
using Beutl.Animation;
using Beutl.Audio.Composing;
using Beutl.Audio.Effects;
using Beutl.Audio.Graph;
using Beutl.Audio.VoiceIsolation;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Proxy;
using Beutl.Serialization;
using Beutl.Threading;

namespace Beutl.Audio;

// The waveform of a sound whose voices are isolated. The model takes so long that the waveform is first shown as it is without the
// effect, and then piece after piece as it sounds.
public sealed partial class SourceSound
{
    // The mixing thread also plays, so no piece may hold it up for long.
    private const int VoicePiecesPerSecond = 5;

    // How many pieces one strip makes before another has its turn. Two that show the same sound, as the timeline and the panel do, share
    // what is made, but each time that they change the model has to hear half a second again.
    private const int VoicePiecesPerTurn = 10;
    private static readonly SemaphoreSlim s_voiceTurn = new(1, 1);

    // As WaveformGate, but apart from it: the strips in here take long, and no other one waits for them.
    private static readonly ThumbnailStripGate s_voiceGate = new(2);

    // Whether the only effects are ones that isolate voices and sound the same at every place of the timeline.
    private bool IsolatesVoicesOnly()
    {
        AudioEffect[] effects = [.. GetEnabledEffects(Effect.Value)];
        return effects.Length > 0 && !Effect.HasExpression && Speed.Value == 100 && !Properties.Any(AnimationSampler.IsAnimated)
            && effects.All(static effect => effect is NoiseReductionEffect { Keep.Value: NoiseReductionKeep.VoiceOnly } voices
                && !AnimationSampler.IsAnimated(voices.VoiceReduction));

        static IEnumerable<AudioEffect> GetEnabledEffects(AudioEffect? effect)
            => effect is not { IsEnabled.Value: true } ? []
                : effect is AudioEffectGroup group ? group.Children.SelectMany(GetEnabledEffects)
                : [effect];
    }

    // The chunks in layout, in two passes: what is not known is shown as it is without the effect until it is computed, which only happens
    // when computes says so.
    private async IAsyncEnumerable<WaveformChunk> ReadVoiceChunksAsync(
        DecoderRegistry decoders, ProxyFingerprint file, TimeRange layout, MediaTime offsetDelta, int chunkCount, IReadOnlyList<int> indices,
        bool computes, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        IsolatedVoicePeaks known = IsolatedVoicePeaks.Get(GetVoicePeaksKey(decoders, file));
        Resource? resource = null;
        ThumbnailStripGate? gate = null;
        try
        {
            if (!await WaveformGate.TryEnterAsync(cancellationToken).ConfigureAwait(false))
                yield break;

            gate = WaveformGate;
            if (known.SampleRate == 0)
            {
                resource = await CreateWaveformResourceAsync(decoders, cancellationToken).ConfigureAwait(false);
                known.SampleRate = Math.Max(0, resource.Source?.SampleRate ?? 0);
            }

            int rate = known.SampleRate;
            if (rate == 0)
                yield break;

            int blockSize = rate / IsolatedVoicePeaks.BlocksPerSecond;
            long total = layout.Duration.ToSamples(rate, MidpointRounding.ToZero);
            long origin = (layout.Start + OffsetPosition.Value + offsetDelta).ToSamples(rate, MidpointRounding.ToZero);
            bool isReady = CanIsolateVoices(decoders);
            var unknown = new List<int>();
            foreach (int index in indices)
            {
                if (isReady && Measure(index, out _) is { } peak)
                    yield return new WaveformChunk(index, peak.Min, peak.Max);
                else
                    unknown.Add(index);
            }

            if (unknown.Count == 0)
                yield break;

            await foreach (var result in ReadPeaksAsync(decoders, file, layout, offsetDelta, chunkCount, unknown, cancellationToken)
                               .ConfigureAwait(false))
            {
                if (result.Peak is { } chunk)
                    yield return chunk with { IsProvisional = isReady && computes };
            }

            if (!isReady || !computes)
                yield break;

            resource?.Dispose();
            resource = null;
            gate.Release();
            gate = null;
            if (!await s_voiceGate.TryEnterAsync(cancellationToken).ConfigureAwait(false))
                yield break;

            gate = s_voiceGate;
            resource = await CreateWaveformResourceAsync(decoders, cancellationToken).ConfigureAwait(false);
            using var context = new AudioContext(rate, AudioChannelLayout.Stereo) { Decoders = decoders };
            AudioNode? output = await ComposeThread.Dispatcher.InvokeAsync(
                () => ComposeForWaveformPreview(context, resource, MediaTime.Zero), DispatchPriority.Low, cancellationToken).ConfigureAwait(false);
            if (output is null)
                yield break;

            // The output is in the time of the sound, which starts at its offset in the file.
            long start = OffsetPosition.Value.ToSamples(rate, MidpointRounding.ToZero);
            var sampler = new AnimationSampler();
            long last = GetBlocks(unknown[^1]).Last;
            foreach (int index in unknown)
            {
                (float Min, float Max)? peak;
                while ((peak = Measure(index, out _)) is null)
                {
                    await s_voiceTurn.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        // Another strip may have made it meanwhile, or some of what comes after it.
                        for (int piece = 0; piece < VoicePiecesPerTurn && known.Measure(GetBlocks(index).First, last, out long missing) is null; piece++)
                        {
                            int count = (int)Math.Min(IsolatedVoicePeaks.BlocksPerSecond / VoicePiecesPerSecond, last - missing + 1);
                            await ComposeThread.Dispatcher.InvokeAsync(() => Compute(missing, count), DispatchPriority.Low, cancellationToken)
                                .ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        s_voiceTurn.Release();
                    }
                }

                yield return new WaveformChunk(index, peak.Value.Min, peak.Value.Max);
            }

            // Before the file starts there is no last block.
            (long First, long Last) GetBlocks(int index)
            {
                long first = origin + ChunkSamplePosition(index, total, chunkCount);
                long end = Math.Max(first + 1, origin + ChunkSamplePosition(index + 1, total, chunkCount));
                return (Math.Max(0, first) / blockSize, end <= 0 ? -1 : (end - 1) / blockSize);
            }

            (float Min, float Max)? Measure(int index, out long missing)
            {
                (long first, long last) = GetBlocks(index);
                missing = -1;
                return last < 0 ? (0, 0) : known.Measure(first, last, out missing);
            }

            void Compute(long first, int count)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var range = new TimeRange(
                    MediaTime.FromSamples(first * blockSize - start, rate), AudioProcessContext.GetDurationForSampleCount(count * blockSize, rate));
                using AudioBuffer buffer = output.Process(new AudioProcessContext(range, rate, sampler, range));
                Composer.ApplyMasterStage(buffer, 1f, clampToFullScale: true);
                for (int i = 0; i < count; i++)
                {
                    (float min, float max) = MeasureMonoRange(buffer, i * blockSize, blockSize);
                    known.Set(first + i, min, max);
                }
            }
        }
        finally
        {
            resource?.Dispose();
            gate?.Release();
        }
    }

    // The file, when its waveform is that of voices alone.
    private async Task<ProxyFingerprint?> FindVoiceFileAsync(DecoderRegistry? decoders, CancellationToken cancellationToken)
        => decoders != null && IsEnabled.Value && IsolatesVoicesOnly() ? await GetSourceFingerprintAsync(cancellationToken).ConfigureAwait(false) : null;

    private static bool CanIsolateVoices(DecoderRegistry decoders)
    {
        if (decoders.VoiceIsolation is not { IsAvailable: true } voices)
            return false;

        // The first look at the timeline has the model downloaded.
        using IVoiceIsolator? isolator = voices.IsReady ? null : voices.TryCreate();
        return voices.IsReady;
    }

    private Task<Resource> CreateWaveformResourceAsync(DecoderRegistry decoders, CancellationToken cancellationToken)
        => ComposeThread.Dispatcher.InvokeAsync(
            () => ToResource(new CompositionContext(TimeRange.Value.Start) { Decoders = decoders, IsThumbnail = true }),
            DispatchPriority.Low, cancellationToken);

    // Where the sound is on the timeline and which part of the file it plays make no difference.
    private string GetVoicePeaksKey(DecoderRegistry decoders, ProxyFingerprint file)
    {
        string key = ThumbnailsCacheKey.Compute(CoreSerializer.SerializeToJsonObject(this), ["Source", "ChannelMap", "Gain", "Pan", "Effect"]);
        return FormattableString.Invariant($"{key}|{decoders.CacheId}|{decoders.Version}|{file.FileSizeBytes}|{file.MtimeUtc.Ticks}");
    }
}
