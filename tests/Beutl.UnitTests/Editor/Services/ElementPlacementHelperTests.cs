using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor.Services;

[TestFixture]
public class ElementPlacementHelperTests
{
    private static readonly HashSet<int> s_noLocks = [];
    private static readonly HashSet<int> s_oneRow = [0];

    private static Element Clip(double start, double length, int layer) => new()
    {
        Start = { Value = MediaTime.FromSeconds(start) },
        Length = { Value = MediaTime.FromSeconds(length) },
        ZIndex = { Value = layer },
    };

    private static MediaTime Frames(Scene scene, int frames)
        => new(SceneTimeRangeService.GetFrameDuration(scene).Flicks * frames);

    [Test]
    public void FindFreeAnchor_FreeClickedSlot_IsTheAnchor()
    {
        var scene = new Scene();
        scene.Children.Add(Clip(0, 1, 0));

        var anchor = ElementPlacementHelper.FindFreeAnchor(
            scene, TimeRange.FromSeconds(1), s_oneRow, s_noLocks, MediaTime.FromSeconds(1), 0);

        Assert.That(anchor, Is.EqualTo((MediaTime.FromSeconds(1), 0)));
    }

    [Test]
    public void FindFreeAnchor_OccupiedSlot_SpiralsToTheNearestFreeOne()
    {
        var scene = new Scene();
        scene.Children.Add(Clip(0, 10, 0));

        var anchor = ElementPlacementHelper.FindFreeAnchor(
            scene, TimeRange.FromSeconds(1), s_oneRow, s_noLocks, MediaTime.FromSeconds(5), 0);

        // One frame right is still on the clip; the turn down reaches the empty layer below.
        Assert.That(anchor, Is.EqualTo((MediaTime.FromSeconds(5) + Frames(scene, 1), 1)));
    }

    [Test]
    public void FindFreeLayer_IsTheFirstWithRoomForAllOfThem()
    {
        var scene = new Scene();
        Element[] pair = [Clip(0, 1, 0), Clip(0, 1, 2)];
        scene.Children.AddRange([.. pair, Clip(0, 1, 5)]);
        Assert.That(ElementPlacementHelper.FindFreeLayer(scene, pair, 3), Is.EqualTo(4));
    }

