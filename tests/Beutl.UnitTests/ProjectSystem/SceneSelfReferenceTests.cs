using Beutl.Audio;
using Beutl.Audio.Graph;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics.AudioVisualizers;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.UnitTests.TestInfrastructure;
using NUnit.Framework;

namespace Beutl.UnitTests.ProjectSystem;

// A sound whose node counts how often it is processed. It has no latency, so a scene that holds it plays in one pass.
public sealed partial class CountingSound : Sound
{
    internal static int Processed;

    public CountingSound() => ScanProperties<CountingSound>();

    public override void Compose(AudioContext context, Sound.Resource resource)
    {
        context.MarkAsOutput(context.AddNode(new CountingNode()));
    }

    public partial class Resource
    {
        public override SoundSource.Resource? GetSoundSource() => null;
    }

    private sealed class CountingNode : AudioNode
    {
        public override AudioBuffer Process(AudioProcessContext context)
        {
            Processed++;
            return new AudioBuffer(context.SampleRate, LastProcessedChannelCount, context.GetSampleCount());
        }
    }
}

// A scene that shows or plays itself, directly or through other scenes, holds one copy of itself, and the reference
// inside that copy is empty.
[TestFixture]
public class SceneSelfReferenceTests
{
    private string _basePath = null!;

    [SetUp]
    public void SetUp()
    {
        _basePath = Path.Combine(Path.GetTempPath(), $"beutl_scene_self_reference_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_basePath);
        CountingSound.Processed = 0;
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_basePath))
            Directory.Delete(_basePath, recursive: true);
    }

    [Test]
    public void ASceneThatShowsItselfDrawsOneCopyOfItself()
    {
        Scene scene = CreateScene("self");
        AddElement(scene, new RectShape(), 0);
        AddElement(scene, Shows(scene, scene), 1);

        Assert.That(Draw(scene), Is.EqualTo("Rect, Scene(Rect, Scene(none))"));
    }

    [Test]
    public void ASceneThatShowsItselfLooksTheSameInsideAnotherScene()
    {
        Scene inner = CreateScene("inner");
        AddElement(inner, new RectShape(), 0);
        AddElement(inner, Shows(inner, inner), 1);
        Scene outer = CreateScene("outer");
        AddElement(outer, Shows(outer, inner), 0);

        Assert.That(Draw(outer), Is.EqualTo($"Scene({Draw(inner)})"));
    }

    [Test]
    public void ScenesThatShowEachOtherDrawOneCopyOfEach()
    {
        Scene first = CreateScene("first");
        Scene second = CreateScene("second");
        AddElement(first, Shows(first, second), 0);
        AddElement(second, Shows(second, first), 0);

        // first shows second, which shows a copy of first, which shows a copy of second, whose reference stays empty.
        Assert.That(Draw(first), Is.EqualTo("Scene(Scene(Scene(Scene(none))))"));
    }

    [Test]
    public void ASceneThatPlaysItselfPlaysOneCopyOfItself()
    {
        Scene scene = CreateScene("self");
        AddElement(scene, new CountingSound(), 0);
        AddElement(scene, Plays(scene, scene), 1);

        Assert.That(Play(scene), Is.EqualTo(2), "The scene's own sound and the one in its copy.");
    }

    [Test]
    public void ASceneThatPlaysItselfSoundsTheSameInsideAnotherScene()
    {
        Scene inner = CreateScene("inner");
        AddElement(inner, new CountingSound(), 0);
        AddElement(inner, Plays(inner, inner), 1);
        Scene outer = CreateScene("outer");
        AddElement(outer, Plays(outer, inner), 0);

        Assert.That(Play(outer), Is.EqualTo(Play(inner)));
    }

    // A visualizer's sound is in no mix, so the visualizer reads its own scene as the scene plays, copy included.
    [Test]
    public void AVisualizerOfItsOwnSceneReadsTheSceneAsItPlays()
    {
        Scene scene = CreateScene("self");
        AddElement(scene, new CountingSound(), 0);
        AddElement(scene, Plays(scene, scene), 1);
        AddElement(scene, new AudioWaveformDrawable { Source = { Value = Plays(scene, scene) } }, 2);
        int played = Play(scene);

        CountingSound.Processed = 0;
        Draw(scene);

        Assert.That(CountingSound.Processed, Is.EqualTo(played));
    }

    private static MediaTime Seconds(double value) => MediaTime.FromSeconds(value);

    private Scene CreateScene(string name) =>
        new(100, 100, name)
        {
            Uri = new Uri(Path.Combine(_basePath, $"{name}.scene")),
            Duration = { Value = Seconds(10) },
        };

    private void AddElement(Scene scene, EngineObject obj, int zIndex) =>
        SceneDrawableTestHelpers.AddElement(scene, _basePath, obj, zIndex);

    private static SceneDrawable Shows(Scene holder, Scene target) =>
        new() { ReferencedScene = { Expression = SceneReferenceTestHelper.Create(holder, target) } };

    private static SceneSound Plays(Scene holder, Scene target) =>
        new() { ReferencedScene = { Expression = SceneReferenceTestHelper.Create(holder, target) } };

    // The objects the scene draws at 0.5 s, each scene reference with what it shows, or "none" where it shows nothing.
    private static string Draw(Scene scene)
    {
        using var compositor = new SceneCompositor(scene, TestFonts.RenderServices)
        {
            DisableResourceShare = true,
            ForceOriginalSource = true,
        };
        return Describe(compositor.EvaluateGraphics(Seconds(0.5)));
    }

    private static string Describe(CompositionFrame frame) =>
        string.Join(
            ", ",
            frame.Objects.Select(resource =>
                resource switch
                {
                    SceneDrawable.Resource { Frame: { } shown } => $"Scene({Describe(shown)})",
                    SceneDrawable.Resource => "Scene(none)",
                    RectShape.Resource => "Rect",
                    _ => resource.GetType().Name,
                }
            )
        );

    // How often the counting sounds are processed as the scene plays 0.1 s from 0.5 s.
    private static int Play(Scene scene)
    {
        CountingSound.Processed = 0;
        using var composer = new SceneComposer(
            scene,
            TestFonts.RenderServices,
            disableResourceShare: true,
            forceOriginalSource: true
        );
        using AudioBuffer? buffer = composer.Compose(new TimeRange(Seconds(0.5), Seconds(0.1)));
        return CountingSound.Processed;
    }
}
