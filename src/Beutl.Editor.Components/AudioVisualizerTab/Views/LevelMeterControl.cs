using Avalonia;
using Avalonia.Media;
using Beutl.Audio;
using Beutl.Audio.Graph;
using Beutl.Editor.Components.AudioVisualizerTab.Utilities;
using Beutl.Editor.Components.AudioVisualizerTab.ViewModels;
using Beutl.Editor.Services;

namespace Beutl.Editor.Components.AudioVisualizerTab.Views;

public sealed class LevelMeterControl : AudioVisualizerControlBase
{
    private const int RmsWindowSamples = 1024;
    private const float MinDb = -60f;
    private const double ScaleAreaWidth = 20.0;
    private const double BarPadding = 4.0;
    private const double LabelFontSize = 12.0;

    private static readonly TimeSpan s_clipHold = TimeSpan.FromSeconds(2.0);
    private const double LoudnessWindowSeconds = 0.4;

    private static readonly float[] s_dbTicks = [0f, -3f, -6f, -12f, -24f, -36f, -48f, -60f];

    private float _peakLHold;
    private float _peakRHold;
    private float _truePeakLHold;
    private float _truePeakRHold;
    private DateTime _lastRenderTime = DateTime.UtcNow;
    private ClipLight _clipL;
    private ClipLight _clipR;
    private float _displayLufs = -160f;

    private readonly LoudnessMeter _loudness = new();
    private float[] _loudnessLeft = [];
    private float[] _loudnessRight = [];

    // Surround (3+ channel) state, sized to the buffer's channel count.
    private AudioChannelLayout _surroundLayout;
    private float[][] _meterChannels = [];
    private float[][] _loudnessChannels = [];
    private float[] _channelRms = [];
    private float[] _channelPeaks = [];
    private float[] _peakHolds = [];
    private float[] _truePeakHolds = [];
    private ClipLight[] _clips = [];

    private readonly record struct BarMetrics(
        double ScaleWidth,
        double ClipLedHeight,
        double ClipLedY,
        double TopInset,
        double BarHeight
    );

    // Samples holding a light on can stop the drawing for any length of time, so its hold starts when they let go.
    private struct ClipLight
    {
        private DateTime? _at;
        private bool _held;

        public void Update(float peak, DateTime now)
        {
            bool over = peak >= AudioLoudnessAccumulator.ClipThreshold;
            if (over || _held)
                _at = now;
            _held = over;
        }

        public readonly bool IsOn(DateTime now) => _at is { } at && now - at < s_clipHold;

        // A light the samples on screen hold on changes nothing until they do. One they have let go of is waiting to go out.
        public readonly bool IsGoingOut(DateTime now) => !_held && IsOn(now);
    }

