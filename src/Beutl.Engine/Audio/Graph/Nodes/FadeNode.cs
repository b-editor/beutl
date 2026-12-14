using Beutl.Engine;

namespace Beutl.Audio.Graph.Nodes;

/// <summary>
/// Applies a sound's declarative clip-edge fades (<see cref="Sound.FadeIn"/> /
/// <see cref="Sound.FadeOut"/>) to its audio, sample by sample.
/// </summary>
/// <remarks>
/// <para>
/// This node sits inside the sound's <see cref="ClipNode"/>, so the
/// <see cref="AudioProcessContext.TimeRange"/> it sees is already rebased to clip-local time:
/// position 0 is the clip's first sample and <see cref="Duration"/> is its last one, whatever
/// window of the timeline is being processed. The fade-in therefore always starts at the clip's
/// first sample and the fade-out always ends at its last, even when the clip is trimmed or only
/// part of it is in the processed window.
/// </para>
/// <para>
/// Sample-accurate envelope: fade-in gain <c>Shape(t / FadeIn)</c> for <c>t &lt; FadeIn</c>,
/// fade-out gain <c>Shape((Duration - t) / FadeOut)</c> for <c>t &gt; Duration - FadeOut</c>,
/// and 1 in between. When <c>FadeIn + FadeOut</c> exceeds <see cref="Duration"/>, both are
/// scaled down proportionally to fit (see <see cref="ScaleFadesToFit"/>), so the envelope still
/// peaks at 1 with no discontinuity. Negative fade durations are treated as zero.
/// </para>
/// <para>
/// Zero-cost bypass: <see cref="Sound.ComposeOutputStages"/> only inserts this node when a fade
/// is configured, and a block that lies entirely in the unity-gain plateau (or carries no fade
/// at all) passes its input buffer through untouched, keeping unfaded renders bit-identical.
/// While draining an effect tail past the clip end, the envelope is extrapolated by the same
/// rules: a fade-out holds the tail at 0 past <see cref="Duration"/>, while a clip with only a
/// fade-in lets the tail through at unity, as it did before fades existed.
/// </para>
/// </remarks>
public sealed class FadeNode : AudioNode
{
    /// <summary>The fade-in duration at the clip's start. Non-positive disables the fade-in.</summary>
    public required IProperty<MediaTime> FadeIn { get; init; }

    /// <summary>The fade-out duration at the clip's end. Non-positive disables the fade-out.</summary>
    public required IProperty<MediaTime> FadeOut { get; init; }

    /// <summary>The envelope shape shared by both fades.</summary>
    public required IProperty<FadeCurve> Curve { get; init; }

    /// <summary>
    /// The clip's duration. The processed context's time range is clip-local, so the clip ends
    /// at this time. A non-positive duration leaves the fade-out without an end to anchor to;
    /// only the fade-in then applies.
    /// </summary>
    public required MediaTime Duration { get; init; }

    public override AudioBuffer Process(AudioProcessContext context)
    {
        if (Inputs.Count != 1)
            throw new InvalidOperationException("Fade node requires exactly one input.");

        return RecordProcessedOutput(ProcessTail(Inputs[0].Process(context), context, draining: false));
    }

    protected override AudioBuffer ProcessTail(AudioBuffer input, AudioProcessContext context, bool draining)
    {
        // Sampled once per block at its clip-local start, so an expression on a fade takes
        // effect (as the offset on a ShiftNode does) without running a script per sample.
        long durationFlicks = Math.Max(0, Duration.Flicks);
        long fadeInFlicks = Math.Max(0, context.AnimationSampler.SampleAt(FadeIn, context.TimeRange.Start, context.SampleRate).Flicks);
        long fadeOutFlicks = Math.Max(0, context.AnimationSampler.SampleAt(FadeOut, context.TimeRange.Start, context.SampleRate).Flicks);
        (fadeInFlicks, fadeOutFlicks) = ScaleFadesToFit(fadeInFlicks, fadeOutFlicks, durationFlicks);

        double secondsPerFlick = 1d / MediaTime.FlicksPerSecond;
        double fadeInSeconds = fadeInFlicks * secondsPerFlick;
        double fadeOutSeconds = fadeOutFlicks * secondsPerFlick;
        double durationSeconds = durationFlicks * secondsPerFlick;

        // No fade (anymore): hand the input buffer straight through, ownership included.
        if (fadeInFlicks == 0 && fadeOutFlicks == 0)
            return input;

        double blockStartSeconds = context.TimeRange.Start.Flicks * secondsPerFlick;
        double blockEndSeconds = blockStartSeconds + input.SampleCount / (double)context.SampleRate;

        // The whole block sits on the unity plateau between the fades: pass it through.
        if (blockStartSeconds >= fadeInSeconds
            && (durationFlicks == 0 || blockEndSeconds <= durationSeconds - fadeOutSeconds))
        {
            return input;
        }

        FadeCurve curve = context.AnimationSampler.SampleAt(Curve, context.TimeRange.Start, context.SampleRate);

        // Owns and disposes `input`; emits a fresh buffer.
        using (input)
        {
            var output = new AudioBuffer(input.SampleRate, input.ChannelCount, input.SampleCount);
            try
            {
                for (int ch = 0; ch < input.ChannelCount; ch++)
                {
                    var inData = input.GetChannelData(ch);
                    var outData = output.GetChannelData(ch);

                    for (int i = 0; i < input.SampleCount; i++)
                    {
                        double t = blockStartSeconds + i / (double)context.SampleRate;
                        outData[i] = inData[i] * EvaluateGain(curve, t, durationSeconds, fadeInSeconds, fadeOutSeconds);
                    }
                }

                return output;
            }
            catch
            {
                // Dispose the output the caller never received rather than leak it.
                output.Dispose();
                throw;
            }
        }
    }

