using System.ComponentModel.DataAnnotations;
using System.Runtime.CompilerServices;
using Beutl.Audio;
using Beutl.Audio.Graph;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Language;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.Graphics.AudioVisualizers;

[Display(Name = nameof(GraphicsStrings.AudioSpectrogram), ResourceType = typeof(GraphicsStrings))]
public sealed partial class AudioSpectrogramDrawable : AudioVisualizerDrawable
{
    public AudioSpectrogramDrawable()
    {
        ScanProperties<AudioSpectrogramDrawable>();

        // 編集頻度順に並べ替え: Source → Fill → 信号調整(Gain/FloorDb) → 時間/周波数設定 → 解像度 → サイズ
        MoveProperty(Source, 0);
        MoveProperty(Fill, 1);
        MoveProperty(Gain, 2);
        MoveProperty(FloorDb, 3);
        MoveProperty(WindowSeconds, 4);
        MoveProperty(FrequencyScale, 5);
        MoveProperty(TimeColumns, 6);
        MoveProperty(FftSize, 7);
        MoveProperty(Width, 8);
        MoveProperty(Height, 9);
    }

    [Display(Name = nameof(GraphicsStrings.AudioVisualizer_WindowSeconds), ResourceType = typeof(GraphicsStrings))]
    [Range(0.01f, 3600f)]
    public IExpressionProperty<float> WindowSeconds { get; } = Property.CreateAnimatable(4f);

    [Display(Name = nameof(GraphicsStrings.AudioVisualizer_FftSize), ResourceType = typeof(GraphicsStrings))]
    [Range(64, 16384)]
    public IExpressionProperty<int> FftSize { get; } = Property.CreateExpression(512);

    [Display(Name = nameof(GraphicsStrings.AudioVisualizer_FloorDb), ResourceType = typeof(GraphicsStrings))]
    [Range(-200f, 0f)]
    public IExpressionProperty<float> FloorDb { get; } = Property.CreateAnimatable(-80f);

    [Display(Name = nameof(GraphicsStrings.AudioVisualizer_TimeColumns), ResourceType = typeof(GraphicsStrings))]
    [Range(2, 2048)]
    public IExpressionProperty<int> TimeColumns { get; } = Property.CreateExpression(256);

