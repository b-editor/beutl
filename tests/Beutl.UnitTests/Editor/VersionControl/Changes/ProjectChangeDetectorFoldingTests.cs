using System.Globalization;
using Beutl.Animation;
using Beutl.Editor.VersionControl.Changes;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using static Beutl.UnitTests.Editor.VersionControl.Changes.ProjectChangeDetectorTesting;

namespace Beutl.UnitTests.Editor.VersionControl.Changes;

// Four or more changes of one kind to one property fold into a single item with a count.
[TestFixture]
public class ProjectChangeDetectorFoldingTests
{
    [TestCase(3)]
    [TestCase(4)]
    public void Key_frames_added_to_one_property_fold_from_four(int count)
    {
        (Element element, RectShape shape) = CreateElement();
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 0 } });
        shape.Width.SetKeyFrameAnimation(animation);
        byte[] before = ToBytes(element);
        for (int i = 1; i <= count; i++)
        {
            animation.KeyFrames.Add(
                new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(i) }, Value = { Value = i } }
            );
        }

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToBytes(element));

        // Items fold from four on.
        if (count < 4)
        {
            Assert.That(items, Has.Count.EqualTo(count));
            Assert.That(items.Select(item => item.Count), Is.All.EqualTo(1));
            Assert.That(items.Select(item => item.KeyFrameId), Is.All.Not.Null);
            return;
        }

        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.KeyFrameAdded));
            Assert.That(items[0].Title, Is.EqualTo(Strings.VersionChange_KeyFrameAdded));
            Assert.That(items[0].Count, Is.EqualTo(count));
            Assert.That(items[0].ObjectPath, Is.EqualTo(new[] { shape.Id.Value }));
            Assert.That(items[0].PropertyName, Is.EqualTo("Width"));
            // The element starts at 2 s; the earliest added key frame is at 1 s.
            Assert.That(items[0].Time, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(items[0].OldValue, Is.Null);
            Assert.That(items[0].NewValue, Is.Null);
            Assert.That(items[0].KeyFrameId, Is.Null);
        });
    }

    [Test]
    public void Markers_added_to_a_scene_fold_from_four()
    {
        var scene = new Scene(1920, 1080, "Main") { Uri = new Uri("file:///project/scene/main.scene") };
        byte[] before = ToBytes(CoreSerializer.SerializeToJsonObject(scene));
        for (int i = 4; i >= 1; i--)
        {
            scene.Markers.Add(new SceneMarker(MediaTime.FromSeconds(i), $"Cue {i}"));
        }

        ProjectChangeSet changes = Detect(
            new Dictionary<string, byte[]?> { [MainScene.ScenePath] = before },
            new Dictionary<string, byte[]?>
            {
                [MainScene.ScenePath] = ToBytes(CoreSerializer.SerializeToJsonObject(scene)),
            },
            MainScene
        );

        IReadOnlyList<ProjectChange> items = changes.Scenes.Single().SceneItems;
        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.MarkerAdded));
            Assert.That(items[0].Count, Is.EqualTo(4));
            Assert.That(items[0].Time, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(items[0].MarkerId, Is.Null);
            // Each marker's name is its own.
            Assert.That(items[0].Path, Is.Null);
        });
    }

    // A folded item shows one title for all, so children added under different names stay apart.
    [Test]
    public void Changes_named_differently_do_not_fold()
    {
        (Element element, RectShape shape) = CreateElement();
        var group = (FilterEffectGroup)shape.FilterEffect.Value!;
        byte[] before = ToBytes(element);
        FilterEffect[] effects = [new Blur(), new DropShadow(), new Bloom(), new Dilate()];
        foreach (FilterEffect effect in effects)
        {
            group.Children.Add(effect);
        }

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToBytes(element));

        Assert.That(
            items.Select(item => item.Title),
            Is.EqualTo(
                effects.Select(effect =>
                    string.Format(
                        CultureInfo.CurrentCulture,
                        Strings.VersionChange_AddedFormat,
                        TypeDisplayHelpers.GetLocalizedName(effect.GetType())
                    )
                )
            )
        );
    }
}
