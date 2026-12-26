using Beutl.Audio;
using Beutl.Configuration;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.TestInfrastructure;
using static Beutl.UnitTests.TestInfrastructure.TrimTestMedia;

namespace Beutl.UnitTests.Editor.Services;

[TestFixture]
[NonParallelizable]
public class PortalResizeTests
{
    private readonly DecoderRegistry _decoders = TestMediaHelper.CreateRegistry();

    [SetUp]
    public void InitializeConfiguration() => _testConfiguration = new();

    private GlobalConfiguration _testConfiguration = new();

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    public void Portal_HasNoOriginalDurationOrMaximumLength(int providers)
    {
        using var harness = new SceneHistoryHarness("beutl_portal_resize");
        Element element = AddPortal(harness, providers);

        Assert.Multiple(() =>
        {
            Assert.That(
                SlippableMedia.CreateResizeConstraints(element, decoders: _decoders).GetMaximumDuration(),
                Is.Null
            );
            Assert.That(SlippableMedia.HasOriginalDuration(element, decoders: _decoders), Is.False);
            Assert.That(SlippableMedia.GetOriginalDuration(element, decoders: _decoders), Is.Null);
        });
    }

    [TestCase(true, 1d, 4d)]
    [TestCase(true, 3d, 2d)]
    [TestCase(false, 2d, 5d)]
    [TestCase(false, 2d, 1d)]
    public void CountTen_PreviewCommitAndUndoPreserveRequestedEdges(bool leftEdge, double start, double length)
    {
        using var clamp = new ClampResizeToOriginalLengthScope(_testConfiguration.EditorConfig, true);
        using var harness = new SceneHistoryHarness("beutl_portal_resize");
        Element element = AddPortal(harness, 2);
        var constraints = SlippableMedia.CreateResizeConstraints(element, decoders: _decoders);
        Assert.That(
            leftEdge ? constraints.ClampStart(Seconds(start)) : constraints.ClampLength(Seconds(length)),
            Is.EqualTo(Seconds(leftEdge ? start : length))
        );

        new ElementResizeService(harness.History, _testConfiguration.EditorConfig, decoders: _decoders).Resize(
            harness.Scene,
            [new(element, Seconds(start), Seconds(length), 0)]
        );
        Assert.Multiple(() =>
        {
            Assert.That(element.Start.Value, Is.EqualTo(Seconds(start)));
            Assert.That(element.Length.Value, Is.EqualTo(Seconds(length)));
            Assert.That(harness.Scene.Children.Skip(1).Select(child => child.Length.Value), Is.All.EqualTo(Seconds(3)));
        });
        harness.History.Undo();
        Assert.Multiple(() =>
        {
            Assert.That(element.Start.Value, Is.EqualTo(Seconds(2)));
            Assert.That(element.Length.Value, Is.EqualTo(Seconds(3)));
        });
    }

    [TestCase("SourceVideo", 0, false)]
    [TestCase("SourceVideo", 8, false)]
    [TestCase("SourceSound", 0, false)]
    [TestCase("SourceSound", 0, true)]
    public void LocalMedia_KeepsItsOwnDurationLimit(string mediaType, int disabledControllers, bool soundGroup)
    {
        using var clamp = new ClampResizeToOriginalLengthScope(_testConfiguration.EditorConfig, true);
        using var harness = new SceneHistoryHarness("beutl_portal_resize");
        Element element = AddPortal(harness, 2);
        var (_, offset) = AddMedia(element, mediaType, speed: 200, offsetSeconds: 1, durationSeconds: 6);
        if (soundGroup)
            element.Objects.Add(new SoundGroup());
        for (int i = 0; i < disabledControllers; i++)
            element.Objects.Add(new DrawableTimeController { IsEnabled = { Value = false } });
        Assert.That(SlippableMedia.GetOriginalDuration(element, decoders: _decoders), Is.EqualTo(Seconds(2.5)));

        new ElementResizeService(harness.History, _testConfiguration.EditorConfig, decoders: _decoders).Resize(
            harness.Scene,
            [new(element, Seconds(2), Seconds(5), 0)]
        );
        Assert.Multiple(() =>
        {
            Assert.That(
                element.Length.Value,
                Is.EqualTo(Seconds(3)),
                "An existing overrun can shrink but must not grow."
            );
            Assert.That(offset.Value, Is.EqualTo(Seconds(1)));
        });
        IElementResizeService resize = new ElementResizeService(
            harness.History,
            _testConfiguration.EditorConfig,
            decoders: _decoders
        );
        Assert.That(resize.ResizeToOriginalDuration(harness.Scene, element), Is.True);
        Assert.That(element.Length.Value, Is.EqualTo(Seconds(2.5)));
    }