    [Display(Name = nameof(GraphicsStrings.AudioVisualizer_FrequencyScale), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<FrequencyScale> FrequencyScale { get; } = Property.CreateExpression(AudioVisualizers.FrequencyScale.Logarithmic);

    public new partial class Resource
    {
        private float[] _fftReal = [];
        private float[] _fftImag = [];
        private float[] _fftMagnitudes = [];
        private int[] _rowBinLo = [];
        private int[] _rowBinHi = [];
        private SKPaint? _paint;
        private SKBitmap? _cellBitmap;
        private float _sampleWindowSeconds;

        // The base composes the sample window before this class reconciles WindowSeconds.
        partial void PreReconcile(AudioSpectrogramDrawable obj, CompositionContext context)
        {
            _sampleWindowSeconds = context.Get(obj.WindowSeconds);
        }

        protected override (MediaTime Start, MediaTime Duration) ComputeSampleWindow(MediaTime currentTime)
        {
            MediaTime window = MediaTime.FromSeconds(Math.Max(0.01, _sampleWindowSeconds));
            return (currentTime - window, window);
        }

        partial void PostDispose(bool disposing)
        {
            if (disposing)
            {
                _paint?.Dispose();
                _cellBitmap?.Dispose();
            }
            _paint = null;
            _cellBitmap = null;
        }

        private SKBitmap EnsureCellBitmap(int width, int height, SKColorType colorType)
        {
            if (_cellBitmap is not null
                && _cellBitmap.Width == width
                && _cellBitmap.Height == height
                && _cellBitmap.ColorType == colorType)
            {
                return _cellBitmap;
            }

            _cellBitmap?.Dispose();
            _cellBitmap = new SKBitmap(new SKImageInfo(width, height, colorType, SKAlphaType.Premul));
            return _cellBitmap;
        }

        protected override unsafe void RenderForeground(ImmediateCanvas canvas, Rect bounds)
        {
            if (CachedSampleLength == 0 || CachedSampleRate <= 0 || Fill is null) return;

            int fftSize = Fft.ClampToPowerOfTwo(FftSize);
            if (fftSize < 2) return;

            int columns = Math.Max(2, TimeColumns);
            int bins = fftSize / 2;
            float width = (float)bounds.Width;
            float height = (float)bounds.Height;
            if (width <= 0f || height <= 0f) return;

            float reference = fftSize * 0.5f;
            float gain = Math.Max(0f, Gain);
            // FloorDb は Range(-200, 0) だが、0 に設定されると (0 - floorDb) が 0 除算になるため -0.001 以下にクランプする
            float floorDb = MathF.Min(FloorDb, -0.001f);
            float invNegFloorDb = 1f / (0f - floorDb);
            FrequencyScale freqScale = FrequencyScale;

            if (_fftReal.Length < fftSize) _fftReal = new float[fftSize];
            if (_fftImag.Length < fftSize) _fftImag = new float[fftSize];
            if (_fftMagnitudes.Length < bins) _fftMagnitudes = new float[bins];
            Span<float> real = _fftReal.AsSpan(0, fftSize);
            Span<float> imag = _fftImag.AsSpan(0, fftSize);
            Span<float> mags = _fftMagnitudes.AsSpan(0, bins);

            ReadOnlySpan<float> samples = CachedSampleSpan;
            int sampleCount = samples.Length;

            // 高強度 (normalized=1) 相当の Fill を 1 度構築する。
            _paint ??= new SKPaint();
            VisualizerPaint.ConfigureFill(_paint, canvas, bounds, Fill);
            SKColor baseColor = _paint.Color;
            byte baseAlpha = baseColor.Alpha;

            // 周波数軸スケール用に「bin の取得関数」を決定する。
            // y=0 が最高周波数、y=height が最低周波数として配置。
            FrequencyAxis axis = FrequencyAxis.Create(freqScale, CachedSampleRate, bins);

            // At density > 1, resolve the vertical grid at device resolution, capped by FFT bin count.
            float density = canvas.Density;
            int pixelRows = density == 1f
                ? Math.Max(1, (int)MathF.Ceiling(height))
                : Math.Min(Math.Max(1, (int)MathF.Ceiling(height * density)), bins);

            PrepareRowBins(pixelRows, bins, freqScale, in axis);

            bool isSolidColor = _paint.Shader is null && _paint.ColorFilter is null;
            if (isSolidColor)
            {
                // Precompute premultiplied BGRA8888 lookup table for each alpha [0..255].
                Span<uint> colorLut = stackalloc uint[256];
                colorLut[0] = 0u;
                uint r = baseColor.Red;
                uint g = baseColor.Green;
                uint b = baseColor.Blue;
                for (uint a = 1; a < 256; a++)
                {
                    uint pb = (b * a + 127) / 255;
                    uint pg = (g * a + 127) / 255;
                    uint pr = (r * a + 127) / 255;
                    colorLut[(int)a] = pb | (pg << 8) | (pr << 16) | (a << 24);
                }

                SKBitmap bitmap = EnsureCellBitmap(columns, pixelRows, SKColorType.Bgra8888);
                byte* dstBase = (byte*)bitmap.GetPixels();
                int rowBytes = bitmap.RowBytes;
                new Span<byte>(dstBase, rowBytes * pixelRows).Clear();

                for (int col = 0; col < columns; col++)
                {
                    float normalizedT = (col + 0.5f) / columns;
                    int centerSample = (int)(normalizedT * sampleCount);

                    imag.Clear();
                    SoundSamplingHelper.ExtractWindow(samples, centerSample, real);
                    Fft.ApplyHann(real);
                    Fft.Forward(real, imag);
                    Fft.Magnitudes(real, imag, mags);

                    byte* colPtr = dstBase + (col * 4);
                    for (int row = 0; row < pixelRows; row++)
                    {
                        float peak = PeakMagnitude(mags, _rowBinLo[row], _rowBinHi[row]);
                        float db = Fft.MagnitudeToDb(peak * gain, reference);
                        float normalized = (db - floorDb) * invNegFloorDb;
                        if (normalized <= 0f) continue;
                        if (normalized > 1f) normalized = 1f;

                        byte alpha = (byte)(baseAlpha * normalized);
                        if (alpha == 0) continue;
                        *(uint*)(colPtr + (long)row * rowBytes) = colorLut[alpha];
                    }
                }

                bitmap.NotifyPixelsChanged();
                using SKImage image = SKImage.FromBitmap(bitmap);
                canvas.Canvas.DrawImage(image, bounds.ToSKRect(),
                    new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None));
            }
            else
            {
                // Shader/gradient/image brush: rasterize intensities into an Alpha8 mask and draw once.
                SKBitmap maskBitmap = EnsureCellBitmap(columns, pixelRows, SKColorType.Alpha8);
                byte* dstBase = (byte*)maskBitmap.GetPixels();
                int rowBytes = maskBitmap.RowBytes;
                new Span<byte>(dstBase, rowBytes * pixelRows).Clear();

                for (int col = 0; col < columns; col++)
                {
                    float normalizedT = (col + 0.5f) / columns;
                    int centerSample = (int)(normalizedT * sampleCount);

                    imag.Clear();
                    SoundSamplingHelper.ExtractWindow(samples, centerSample, real);
                    Fft.ApplyHann(real);
                    Fft.Forward(real, imag);
                    Fft.Magnitudes(real, imag, mags);

                    byte* colPtr = dstBase + col;
                    for (int row = 0; row < pixelRows; row++)
                    {
                        float peak = PeakMagnitude(mags, _rowBinLo[row], _rowBinHi[row]);
                        float db = Fft.MagnitudeToDb(peak * gain, reference);
                        float normalized = (db - floorDb) * invNegFloorDb;
                        if (normalized <= 0f) continue;
                        if (normalized > 1f) normalized = 1f;

                        byte alpha = (byte)(baseAlpha * normalized);
                        if (alpha == 0) continue;
                        *(colPtr + (long)row * rowBytes) = alpha;
                    }
                }

                maskBitmap.NotifyPixelsChanged();
                var maskMatrix = SKMatrix.CreateScaleTranslation(
                    width / columns, height / pixelRows, (float)bounds.X, (float)bounds.Y);
                using SKImage maskImage = SKImage.FromBitmap(maskBitmap);
                using SKShader maskShader = maskImage.ToShader(
                    SKShaderTileMode.Clamp, SKShaderTileMode.Clamp,
                    new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None),
                    maskMatrix);
                SKShader? fillShader = _paint.Shader;
                using SKShader? fallbackColorShader = fillShader is null
                    ? SKShader.CreateColor(baseColor.WithAlpha(255))
                    : null;
                using SKShader composedShader = SKShader.CreateCompose(
                    fillShader ?? fallbackColorShader!, maskShader, SKBlendMode.DstIn);
                _paint.Shader = composedShader;
                _paint.Color = SKColors.White;
                canvas.Canvas.DrawRect(bounds.ToSKRect(), _paint);
                _paint.Shader = fillShader;
                _paint.Color = baseColor;
            }
        }

        /// <summary>Precomputes the FFT bin range <c>[lo, hi)</c> each pixel row of the spectrogram covers.</summary>
        private void PrepareRowBins(int pixelRows, int bins, FrequencyScale freqScale, in FrequencyAxis axis)
        {
            // 各行がカバーする FFT bin 範囲 [lo, hi) を事前計算。
            // pixelRows < bins の場合でも bin の取りこぼしが発生しないよう bin 範囲全体を描画時に max 集約する。
            if (_rowBinLo.Length < pixelRows) _rowBinLo = new int[pixelRows];
            if (_rowBinHi.Length < pixelRows) _rowBinHi = new int[pixelRows];
            for (int row = 0; row < pixelRows; row++)
            {
                // row=0 が最高周波数。下端は t_low (低周波)、上端は t_high (高周波)。
                double tLow = 1.0 - (row + 1) / (double)pixelRows;
                double tHigh = 1.0 - row / (double)pixelRows;
                if (tLow < 0) tLow = 0;
                if (tHigh > 1) tHigh = 1;
                double f1 = axis.FrequencyAt(tLow, freqScale);
                double f2 = axis.FrequencyAt(tHigh, freqScale);
                int bLo = (int)Math.Floor(f1 / axis.FMax * bins);
                int bHi = (int)Math.Ceiling(f2 / axis.FMax * bins);
                if (bLo < 0) bLo = 0;
                if (bHi > bins) bHi = bins;
                if (bHi <= bLo) bHi = Math.Min(bLo + 1, bins);
                _rowBinLo[row] = bLo;
                _rowBinHi[row] = bHi;
            }
        }

        // Called once per spectrogram cell, so it must stay inlined into the column loop.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float PeakMagnitude(ReadOnlySpan<float> mags, int bLo, int bHi)
        {
            float peak = 0f;
            for (int b = bLo; b < bHi; b++)
            {
                float m = mags[b];
                if (m > peak) peak = m;
            }

            return peak;
        }
    }
}
