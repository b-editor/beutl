using Beutl.Media;
using NAudio.Dsp;

namespace Beutl.Audio.Graph.Nodes;

public sealed partial class SpeedNode
{
    private sealed partial class SpeedProcessor : ISpeedMappedProcessor
    {
        private const int BLOCK = 256;

        // Below this the sound is inaudible and the resampler's output rate nears its limits, so the output is
        // silent while the source position still follows the speed.
        private const double MinimumAudibleSpeed = 0.001;

        private readonly int _sampleRate;
        private readonly int _channels;
        private readonly SpeedNode _speedNode;
        private readonly WdlResampler _rs;
        private bool _staticRateConfigured;
        private float _currentSpeed = 1.0f;
        private bool _held;

        private readonly AudioSourceStream _stream;

        public SpeedProcessor(int sampleRate, int channels, SpeedNode speedNode)
        {
            _sampleRate = sampleRate;
            _channels = channels;
            _speedNode = speedNode;

            _rs = new WdlResampler();
            _rs.SetMode(interp: true, filtercnt: 0, sinc: true, sinc_size: 128, sinc_interpsize: 64);
            _rs.SetFilterParms();
            _rs.SetFeedMode(false);
            _rs.SetRates(sampleRate, sampleRate);
            _stream = new AudioSourceStream(sampleRate, channels, speedNode.Mapping.MapOutputTimeToSource);
        }

        public bool CanPassThroughDrain => _stream.CanPassThroughDrain;

        public void TrackPassthrough(AudioProcessContext context, int sampleCount)
        {
            _rs.Reset();
            _stream.TrackPassthrough(context, sampleCount);
            _currentSpeed = 1f;
            _staticRateConfigured = false;
            _held = false;
        }

        private void ConfigureStaticResampling(float speed)
        {
            _rs.SetRates(_sampleRate, _sampleRate / speed);
            _rs.SetFilterParms();
            _currentSpeed = speed;
            _staticRateConfigured = true;
        }

        private void ConfigureVariableResampling(double speed)
        {
            _rs.SetRates(_sampleRate, _sampleRate / speed);
            float cutoff = 0.97f / (float)speed;
            _rs.SetFilterParms(cutoff, 0.707f);
            _currentSpeed = (float)speed;
            _staticRateConfigured = false;
        }

        // Decides whether this chunk continues the stream or is a seek; on a seek the resampler is
        // reset and the read cursor re-anchored to the computed source start. forceReanchor lets the
        // caller declare a discontinuity the output-time comparison cannot see (e.g. a static-speed
        // change across contiguous chunks). Returns true on a seek.
        private bool BeginStream(double outputStartSeconds, double sourceStartSeconds, bool forceReanchor)
        {
            bool seek = _stream.Begin(outputStartSeconds, sourceStartSeconds, forceReanchor);
            if (seek)
            {
                _rs.Reset();
                _held = false;
            }
            return seek;
        }

        // Reads exactly the requested source samples, continuing from the persistent cursor so the
        // stream never jumps between chunks. Advances the cursor by what was actually produced (short
        // only at end-of-source) and returns that count.
        private int Read(Span<float> buffer, AudioProcessContext context, bool draining)
            => _stream.Read(buffer, _speedNode.Inputs[0], context, draining);

        public AudioBuffer ProcessBuffer(
            AudioProcessContext context,
            float speed,
            int expectedOut,
            bool draining,
            bool forceReanchor)
        {
            double outputStart = context.TimeRange.Start.ToSeconds();

            // A static-speed change across contiguous chunks is a source-position discontinuity that
            // BeginStream's output-time comparison cannot see: output stays contiguous, but the source cursor
            // (tracking the old speed) no longer maps to outputStart. Force a re-anchor to outputStart *
            // speed. _stream.IsInitialized gates this so the first-chunk anchor still uses the normal seek path.
            // Crossing the silence threshold counts too, however small the change.
            bool silent = speed < MinimumAudibleSpeed;
            bool configurationChanged = !_staticRateConfigured
                || silent != _held
                || Math.Abs(_currentSpeed - speed) > 1e-4f;
            bool seek = BeginStream(
                outputStart,
                outputStart * speed,
                forceReanchor: _stream.IsInitialized
                    && !draining
                    && (configurationChanged || forceReanchor));

            if (silent)
            {
                _currentSpeed = speed;
                _staticRateConfigured = true;
                _held = true;
                _stream.Complete(context, expectedOut);
                return new AudioBuffer(_sampleRate, _channels, expectedOut);
            }

            // Re-set the rate after a seek (resampler just reset) or when the constant speed changes.
            // Reset() only on a seek, since it clears the filter history; draining keeps the cursor at
            // the upstream end and changes only the resampling rate.
            if (seek || configurationChanged)
            {
                ConfigureStaticResampling(speed);
                _held = false;
            }

            var output = new AudioBuffer(_sampleRate, _channels, expectedOut);
            float[] dst = System.Buffers.ArrayPool<float>.Shared.Rent(expectedOut * _channels);
            try
            {
                int framesDone = 0;
                while (framesDone < expectedOut)
                {
                    int want = _rs.ResamplePrepare(
                        expectedOut - framesDone,
                        _channels,
                        out Span<float> inBuf);
                    int got = Read(inBuf[..(want * _channels)], context, draining) / _channels;

                    int made = _rs.ResampleOut(
                        dst.AsSpan(framesDone * _channels, (expectedOut - framesDone) * _channels),
                        got,
                        expectedOut - framesDone,
                        _channels);

                    // No output and no input means the source is exhausted; the tail-fill below pads the
                    // rest. (got > 0 with made == 0 just means the resampler needs more lookahead.)
                    if (made == 0 && got == 0)
                        break;

                    framesDone += made;
                }

                WriteAndPad(output, dst, framesDone, expectedOut);
                // Advance only on full success.
                _stream.Complete(context, expectedOut);
                return output;
            }
            catch
            {
                // Dispose the output the caller never received rather than leak it.
                output.Dispose();
                throw;
            }
            finally
            {
                System.Buffers.ArrayPool<float>.Shared.Return(dst);
            }
        }