    public override void Render(DrawingContext context)
    {
        // Until a hold is found still falling, the loudness digit easing or a clip light lit.
        IsSettling = false;
        Rect bounds = new(Bounds.Size);
        context.FillRectangle(Brushes.Transparent, bounds);

        AudioSampleRingBuffer? buffer = RingBuffer;
        if (buffer == null || bounds.Width < 20 || bounds.Height < 20)
            return;

        int channelCount = buffer.ChannelCount;
        if (channelCount > 2)
        {
            RenderSurround(context, bounds, buffer, channelCount);
            return;
        }

        var (rmsL, rmsR, peakL, peakR) = buffer.ComputeMeters(RmsWindowSamples, PlayheadTime);
        var (now, elapsed) = AdvanceClock();

        _peakLHold = DecayHold(_peakLHold, peakL, elapsed);
        _peakRHold = DecayHold(_peakRHold, peakR, elapsed);

        _clipL.Update(peakL, now);
        _clipR.Update(peakR, now);
        bool clipL = _clipL.IsOn(now);
        bool clipR = _clipR.IsOn(now);
        IsSettling |= _clipL.IsGoingOut(now) || _clipR.IsGoingOut(now);

        UpdateLoudnessAndTruePeak(buffer, elapsed);

        var (scaleWidth, clipLedHeight, clipLedY, topInset, barHeight) = MeasureBars(bounds);
        double barAreaWidth = bounds.Width - BarPadding * 3 - scaleWidth;
        double barWidth = barAreaWidth / 2;

        double leftX = BarPadding;
        double rightX = BarPadding * 2 + barWidth;
        double scaleX = BarPadding * 3 + barWidth * 2;

        DrawChannelLabel(context, "L", leftX + barWidth / 2, 0);
        DrawChannelLabel(context, "R", rightX + barWidth / 2, 0);

        DrawClipLed(context, leftX, clipLedY, barWidth, clipLedHeight, clipL);
        DrawClipLed(context, rightX, clipLedY, barWidth, clipLedHeight, clipR);

        DrawChannel(context, leftX, topInset, barWidth, barHeight, rmsL, _peakLHold);
        DrawChannel(context, rightX, topInset, barWidth, barHeight, rmsR, _peakRHold);
        if (scaleWidth > 0)
        {
            DrawDbScale(context, scaleX, topInset, scaleWidth, barHeight, leftX, leftX + barWidth * 2 + BarPadding);
        }

        DrawLoudnessAndTruePeakText(context, leftX, topInset + barHeight + 4);
    }

    // One bar per source channel with its speaker label, and BS.1770 weighted
    // loudness over all of them. The stereo layout above stays as it was.
    private void RenderSurround(DrawingContext context, Rect bounds, AudioSampleRingBuffer buffer, int channelCount)
    {
        EnsureSurroundState(channelCount);
        int got = buffer.ComputeChannelMeters(
            RmsWindowSamples,
            PlayheadTime,
            _meterChannels,
            _channelRms,
            _channelPeaks
        );
        if (got == 0)
        {
            Array.Clear(_channelRms);
            Array.Clear(_channelPeaks);
        }

        var (now, elapsed) = AdvanceClock();

        for (int ch = 0; ch < channelCount; ch++)
        {
            _peakHolds[ch] = DecayHold(_peakHolds[ch], _channelPeaks[ch], elapsed);
            _clips[ch].Update(_channelPeaks[ch], now);
        }

        UpdateSurroundLoudnessAndTruePeak(buffer, channelCount, elapsed);

        double gap = 2;
        var (scaleWidth, clipLedHeight, clipLedY, topInset, barHeight) = MeasureBars(bounds);
        double barAreaWidth = bounds.Width - BarPadding * 3 - scaleWidth - gap * (channelCount - 1);
        double barWidth = Math.Max(1, barAreaWidth / channelCount);

        for (int ch = 0; ch < channelCount; ch++)
        {
            double x = BarPadding + ch * (barWidth + gap);
            bool clip = _clips[ch].IsOn(now);
            IsSettling |= _clips[ch].IsGoingOut(now);
            DrawChannelLabel(context, AudioChannelMap.GetChannelName(_surroundLayout, ch), x + barWidth / 2, 0);
            DrawClipLed(context, x, clipLedY, barWidth, clipLedHeight, clip);
            DrawChannel(context, x, topInset, barWidth, barHeight, _channelRms[ch], _peakHolds[ch]);
        }

        double barsEnd = BarPadding + channelCount * barWidth + (channelCount - 1) * gap;
        if (scaleWidth > 0)
        {
            DrawDbScale(context, barsEnd + BarPadding, topInset, scaleWidth, barHeight, BarPadding, barsEnd);
        }

        DrawSurroundLoudnessAndTruePeakText(context, BarPadding, topInset + barHeight + 4);
    }

    private (DateTime Now, double Elapsed) AdvanceClock()
    {
        DateTime now = DateTime.UtcNow;
        double elapsed = Math.Clamp((now - _lastRenderTime).TotalSeconds, 0, 0.5);
        _lastRenderTime = now;
        return (now, elapsed);
    }