    [TestCase(false, false, 200)]
    [TestCase(true, false, 200)]
    [TestCase(false, true, 50)]
    [TestCase(true, true, 50)]
    public void Controller_OnlyHasAFixedDurationWhenItsLocalInputIsKnown(
        bool localBeforePortal,
        bool soundGroup,
        float speed
    )
    {
        using var harness = new SceneHistoryHarness("beutl_portal_resize");
        Element element = AddPortal(harness, 2);
        if (soundGroup)
            element.Objects.Add(new SoundGroup());
        var video = CreateVideo(6);
        element.Objects.Insert(localBeforePortal ? 0 : element.Objects.Count, video);
        element.Objects.Add(new DrawableTimeController { Speed = { Value = speed } });
        foreach (Element provider in harness.Scene.Children.Where(child => child != element))
            provider.Length.Value = Seconds(1);
        using var compositor = CreateCompositor(harness.Scene);
        var before = compositor
            .EvaluateGraphics(Seconds(2.5))
            .Objects.OfType<DrawableTimeController.Resource>()
            .Single();
        Assert.That(ReferenceEquals(before.Target!.GetOriginal(), video), Is.EqualTo(localBeforePortal));
        var after = compositor
            .EvaluateGraphics(Seconds(3.5))
            .Objects.OfType<DrawableTimeController.Resource>()
            .Single();
        Assert.That(after.Target!.GetOriginal(), Is.SameAs(video));

        var constraints = SlippableMedia.CreateResizeConstraints(element, decoders: _decoders);
        MediaTime? duration = localBeforePortal ? Seconds(600 / speed) : null;
        Assert.That(constraints.GetMaximumDuration(), Is.EqualTo(duration));
        Assert.That(SlippableMedia.GetOriginalDuration(element, decoders: _decoders), Is.EqualTo(duration));
        Assert.That(constraints.ClampLength(Seconds(14)), Is.EqualTo(duration ?? Seconds(14)));
        Assert.That(video.OffsetPosition.Value, Is.EqualTo(MediaTime.Zero));
    }

    [TestCase(false, 1)]
    [TestCase(true, 1)]
    [TestCase(false, 2)]
    [TestCase(true, 2)]
    public void Controller_PreservesLimitsForUnconsumedLocalVideo(bool videoInputs, int controllers)
    {
        using var clamp = new ClampResizeToOriginalLengthScope(_testConfiguration.EditorConfig, true);
        using var harness = new SceneHistoryHarness("beutl_portal_resize");
        Element element = AddPortal(harness, 2);
        element.Length.Value = Seconds(0.5);
        foreach (Element provider in harness.Scene.Children.Where(child => child != element))
            provider.Length.Value = Seconds(0.25);
        for (int i = 0; i < controllers; i++)
            element.Objects.Add(videoInputs ? CreateVideo(10) : new RectShape());
        var video = CreateVideo(1);
        element.Objects.Add(video);
        for (int i = 0; i < controllers; i++)
            element.Objects.Add(new DrawableTimeController { Speed = { Value = 200 } });

        using var compositor = CreateCompositor(harness.Scene);
        foreach (double time in new[] { 2.1, 2.4 })
        {
            var objects = compositor.EvaluateGraphics(Seconds(time)).Objects;
            Assert.That(
                objects.OfType<SourceVideo.Resource>().Any(resource => ReferenceEquals(resource.GetOriginal(), video)),
                Is.True
            );
            Assert.That(
                objects
                    .OfType<DrawableTimeController.Resource>()
                    .All(resource => !ReferenceEquals(resource.Target?.GetOriginal(), video)),
                Is.True
            );
        }

        var constraints = SlippableMedia.CreateResizeConstraints(element, decoders: _decoders);
        Assert.Multiple(() =>
        {
            Assert.That(SlippableMedia.GetOriginalDuration(element, decoders: _decoders), Is.EqualTo(Seconds(1)));
            Assert.That(constraints.GetMaximumDuration(), Is.EqualTo(Seconds(1)));
            Assert.That(constraints.ClampLength(Seconds(2)), Is.EqualTo(Seconds(1)));
            Assert.That(constraints.ClampStart(Seconds(1)), Is.EqualTo(Seconds(1.5)));
            Assert.That(constraints.ClampLength(Seconds(0.75)), Is.EqualTo(Seconds(0.75)));
        });
        harness.History.Commit();
        foreach (bool leftEdge in new[] { false, true })
        {
            new ElementResizeService(harness.History, _testConfiguration.EditorConfig, decoders: _decoders).Resize(
                harness.Scene,
                [new(element, Seconds(leftEdge ? 1 : 2), Seconds(leftEdge ? 1.5 : 2), 0)]
            );
            Assert.That(element.Start.Value, Is.EqualTo(Seconds(leftEdge ? 1.5 : 2)));
            Assert.That(element.Length.Value, Is.EqualTo(Seconds(1)));
            harness.History.Undo();
            Assert.That(element.Start.Value, Is.EqualTo(Seconds(2)));
            Assert.That(element.Length.Value, Is.EqualTo(Seconds(0.5)));
        }
    }

    private static Element AddPortal(SceneHistoryHarness harness, int providers)
    {
        Element element = harness.AddElement(Seconds(2), Seconds(3));
        element.Objects.Add(new PortalObject { Count = { Value = 10 } });
        for (int i = 0; i < providers; i++)
            harness.AddElement(Seconds(2), Seconds(3), i + 1).Objects.Add(new RectShape());
        return element;
    }
}
