using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using NAudio.Wave;

namespace Beutl.AgentToolkit.Tests.Rendering;

internal static class CheckSceneTestHelpers
{
    public const int SampleRate = 48000;

    public static Scene CreateScene(
        string directory,
        int width,
        int height,
        double duration,
        double startSeconds = 0,
        double frameRate = 30)
    {
        var scene = new Scene(width, height, "check")
        {
            Duration = { Value = MediaTime.FromSeconds(duration) },
            Start = { Value = MediaTime.FromSeconds(startSeconds) },
            FrameRate = { Value = new Rational((long)frameRate) },
            Uri = new Uri(Path.Combine(directory, "Scene.scene"))
        };
        var project = new Project();
        project.Items.Add(scene);
        new TestHierarchyRoot().Attach(project);
        return scene;
    }

    private sealed class TestHierarchyRoot : Hierarchical, IHierarchicalRoot
    {
        public event EventHandler<IHierarchical>? DescendantAttached;

        public event EventHandler<IHierarchical>? DescendantDetached;

        public void Attach(Project project)
            => ((IModifiableHierarchical)this).AddChild(project);

        public void OnDescendantAttached(IHierarchical descendant)
            => DescendantAttached?.Invoke(this, descendant);

        public void OnDescendantDetached(IHierarchical descendant)
            => DescendantDetached?.Invoke(this, descendant);
    }

    public static Element AddElement(Scene scene, double startSeconds, double lengthSeconds)
        => TestWorkspace.AddElement(
            scene,
            MediaTime.FromSeconds(startSeconds),
            MediaTime.FromSeconds(lengthSeconds));

    public static RectShape CreateFullFrameRect(int width, int height, Color color)
    {
        var rect = new RectShape
        {
            Width = { Value = width },
            Height = { Value = height },
            Fill = { Value = new SolidColorBrush(color) }
        };
        rect.AlignmentX.Value = AlignmentX.Left;
        rect.AlignmentY.Value = AlignmentY.Top;
        return rect;
    }

    public static TextBlock CreateText(
        string text,
        float size,
        AlignmentX alignmentX = AlignmentX.Center,
        AlignmentY alignmentY = AlignmentY.Center,
        float translateX = 0,
        float translateY = 0)
    {
        var textBlock = new TextBlock
        {
            Text = { Value = text },
            Size = { Value = size },
            Fill = { Value = new SolidColorBrush(Colors.White) }
        };
        textBlock.AlignmentX.Value = alignmentX;
        textBlock.AlignmentY.Value = alignmentY;
        if (translateX != 0 || translateY != 0)
        {
            textBlock.Transform.Value = new Beutl.Graphics.Transformation.TranslateTransform(translateX, translateY);
        }

        return textBlock;
    }

    public static KeyFrameAnimation<float> FloatAnimation(
        bool useGlobalClock,
        params (double Time, float Value, Easing Easing)[] keys)
    {
        var animation = new KeyFrameAnimation<float> { UseGlobalClock = { Value = useGlobalClock } };
        foreach ((double time, float value, Easing easing) in keys)
        {
            animation.KeyFrames.Add(new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.FromSeconds(time) },
                Value = { Value = value },
                Easing = { Value = easing }
            });
        }

        return animation;
    }

    public static async ValueTask<CheckSceneResponse> AnalyzeAsync(
        DecoderRegistry decoders,
        Scene scene,
        SceneCheckOptions options)
        => await new SceneCheckAnalyzer(decoders).AnalyzeAsync(
            scene, options, TestFonts.Manager, CancellationToken.None);

    public static void WriteWave(string path, double? levelDb, double seconds)
    {
        using var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 2));
        for (int index = 0; index < seconds * SampleRate; index++)
        {
            float sample = levelDb is { } level
                ? (float)(Math.Pow(10, level / 20) * Math.Sin(2 * Math.PI * 1000 * index / SampleRate))
                : 0;
            writer.WriteSample(sample);
            writer.WriteSample(sample);
        }
    }

    public static void WriteClickTrack(
        string path,
        double bpm,
        double seconds,
        int sampleRate = SampleRate,
        int channels = 2,
        int clickLength = 72)
    {
        int sampleCount = checked((int)Math.Round(seconds * sampleRate));
        var samples = new float[sampleCount];
        double beatInterval = 60.0 / bpm;
        for (int beat = 0; ; beat++)
        {
            long start = (long)Math.Round(beat * beatInterval * sampleRate);
            if (start >= sampleCount)
            {
                break;
            }

            for (int offset = 0; offset < clickLength && start + offset < sampleCount; offset++)
            {
                samples[start + offset] = (float)(1d - (offset / (double)clickLength));
            }
        }

        using var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels));
        for (int index = 0; index < sampleCount; index++)
        {
            for (int channel = 0; channel < channels; channel++)
            {
                writer.WriteSample(samples[index]);
            }
        }
    }
}