    /// <summary>
    /// The fade envelope gain at clip-local time <paramref name="tSeconds"/>: the fade-in shape
    /// before <paramref name="fadeInSeconds"/>, the fade-out shape (played backwards) after
    /// <c>durationSeconds - fadeOutSeconds</c>, and 1 in between. Overlapping regions take the
    /// smaller gain. A zero fade duration disables that side; positions outside the clip clamp
    /// to the nearest end value, so a drained tail past the end stays at the fade-out's 0.
    /// </summary>
    internal static float EvaluateGain(
        FadeCurve curve, double tSeconds, double durationSeconds, double fadeInSeconds, double fadeOutSeconds)
    {
        float gain = 1f;

        if (fadeInSeconds > 0d && tSeconds < fadeInSeconds)
        {
            gain = Math.Min(gain, EvaluateShape(curve, (float)(tSeconds / fadeInSeconds)));
        }

        if (fadeOutSeconds > 0d && durationSeconds > 0d && tSeconds > durationSeconds - fadeOutSeconds)
        {
            double progress = (durationSeconds - tSeconds) / fadeOutSeconds;
            gain = Math.Min(gain, EvaluateShape(curve, (float)Math.Clamp(progress, 0d, 1d)));
        }

        return gain;
    }

    /// <summary>
    /// Maps fade progress in [0, 1] to a gain in [0, 1] for <paramref name="curve"/>.
    /// Progress outside the range (and unknown enum values) clamp or fall back to linear,
    /// so a malformed value can never produce a NaN or an out-of-range gain.
    /// </summary>
    internal static float EvaluateShape(FadeCurve curve, float progress)
    {
        float p = Math.Clamp(progress, 0f, 1f);
        return curve switch
        {
            FadeCurve.EqualPower => MathF.Sin(p * MathF.PI / 2f),
            FadeCurve.Logarithmic => MathF.Log(1f + (MathF.E - 1f) * p),
            FadeCurve.SCurve => p * p * (3f - 2f * p),
            _ => p,
        };
    }

    /// <summary>
    /// Scales overlapping fades down proportionally so <c>FadeIn + FadeOut</c> fits inside
    /// <paramref name="durationFlicks"/>: each keeps its share of the clip
    /// (<c>FadeIn / (FadeIn + FadeOut) * Duration</c> and likewise for the fade-out), so the
    /// envelope rises to 1 exactly where the fade-out takes over instead of clipping either
    /// fade mid-shape. Fades that already fit, and a non-positive duration, pass through unchanged.
    /// </summary>
    internal static (long FadeInFlicks, long FadeOutFlicks) ScaleFadesToFit(
        long fadeInFlicks, long fadeOutFlicks, long durationFlicks)
    {
        if (durationFlicks <= 0)
            return (fadeInFlicks, fadeOutFlicks);

        Int128 total = (Int128)fadeInFlicks + fadeOutFlicks;
        if (total <= durationFlicks)
            return (fadeInFlicks, fadeOutFlicks);

        if (total <= 0)
            return (fadeInFlicks, fadeOutFlicks);

        long scaledIn = (long)((Int128)fadeInFlicks * durationFlicks / total);
        long scaledOut = (long)((Int128)fadeOutFlicks * durationFlicks / total);
        return (scaledIn, scaledOut);
    }
}