    private BarMetrics MeasureBars(Rect bounds)
    {
        double scaleWidth = bounds.Width >= 80 ? ScaleAreaWidth : 0;
        double clipLedHeight = 8;
        // Lay out top region: [channel label][gap][clip LED][gap][bar].
        // Use a real measurement for the channel label so larger fonts don't
        // overflow into the LED.
        double labelHeight = MeasureTextHeight("L", LabelFontSize);
        double labelGap = 2;
        double ledGap = 4;
        double textStripHeight = labelHeight * 2;
        double topInset = labelHeight + labelGap + clipLedHeight + ledGap;
        double barHeight = bounds.Height - topInset - BarPadding - textStripHeight;
        return new BarMetrics(scaleWidth, clipLedHeight, labelHeight + labelGap, topInset, barHeight);
    }

    private void EnsureSurroundState(int channelCount)
    {
        if (_meterChannels.Length == channelCount)
            return;
        _surroundLayout = AudioChannelLayout.GetDefault(channelCount);
        _meterChannels = new float[channelCount][];
        for (int ch = 0; ch < channelCount; ch++)
            _meterChannels[ch] = new float[RmsWindowSamples];
        _loudnessChannels = new float[channelCount][];
        for (int ch = 0; ch < channelCount; ch++)
            _loudnessChannels[ch] = [];
        _channelRms = new float[channelCount];
        _channelPeaks = new float[channelCount];
        _peakHolds = new float[channelCount];
        _truePeakHolds = new float[channelCount];
        _clips = new ClipLight[channelCount];
    }

    private void UpdateSurroundLoudnessAndTruePeak(AudioSampleRingBuffer buffer, int channelCount, double elapsed)
    {
        int sampleRate = buffer.SampleRate;
        if (sampleRate <= 0)
            return;

        int n = (int)(LoudnessWindowSeconds * sampleRate);
        if (_loudnessChannels[0].Length < n)
        {
            for (int ch = 0; ch < channelCount; ch++)
                _loudnessChannels[ch] = new float[n];
        }

        int got = buffer.ReadChannelsAroundTime(PlayheadTime, _loudnessChannels, n, out int leadingZeros);
        if (got <= 0)
            return;

        EaseDisplayLufs(_loudness.Compute(_loudnessChannels, leadingZeros, got, _surroundLayout, sampleRate), elapsed);

        for (int ch = 0; ch < channelCount; ch++)
        {
            float tp = TruePeakDetector.Detect(_loudnessChannels[ch].AsSpan(leadingZeros, got));
            _truePeakHolds[ch] = DecayHold(_truePeakHolds[ch], tp, elapsed);
        }
    }

    private void DrawSurroundLoudnessAndTruePeakText(DrawingContext context, double x, double y)
    {
        // Too many channels to list each true peak; show the loudest and where it is.
        int loudest = 0;
        for (int ch = 1; ch < _truePeakHolds.Length; ch++)
        {
            if (_truePeakHolds[ch] > _truePeakHolds[loudest])
                loudest = ch;
        }

        DrawReadout(
            context,
            x,
            y,
            $"TP {LinearToDbtp(_truePeakHolds[loudest]), 5:0.0} ({AudioChannelMap.GetChannelName(_surroundLayout, loudest)})"
        );
    }

    private double MeasureTextHeight(string text, double fontSize)
    {
        var formatted = new FormattedText(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            Typeface.Default,
            fontSize,
            Brushes.White
        );
        return formatted.Height;
    }

    private void DrawChannelLabel(DrawingContext context, string label, double centerX, double topY)
    {
        var formatted = new FormattedText(
            label,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            Typeface.Default,
            LabelFontSize,
            Brushes.White
        );
        context.DrawText(formatted, new Point(centerX - formatted.Width / 2, topY));
    }

