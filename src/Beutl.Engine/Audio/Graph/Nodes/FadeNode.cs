using Beutl.Animation;
using Beutl.Audio.Effects;
using Beutl.Engine;

namespace Beutl.Audio.Graph.Nodes;

/// <summary>
/// Multiplies the input by a fade envelope anchored to the clip boundaries: a fade-in over the first
/// <see cref="FadeIn"/> and a fade-out over the last <see cref="FadeOut"/> of the clip, shaped by <see cref="Curve"/>.
/// </summary>
/// <remarks>
/// <para>
/// Positions are resolved in clip-local sample space on every chunk, so a seek landing mid-fade gets the gain
/// that belongs to that position. The clip end is the terminal the clip node establishes on the process context
/// (<see cref="AudioProcessContext.ProcessEndTime"/>, already translated by any time-mapping node between the
/// clip node and this one); <see cref="ClipDuration"/> is the fallback for graphs that run without a clip node.
/// </para>
/// <para>
/// Fixed upstream latency (for example a limiter lookahead) is subtracted from the stream position, so the fade
/// follows the audio content rather than the delay: the first audible sample still starts the fade-in, and the
/// tail a clip node drains after the clip end keeps its place in the fade-out instead of being cut or doubled.
/// A non-fixed upstream delay (animated lookahead, a swinging vibrato) cannot be aligned that way and leaves the
/// fade on the stream timeline. Draining reuses the parameters latched at the clip's last live sample, because
/// automation past the clip end describes audio that was trimmed away.
/// </para>
/// </remarks>
public sealed class FadeNode : AudioNode
{
    public required IProperty<MediaTime> FadeIn { get; init; }

    public required IProperty<MediaTime> FadeOut { get; init; }

    public required IProperty<FadeCurve> Curve { get; init; }

    /// <summary>
    /// Clip duration used only when the process context carries no terminal end. Measured from the same local
    /// origin as the stream positions, like a clip-node-local timeline.
    /// </summary>
    public MediaTime ClipDuration { get; init; }

    private MediaTime _lastFadeIn;
    private MediaTime _lastFadeOut;
    private FadeCurve _lastCurve;
    private bool _hasLastValues;
    private MediaTime? _lastClipEnd;

    // Test-only counter (via InternalsVisibleTo) of output buffers disposed after Process fails.
    internal int OutputBuffersDisposedAfterFailure;

    public override AudioBuffer Process(AudioProcessContext context)
    {
        if (Inputs.Count != 1)
            throw new InvalidOperationException("Fade node requires exactly one input.");

        return RecordProcessedOutput(ProcessTail(Inputs[0].Process(context), context, draining: false));
    }

    protected override AudioBuffer ProcessTail(AudioBuffer input, AudioProcessContext context, bool draining)
    {
        // Resolve everything that can throw (parameter sampling, latency accounting) before allocating the
        // output; this catch owns the input until a path below returns it or the using block takes it over.
        long fadeInSamples = 0;
        long fadeOutSamples = 0;
        long clipDurationSamples = 0;
        long contentStartSample = 0;
        int affectedStart = 0;
        int affectedEnd = 0;
        FadeCurve curve = FadeCurve.Linear;
        try
        {
            if (input.SampleRate != context.SampleRate)
                throw new InvalidOperationException(
                    $"FadeNode: sample rate mismatch. context={context.SampleRate}, input={input.SampleRate}.");

            (MediaTime fadeIn, MediaTime fadeOut, curve) = ResolveParameters(context, draining);
            fadeIn = fadeIn < MediaTime.Zero ? MediaTime.Zero : fadeIn;
            fadeOut = fadeOut < MediaTime.Zero ? MediaTime.Zero : fadeOut;

            if (fadeIn <= MediaTime.Zero && fadeOut <= MediaTime.Zero)
                return input;

            MediaTime clipEnd = ResolveClipEnd(context, draining);
            if (!draining)
                _lastClipEnd = clipEnd;
            clipDurationSamples = clipEnd <= MediaTime.Zero
                ? 0
                : ToEndSampleSaturating(clipEnd, context.SampleRate);
            if (clipDurationSamples <= 0 || input.SampleCount == 0)
                return input;

            int sampleRate = context.SampleRate;
            // Convert before scaling: clamping a fade longer than the clip to the clip here would skew the
            // proportions ResolveFadeSamples preserves below.
            fadeInSamples = ToEndSampleSaturating(fadeIn, sampleRate);
            fadeOutSamples = ToEndSampleSaturating(fadeOut, sampleRate);
            (fadeInSamples, fadeOutSamples) = ResolveFadeSamples(fadeInSamples, fadeOutSamples, clipDurationSamples);

            // Subtract fixed upstream latency so the envelope tracks the content the delay holds back:
            // the drained tail then lands inside the fade-out it belongs to instead of past its end.
            long latencyOffset = Inputs.Count == 1
                ? Inputs[0].GetFixedLatencySamples(sampleRate) ?? 0
                : 0;
            long streamStartSample = context.TimeRange.Start.ToSamples(sampleRate, MidpointRounding.ToZero);
            contentStartSample = streamStartSample - latencyOffset;

            // The fade-in covers every position before its end (pre-origin positions sit at gain zero) and
            // the fade-out covers its start through the clip end and beyond, where the gain stays zero. A
            // chunk lying wholly in the unity region between them hands the input straight back.
            long fadeOutStart = clipDurationSamples - fadeOutSamples;
            bool fadeInOverlaps = fadeInSamples > 0 && contentStartSample < fadeInSamples;
            bool fadeOutOverlaps = fadeOutSamples > 0
                && contentStartSample + input.SampleCount > fadeOutStart;
            if (!fadeInOverlaps && !fadeOutOverlaps)
                return input;

            affectedStart = fadeInOverlaps
                ? 0
                : (int)Math.Clamp(fadeOutStart - contentStartSample, 0, input.SampleCount);
            affectedEnd = fadeOutOverlaps
                ? input.SampleCount
                : (int)Math.Clamp(fadeInSamples - contentStartSample, 0, input.SampleCount);
        }
        catch
        {
            input.Dispose();
            throw;
        }

        using var owned = input;
        var output = new AudioBuffer(input.SampleRate, input.ChannelCount, input.SampleCount);
        try
        {
            input.CopyTo(output);
            Span<float> outRaw = output.GetRawSpan();
            int sampleCount = input.SampleCount;
            int channelCount = input.ChannelCount;
            long fadeOutStartSample = clipDurationSamples - fadeOutSamples;

            for (int i = affectedStart; i < affectedEnd; i++)
            {
                long position = contentStartSample + i;
                float gain;
                if (fadeInSamples > 0 && position < fadeInSamples)
                {
                    gain = EvaluateCurve(curve, position / (double)fadeInSamples);
                }
                else if (fadeOutSamples > 0 && position >= fadeOutStartSample)
                {
                    double progress = (position - fadeOutStartSample) / (double)fadeOutSamples;
                    gain = progress >= 1 ? 0f : EvaluateCurve(curve, 1 - progress);
                }
                else
                {
                    continue;
                }

                if (gain == 1f)
                    continue;

                for (int ch = 0; ch < channelCount; ch++)
                {
                    outRaw[ch * sampleCount + i] *= gain;
                }
            }

            return output;
        }
        catch
        {
            // Dispose the output the caller never received rather than leak it.
            output.Dispose();
            OutputBuffersDisposedAfterFailure++;
            throw;
        }
    }