    // A group can have rows without an end, and a locked one takes nothing in.
    [Test]
    public void FindFreeLayer_GivesUpInALockedGroupWithoutAnEnd()
    {
        using var timeline = new GroupTestTimeline($"clip@0 0-1, group@1+{int.MaxValue} 0-1");
        timeline["group"].IsLocked.Value = true;
        Assert.That(ElementPlacementHelper.FindFreeLayer(timeline.Scene, [timeline["clip"]], 1), Is.Null);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void FindUnlockedLayerDelta_GivesUpWhenNoUnlockedLayerIsLeft(bool keepsArrangement)
    {
        using var timeline = new GroupTestTimeline($"endless@0+{int.MaxValue} 0-1, near@0+{int.MaxValue - 1} 2-3");
        timeline["endless"].IsLocked.Value = true;
        timeline["near"].IsLocked.Value = true;
        Scene scene = timeline.Scene;
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 1 }, IsLocked = { Value = true } });

        Assert.Multiple(() =>
        {
            Assert.That(ElementPlacementHelper.SkipLockedLayers(scene, 1, TimeRange.FromSeconds(1)), Is.Null);
            Assert.That(ElementPlacementHelper.FindUnlockedLayerDelta(scene, [Clip(0, 1, 2)], keepsArrangement), Is.Null);
            Assert.That(ElementPlacementHelper.FindUnlockedLayerDelta(scene, [Clip(2, 1, 2)], keepsArrangement), Is.EqualTo(int.MaxValue - 2));
            // Only one layer is left for two.
            Assert.That(ElementPlacementHelper.FindUnlockedLayerDelta(scene, [Clip(2, 1, 2), Clip(2, 1, 3)], keepsArrangement), Is.Null);
        });

        scene.Children.Add(Clip(2, 1, int.MaxValue));
        Assert.That(ElementPlacementHelper.FindUnlockedLayerDelta(scene, [Clip(2, 1, 2)], keepsArrangement), Is.Null);

        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = int.MaxValue }, IsLocked = { Value = true } });
        Assert.That(ElementPlacementHelper.FindUnlockedLayerDelta(scene, [Clip(2, 1, 2)], keepsArrangement), Is.Null);
    }

    [TestCase("a@0 0-1, b@2 0-1", "a b", 3)]
    [TestCase("g@0+10 0-1, a@1 0-1", "g a", 11)]
    [TestCase("g@0+10 0-1, inner@1+20 0-1", "g inner", 22)]
    [TestCase("g@0+5 0-1, other@9 0-1", "g", 10)]
    [TestCase("g@0+5 0-1, other@9 2-3", "g", 6)]
    [TestCase("g@0+5 0-1, other@9+4 0-1", "g", 14)]
    [TestCase("a@0 0-1, other@7+20 2-3, g@5+1 2-3", "a g", 23)]
    [TestCase("outer@0+30 0-1, g@1+5 0-1, a@2 0-1", "g a", 7)]
    [TestCase("outer@0+30 0-1, g@1+5 0-1, other@9 0-1", "g", 10)]
    public void FindLayerBesideSources_KeepsTheRowsOfGroups(string elements, string sources, int expected)
    {
        using var timeline = new GroupTestTimeline(elements);
        Assert.That(ElementPlacementHelper.FindLayerBesideSources(timeline.Scene, timeline[sources.Split(' ')]), Is.EqualTo(expected));
    }

    [Test]
    public void FindLayerBesideSources_GivesUpWhenNoLayerIsLeft()
    {
        using var timeline = new GroupTestTimeline($"g@0+{int.MaxValue} 0-1, h@1+{int.MaxValue - 10} 2-3, k@2+5 4-5, other@5+{int.MaxValue} 4-5");
        Assert.Multiple(() =>
        {
            Assert.That(ElementPlacementHelper.FindLayerBesideSources(timeline.Scene, [timeline["g"]]), Is.Null);
            Assert.That(ElementPlacementHelper.FindLayerBesideSources(timeline.Scene, [timeline["h"]]), Is.Null);
            Assert.That(ElementPlacementHelper.FindLayerBesideSources(timeline.Scene, [timeline["k"]]), Is.Null);
        });
    }

    [Test]
    public void FindFreeAnchor_SparseRows_OnlySeeTheLayersTheyLandOn()
    {
        var scene = new Scene();
        scene.Children.Add(Clip(0, 10, 1));
        HashSet<int> sparse = [0, 2];

        Assert.That(ElementPlacementHelper.FindFreeAnchor(
                scene, TimeRange.FromSeconds(1), sparse, s_noLocks, MediaTime.FromSeconds(5), 0),
            Is.EqualTo((MediaTime.FromSeconds(5), 0)));

        scene.Children.Add(Clip(0, 10, 2));
        Assert.That(ElementPlacementHelper.FindFreeAnchor(
                scene, TimeRange.FromSeconds(1), sparse, s_noLocks, MediaTime.FromSeconds(5), 0),
            Is.Not.EqualTo((MediaTime.FromSeconds(5), 0)));
    }

    [Test]
    public void FindFreeAnchor_EmptyClipInsideTheSlot_OccupiesIt()
    {
        var scene = new Scene();
        scene.Children.Add(Clip(5.5, 0, 0));

        Assert.That(ElementPlacementHelper.FindFreeAnchor(
                scene, TimeRange.FromSeconds(1), s_oneRow, s_noLocks, MediaTime.FromSeconds(5), 0),
            Is.Not.EqualTo((MediaTime.FromSeconds(5), 0)));
    }

    [Test]
    public void FindFreeAnchor_ExhaustedSearch_DoesNotWalkTheElements()
    {
        var scene = new Scene();
        for (int i = 0; i < 100; i++) scene.Children.Add(Clip(i, 1, 0));
        HashSet<int> everyLayer = [.. Enumerable.Range(1, 2000)];
        _ = scene.ElementIndex;
        int walks = 0;
        ((ListProperty<Element>)scene.Children).BeforeAccess = () => walks++;

        var anchor = ElementPlacementHelper.FindFreeAnchor(
            scene, TimeRange.FromSeconds(1), s_oneRow, everyLayer, MediaTime.FromSeconds(50), 0);

        Assert.Multiple(() =>
        {
            Assert.That(anchor, Is.Null);
            Assert.That(walks, Is.Zero);
        });
    }

    [Test]
    public void AddChild_ZIndexHandling_TakesTheNearestFreeUnlockedLayerWithoutWalkingPerLayer()
    {
        var scene = new Scene();
        for (int layer = 0; layer < 50; layer++)
        {
            // Layer 30 is free but locked, and 40 is free.
            if (layer is not (30 or 40)) scene.Children.Add(Clip(0, 10, layer));
        }

        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 30 }, IsLocked = { Value = true } });
        _ = scene.ElementIndex;
        int walks = 0;
        ((ListProperty<Element>)scene.Children).BeforeAccess = () => walks++;

        Element added = Clip(5, 1, 25);
        scene.AddChild(added, ElementOverlapHandling.ZIndex, true);

        Assert.Multiple(() =>
        {
            Assert.That(added.ZIndex.Value, Is.EqualTo(40));
            Assert.That(walks, Is.LessThan(10));
        });
    }

    [Test]
    public void AddChild_AddingInABatch_KeepsTheIndex()
    {
        var scene = new Scene();
        scene.Children.Add(Clip(0, 1, 0));
        SceneElementIndex index = scene.ElementIndex;

        for (int i = 1; i < 50; i++) scene.AddChild(Clip(i, 1, 0), ElementOverlapHandling.Auto, true);

        Assert.Multiple(() =>
        {
            Assert.That(scene.ElementIndex, Is.SameAs(index));
            Assert.That(scene.Children.Select(e => e.ZIndex.Value), Has.All.Zero);
            Assert.That(index.Intersects(0, TimeRange.FromSeconds(49, 1)), Is.True);
        });
    }
}