    private void UpdateLoudnessAndTruePeak(AudioSampleRingBuffer buffer, double elapsed)
    {
        int sampleRate = buffer.SampleRate;
        if (sampleRate <= 0)
            return;

        int n = (int)(LoudnessWindowSeconds * sampleRate);
        if (_loudnessLeft.Length < n)
        {
            _loudnessLeft = new float[n];
            _loudnessRight = new float[n];
        }

        int got = buffer.ReadAroundTime(PlayheadTime, _loudnessLeft, _loudnessRight, n, out int leadingZeros);
        if (got <= 0)
            return;

        // Exclude the zero-padded prefix from LUFS/true-peak analysis — otherwise
        // the silent samples dilute the mean square and pull the reading toward -∞.
        ReadOnlySpan<float> l = _loudnessLeft.AsSpan(leadingZeros, got);
        ReadOnlySpan<float> r = _loudnessRight.AsSpan(leadingZeros, got);

        EaseDisplayLufs(_loudness.Compute(l, r, sampleRate), elapsed);

        float tpL = TruePeakDetector.Detect(l);
        float tpR = TruePeakDetector.Detect(r);
        _truePeakLHold = DecayHold(_truePeakLHold, tpL, elapsed);
        _truePeakRHold = DecayHold(_truePeakRHold, tpR, elapsed);
    }

    // Light low-pass on the displayed value so the digit isn't twitchy.
    private void EaseDisplayLufs(float lufs, double elapsed)
    {
        if (float.IsFinite(lufs))
        {
            float alpha = (float)Math.Clamp(elapsed / 0.2, 0.05, 1.0);
            _displayLufs = _displayLufs * (1f - alpha) + lufs * alpha;
            // The digit shows one decimal place.
            IsSettling |= MathF.Abs(_displayLufs - lufs) > 0.05f;
        }
    }

    private void DrawLoudnessAndTruePeakText(DrawingContext context, double x, double y) =>
        DrawReadout(
            context,
            x,
            y,
            $"TP L {LinearToDbtp(_truePeakLHold), 5:0.0}  R {LinearToDbtp(_truePeakRHold), 5:0.0}"
        );

    private void DrawReadout(DrawingContext context, double x, double y, string truePeakLabel)
    {
        Typeface tf = Typeface.Default;

        string lufsLabel = _displayLufs <= -159f ? "M  -∞ LUFS" : $"M {_displayLufs, 5:0.0} LUFS";

        var lufsText = new FormattedText(
            lufsLabel,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            tf,
            LabelFontSize,
            Brushes.White
        );
        var tpText = new FormattedText(
            truePeakLabel,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            tf,
            LabelFontSize,
            Brushes.White
        );

        context.DrawText(lufsText, new Point(x, y));
        context.DrawText(tpText, new Point(x, y + lufsText.Height));
    }

    private static float LinearToDbtp(float linear)
    {
        if (linear <= 0f)
            return -60f;
        return AudioMath.ConvertLinearToDb(linear);
    }

