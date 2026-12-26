using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Audio;
using Beutl.Configuration;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.UnitTests.Engine.Graphics.Rendering;

namespace Beutl.UnitTests.TestInfrastructure;

/// <summary>
/// Media, compositors and speed curves shared by the slip, roll, slide and resize fixtures.
/// </summary>
internal static class TrimTestMedia
{
    public static MediaTime Seconds(double value) => MediaTime.FromSeconds(value);

    // A 100x100 test video at 30 fps that lasts durationSeconds.
    public static VideoSource CreateVideoSource(int durationSeconds)
    {
        var source = new VideoSource();
        source.ReadFrom(
            new Uri(TestMediaHelper.CreateTestVideoFile(100, 100, new Rational(30, 1), durationSeconds * 30))
        );
        return source;
    }

    public static SourceVideo CreateVideo(int durationSeconds, float speed = 100, double offsetSeconds = 0) =>
        new()
        {
            Source = { Value = CreateVideoSource(durationSeconds) },
            Speed = { Value = speed },
            OffsetPosition = { Value = Seconds(offsetSeconds) },
        };

    // Adds the SourceVideo, SourceSound or SceneSound that mediaType names, with a source of durationSeconds.
    public static (IProperty<float> Speed, IProperty<MediaTime> Offset) AddMedia(
        Element element,
        string mediaType,
        float speed,
        double offsetSeconds = 0,
        int durationSeconds = 20,
        KeyFrameAnimation<float>? speedAnimation = null
    )
    {
        EngineObject media;
        IProperty<float> speedProperty;
        IProperty<MediaTime> offsetProperty;
        switch (mediaType)
        {
            case nameof(SourceVideo):
                var video = new SourceVideo { Source = { Value = CreateVideoSource(durationSeconds) } };
                media = video;
                speedProperty = video.Speed;
                offsetProperty = video.OffsetPosition;
                break;
            case nameof(SourceSound):
                var soundSource = new SoundSource();
                soundSource.ReadFrom(new Uri(TestMediaHelper.CreateTestAudioFile(durationSeconds: durationSeconds)));
                var sound = new SourceSound { Source = { Value = soundSource } };
                media = sound;
                speedProperty = sound.Speed;
                offsetProperty = sound.OffsetPosition;
                break;
            case nameof(SceneSound):
                var sceneSound = new SceneSound
                {
                    ReferencedScene = { Value = new Scene { Duration = { Value = Seconds(durationSeconds) } } },
                };
                media = sceneSound;
                speedProperty = sceneSound.Speed;
                offsetProperty = sceneSound.OffsetPosition;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(mediaType), mediaType, "Unknown media type.");
        }

        speedProperty.Value = speed;
        if (speedAnimation != null)
            speedProperty.SetKeyFrameAnimation(speedAnimation);
        offsetProperty.Value = Seconds(offsetSeconds);
        element.Objects.Add(media);
        return (speedProperty, offsetProperty);
    }

    public static SceneCompositor CreateCompositor(Scene scene) =>
        new(scene, new SceneRenderServices(TestFonts.Manager, TestMediaHelper.CreateRegistry()))
        {
            DisableResourceShare = true,
            ForceOriginalSource = true,
        };

    // Speed rising linearly from 100% at 0s to 200% at 10s.
    public static KeyFrameAnimation<float> CreateSpeedRamp(bool useGlobalClock)
    {
        var animation = new KeyFrameAnimation<float> { UseGlobalClock = { Value = useGlobalClock } };
        animation.KeyFrames.Add(
            new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.Zero },
                Value = { Value = 100 },
                Easing = { Value = new LinearEasing() },
            }
        );
        animation.KeyFrames.Add(
            new KeyFrame<float>
            {
                KeyTime = { Value = Seconds(10) },
                Value = { Value = 200 },
                Easing = { Value = new LinearEasing() },
            }
        );
        return animation;
    }
}

/// <summary>
/// Sets <see cref="Beutl.Configuration.EditorConfig.ClampResizeToOriginalLength"/> and puts the previous value
/// back on dispose.
/// </summary>
internal sealed class ClampResizeToOriginalLengthScope : IDisposable
{
    private readonly bool _original;
    private readonly EditorConfig _configuration;

    public ClampResizeToOriginalLengthScope(EditorConfig configuration, bool value)
    {
        _configuration = configuration;
        _original = _configuration.ClampResizeToOriginalLength.Value;
        _configuration.ClampResizeToOriginalLength.Value = value;
    }

    public void Dispose() => _configuration.ClampResizeToOriginalLength.Value = _original;
}