        public AudioBuffer ProcessBufferWithVariableSpeed(
            AudioProcessContext context,
            ReadOnlySpan<double> speedCurve,
            int expectedOut,
            double sourceStartSeconds,
            bool draining,
            bool forceReanchor)
        {
            double outputStart = context.TimeRange.Start.ToSeconds();
            BeginStream(
                outputStart,
                sourceStartSeconds,
                forceReanchor: _stream.IsInitialized && !draining && forceReanchor);

            var output = new AudioBuffer(_sampleRate, _channels, expectedOut);
            float[] dst = System.Buffers.ArrayPool<float>.Shared.Rent(expectedOut * _channels);
            try
            {
                // Same streaming loop as the constant-speed path, but the rate is updated per block from
                // the average of the speed curve. ResamplePrepare is the single source of truth for how
                // many source frames to feed, so there is no hand-rolled cursor to drift out of sync.
                int framesDone = 0;
                while (framesDone < expectedOut)
                {
                    int framesThis = Math.Min(BLOCK, expectedOut - framesDone);

                    // A block ends where the curve crosses the silence threshold.
                    bool silent = speedCurve[framesDone] < MinimumAudibleSpeed;
                    double sumSpeed = 0.0;
                    for (int i = 0; i < framesThis; i++)
                    {
                        double speed = speedCurve[framesDone + i];
                        if (speed < MinimumAudibleSpeed != silent)
                        {
                            framesThis = i;
                            break;
                        }

                        sumSpeed += speed;
                    }

                    if (silent)
                    {
                        dst.AsSpan(framesDone * _channels, framesThis * _channels).Clear();
                        _held = true;
                        framesDone += framesThis;
                        continue;
                    }

                    if (_held)
                    {
                        _held = false;
                        // A drain goes on from what the resampler holds of the upstream tail.
                        if (!draining)
                        {
                            MediaTime resume = context.TimeRange.Start + MediaTime.FromSamples(framesDone, _sampleRate);
                            _rs.Reset();
                            _stream.MoveTo((long)Math.Round(_speedNode.Mapping.MapOutputTimeToSource(resume).ToSeconds() * _sampleRate));
                        }
                    }

                    ConfigureVariableResampling(sumSpeed / framesThis);

                    int want = _rs.ResamplePrepare(framesThis, _channels, out Span<float> inBuf);
                    int got = Read(inBuf[..(want * _channels)], context, draining) / _channels;

                    int made = _rs.ResampleOut(
                        dst.AsSpan(framesDone * _channels, framesThis * _channels),
                        got,
                        framesThis,
                        _channels);

                    if (made == 0 && got == 0)
                        break;

                    framesDone += made;
                }

                WriteAndPad(output, dst, framesDone, expectedOut);
                // Advance only on full success.
                _stream.Complete(context, expectedOut);
                return output;
            }
            catch
            {
                output.Dispose();
                throw;
            }
            finally
            {
                System.Buffers.ArrayPool<float>.Shared.Return(dst);
            }
        }

        // De-interleaves the produced frames into the output and pads any shortfall (source exhausted)
        // with the last value to avoid a hard edge.
        private void WriteAndPad(AudioBuffer output, float[] dst, int framesDone, int expectedOut)
        {
            for (int ch = 0; ch < _channels; ch++)
            {
                var chData = output.GetChannelData(ch);
                for (int n = 0; n < framesDone; n++)
                    chData[n] = dst[n * _channels + ch];

                float tail = framesDone > 0 ? chData[framesDone - 1] : 0f;
                for (int n = framesDone; n < expectedOut; n++)
                    chData[n] = tail;
            }
        }
    }
}