    private (MediaTime FadeIn, MediaTime FadeOut, FadeCurve Curve) ResolveParameters(AudioProcessContext context, bool draining)
    {
        if (draining && _hasLastValues)
            return (_lastFadeIn, _lastFadeOut, _lastCurve);

        if (draining)
        {
            // No live chunk latched anything (a flush after a seek): fall back to the static values rather
            // than evaluating automation over the post-clip range.
            return (FadeIn.Value, FadeOut.Value, Curve.Value);
        }

        var fadeIn = context.AnimationSampler.SampleAt(FadeIn, context.TimeRange.Start, context.SampleRate);
        var fadeOut = context.AnimationSampler.SampleAt(FadeOut, context.TimeRange.Start, context.SampleRate);
        var curve = context.AnimationSampler.SampleAt(Curve, context.TimeRange.Start, context.SampleRate);
        _lastFadeIn = fadeIn;
        _lastFadeOut = fadeOut;
        _lastCurve = curve;
        _hasLastValues = true;
        return (fadeIn, fadeOut, curve);
    }

    // A drain context is built in clip-local time without a terminal (see ClipNode.Flush), so while draining
    // the end latched from the last live chunk is the one in this node's timeline.
    private MediaTime ResolveClipEnd(AudioProcessContext context, bool draining)
        => context.ClipEndTime ?? context.ProcessEndTime ?? (draining && _lastClipEnd is { } latched ? latched : ClipDuration);

    private static long ToEndSampleSaturating(MediaTime time, int sampleRate)
    {
        double samples = time.ToSeconds() * sampleRate;
        return double.IsFinite(samples) && samples < long.MaxValue
            ? AudioSourceStream.ToEndSample(samples)
            : long.MaxValue;
    }

    // Scales overlapping fades down proportionally so they meet exactly at the clip end. The sum is taken in
    // double so two very long fades cannot overflow it.
    internal static (long FadeInSamples, long FadeOutSamples) ResolveFadeSamples(
        long fadeInSamples, long fadeOutSamples, long clipDurationSamples)
    {
        long fadeIn = Math.Max(0, fadeInSamples);
        long fadeOut = Math.Max(0, fadeOutSamples);
        if (clipDurationSamples <= 0)
            return (fadeIn, fadeOut);

        if (fadeIn <= clipDurationSamples - fadeOut && fadeOut <= clipDurationSamples)
            return (fadeIn, fadeOut);

        double scale = clipDurationSamples / ((double)fadeIn + fadeOut);
        long scaledIn = (long)(fadeIn * scale);
        return (scaledIn, clipDurationSamples - scaledIn);
    }

    internal static float EvaluateCurve(FadeCurve curve, double progress)
    {
        double t = Math.Clamp(progress, 0, 1);
        return curve switch
        {
            FadeCurve.Exponential => (float)(t * t),
            FadeCurve.Logarithmic => (float)(Math.Log(1 + t) / Math.Log(2)),
            FadeCurve.SCurve => (float)(t * t * (3 - 2 * t)),
            _ => (float)t,
        };
    }
}
