using Beutl.Audio;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.ProjectSystem;

namespace Beutl.UnitTests.ProjectSystem;

[TestFixture]
public class SceneLayerSnapshotTests
{
    // A group is a portal, which both passes take, and a drawable, which only one does.
    [TestCase("video", true, false, false, ExpectedResult = true)]
    [TestCase("video", false, true, false, ExpectedResult = false)]
    [TestCase("sound", true, false, false, ExpectedResult = false)]
    [TestCase("sound", false, true, false, ExpectedResult = true)]
    [TestCase("both", true, false, false, ExpectedResult = false)]
    [TestCase("both", true, true, false, ExpectedResult = true)]
    [TestCase("group", true, false, false, ExpectedResult = true)]
    [TestCase("nothing", true, false, false, ExpectedResult = false)]
    [TestCase("video", false, false, true, ExpectedResult = true)]
    [TestCase("nothing", false, false, true, ExpectedResult = true)]
    [TestCase("video and disabled sound", true, false, false, ExpectedResult = true)]
    [TestCase("video and disabled sound", false, true, false, ExpectedResult = false)]
    public bool ALayerSkipsAnElementWhenNoPassTakesAnythingOfIt(
        string content, bool videoMuted, bool audioMuted, bool othersSoloed)
    {
        var scene = new Scene(100, 100, string.Empty);
        scene.Layers.Add(new TimelineLayer { IsVideoMuted = { Value = videoMuted }, IsAudioMuted = { Value = audioMuted } });
        if (othersSoloed) scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 1 }, IsSolo = { Value = true } });
        var element = new Element();
        if (content is "group") element.Objects.Add(new PortalObject());
        if (content is "group") element.Objects.Add(new DrawableGroup());
        if (content is "video" or "both" or "video and disabled sound") element.Objects.Add(new RectShape());
        if (content is "sound" or "both") element.Objects.Add(new SourceSound());
        if (content is "video and disabled sound") element.Objects.Add(new SourceSound { IsEnabled = { Value = false } });

        return SceneLayerSnapshot.Build(scene).ShouldSkip(element);
    }
}