    private void DrawChannel(DrawingContext context, double x, double y, double w, double h, float rms, float peak)
    {
        if (h <= 0)
            return;

        var bg = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255));
        context.FillRectangle(bg, new Rect(x, y, w, h));

        double rmsFrac = NormalizeDb(AmplitudeToDb(rms));
        double peakFrac = NormalizeDb(AmplitudeToDb(peak));

        double rmsHeight = rmsFrac * h;
        var rmsRect = new Rect(x, y + h - rmsHeight, w, rmsHeight);
        context.FillRectangle(PrimaryBrush, rmsRect);

        if (peakFrac > 0)
        {
            double peakY = y + h - peakFrac * h;
            var peakBrush = peak >= 0.99f ? Brushes.Red : SecondaryBrush;
            context.FillRectangle(peakBrush, new Rect(x, peakY - 1.5, w, 2.5));
        }
    }

    private static void DrawClipLed(DrawingContext context, double x, double y, double w, double h, bool active)
    {
        IBrush bg = active ? Brushes.Red : new SolidColorBrush(Color.FromArgb(60, 255, 80, 80));
        context.FillRectangle(bg, new Rect(x, y, w, h));
    }

    internal readonly record struct DbScaleLabel(float Db, double Top, double Bottom);

    internal IReadOnlyList<DbScaleLabel> GetDbScaleLabelsForSize(Size size)
    {
        BarMetrics bars = MeasureBars(new Rect(size));
        if (bars.ScaleWidth <= 0 || bars.BarHeight <= 0)
            return [];

        return LayoutDbScaleLabels(bars.TopInset, bars.BarHeight, MeasureTextHeight("0", LabelFontSize));
    }

    // Keeps 0 dB and the bottom label when they fit, and skips intermediate labels whose text would overlap.
    internal static List<DbScaleLabel> LayoutDbScaleLabels(double y, double h, double labelHeight)
    {
        const double minGap = 1.0;
        var result = new List<DbScaleLabel>(s_dbTicks.Length);
        if (h <= 0 || labelHeight <= 0 || h < labelHeight)
            return result;

        double topBottom = y + labelHeight;
        result.Add(new DbScaleLabel(s_dbTicks[0], y, topBottom));

        double bottomTop = y + h - labelHeight;
        bool includeBottom = bottomTop >= topBottom + minGap;

        double lastBottom = topBottom;
        for (int i = 1; i < s_dbTicks.Length - 1; i++)
        {
            float db = s_dbTicks[i];
            double tickY = y + h - NormalizeDb(db) * h;
            double top = tickY - labelHeight / 2;
            double bottom = top + labelHeight;

            if (top < lastBottom + minGap)
                continue;
            if (includeBottom ? bottom + minGap > bottomTop : bottom > y + h)
                continue;

            result.Add(new DbScaleLabel(db, top, bottom));
            lastBottom = bottom;
        }

        if (includeBottom)
        {
            result.Add(new DbScaleLabel(s_dbTicks[^1], bottomTop, y + h));
        }

        return result;
    }

    private void DrawDbScale(
        DrawingContext context,
        double x,
        double y,
        double w,
        double h,
        double tickStart,
        double tickEnd
    )
    {
        if (h <= 0)
            return;

        var tickPen = new Pen(new SolidColorBrush(Colors.Gray, 0.4), 0.5);

        foreach (float db in s_dbTicks)
        {
            double frac = NormalizeDb(db);
            double tickY = y + h - frac * h;

            context.DrawLine(tickPen, new Point(tickStart, tickY), new Point(tickEnd - 2, tickY));
        }

        double labelHeight = MeasureTextHeight("0", LabelFontSize);
        foreach (DbScaleLabel entry in LayoutDbScaleLabels(y, h, labelHeight))
        {
            string label = entry.Db.ToString("0", CultureInfo.InvariantCulture);
            var formatted = new FormattedText(
                label,
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                Typeface.Default,
                LabelFontSize,
                Brushes.LightGray
            );
            context.DrawText(formatted, new Point(x + w - formatted.Width - 1, entry.Top));
        }
    }

    private float DecayHold(float current, float instant, double elapsed)
    {
        if (instant > current)
            return instant;
        // Lowers the amplitude linearly by 0.5 per second.
        float decay = (float)(0.5 * elapsed);
        float v = current - decay;
        if (v < instant)
            return instant;

        IsSettling = true;
        return v;
    }

    private static float AmplitudeToDb(float amp)
    {
        // AudioMath.ConvertLinearToDb floors at -100 dB; clamp to the meter's display floor.
        float db = AudioMath.ConvertLinearToDb(amp);
        return db < MinDb ? MinDb : db;
    }

    private static double NormalizeDb(float db)
    {
        double t = (db - MinDb) / -MinDb;
        if (t < 0)
            return 0;
        if (t > 1)
            return 1;
        return t;
    }
}
