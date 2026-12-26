using System.Text.Json.Nodes;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor.Services;

[TestFixture]
public class ElementObjectServiceTests
{
    private string _basePath = null!;
    private Element _element = null!;
    private HistoryHarness _harness = null!;
    private HistoryManager _history = null!;
    private ElementObjectService _service = null!;

    [SetUp]
    public void Setup()
    {
        _basePath = Path.Combine(Path.GetTempPath(), $"beutl_obj_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_basePath);

        _element = new Element
        {
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(2) },
            ZIndex = { Value = 0 },
            Uri = new Uri(Path.Combine(_basePath, $"{Guid.NewGuid():N}.belm")),
        };
        _harness = new HistoryHarness(_element);
        _history = _harness.History;
        _service = new ElementObjectService(_history);
    }

    [TearDown]
    public void TearDown()
    {
        _harness.Dispose();
        if (Directory.Exists(_basePath))
            Directory.Delete(_basePath, recursive: true);
    }

    [SuppressResourceClassGeneration]
    private sealed class TestEngineObject : EngineObject;

    // A fallback that makes recovery keep its element's file: the one that stands in for a Beutl 1.x node tree.
    // A fallback for a missing type does not, since saving writes back what it kept.
    private static FallbackEngineObject CreateBlocker() => RecoveryBlockers.CreateUnmigratedObject();

    [SuppressResourceClassGeneration]
    private sealed class FallbackContainer : EngineObject
    {
        public FallbackContainer()
        {
            ScanProperties<FallbackContainer>();
        }

        public IExpressionProperty<EngineObject?> Child { get; } = Property.CreateExpression<EngineObject?>();
    }

    // Takes obj out of the element by removing it or by pasting a new object over it, and returns whether it did.
    private bool RemoveOrPasteOver(string operation, EngineObject obj) =>
        operation switch
        {
            "Remove" => _service.Remove(_element, obj),
            "PasteOver" => _service.PasteOver(
                _element,
                _element.Objects.IndexOf(obj),
                CoreSerializer.SerializeToJsonString(new TestEngineObject())
            ) == ObjectPasteOutcome.Pasted,
            _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null),
        };

    [Test]
    public void Constructor_NullHistoryManager_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new ElementObjectService(null!));
    }

    [Test]
    public void Add_AppendsAndCommits()
    {
        var obj = new TestEngineObject();
        int before = _history.UndoCount;

        _service.Add(_element, obj);

        Assert.Multiple(() =>
        {
            Assert.That(_element.Objects, Does.Contain(obj));
            Assert.That(_element.Objects[^1], Is.SameAs(obj));
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
        });
    }

    [Test]
    public void Add_ANewDrawable_StartsWithItsTransforms()
    {
        var shape = new RectShape();

        _service.Add(_element, shape);

        Assert.That(((TransformGroup)shape.Transform.Value!).Children, Has.Count.EqualTo(3));
    }

    [Test]
    public void InsertAt_ANewDrawable_StartsWithItsTransforms()
    {
        var shape = new RectShape();

        _service.InsertAt(_element, 0, shape);

        Assert.That(((TransformGroup)shape.Transform.Value!).Children, Has.Count.EqualTo(3));
    }

    [Test]
    public void InsertAt_ClampsIndexAboveCount()
    {
        _service.Add(_element, new TestEngineObject());
        _service.Add(_element, new TestEngineObject());
        var inserted = new TestEngineObject();
        int before = _history.UndoCount;

        // Out-of-range index (drop at list bottom) must clamp to Count, not throw.
        _service.InsertAt(_element, 99, inserted);

        Assert.Multiple(() =>
        {
            Assert.That(_element.Objects[^1], Is.SameAs(inserted));
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
        });
    }

    [Test]
    public void Remove_NotPresent_NoCommit()
    {
        var stray = new TestEngineObject();
        int before = _history.UndoCount;

        bool removed = _service.Remove(_element, stray);

        Assert.Multiple(() =>
        {
            Assert.That(removed, Is.False);
            Assert.That(_history.UndoCount, Is.EqualTo(before));
        });
    }

    [Test]
    public void Remove_Present_RemovesAndCommits()
    {
        var obj = new TestEngineObject();
        _service.Add(_element, obj);
        int before = _history.UndoCount;

        bool removed = _service.Remove(_element, obj);

        Assert.Multiple(() =>
        {
            Assert.That(removed, Is.True);
            Assert.That(_element.Objects, Does.Not.Contain(obj));
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
        });
    }

    [TestCase("Remove")]
    [TestCase("PasteOver")]
    public void RemoveOrPasteOver_LastFallback_UndoRestoresPersistenceSuppressionAndPreservesSidecar(string operation)
    {
        var fallback = CreateBlocker();
        _service.Add(_element, fallback);
        byte[] originalBytes = "{ preserved fallback bytes"u8.ToArray();
        File.WriteAllBytes(_element.Uri!.LocalPath, originalBytes);
        var suppression = new SuppressedStorageSource(originalBytes, _element.Uri);
        _element.SuppressedStorageSource = suppression;

        bool done = RemoveOrPasteOver(operation, fallback);
        bool undone = _history.Undo();
        CoreSerializer.StoreToUri(_element, _element.Uri);

        Assert.Multiple(() =>
        {
            Assert.That(done, Is.True);
            Assert.That(undone, Is.True);
            Assert.That(_element.Objects.Single(), Is.SameAs(fallback));
            Assert.That(_element.SuppressedStorageSource, Is.SameAs(suppression));
            Assert.That(File.ReadAllBytes(_element.Uri.LocalPath), Is.EqualTo(originalBytes));
        });
    }

    [TestCase("Remove")]
    [TestCase("PasteOver")]
    public void RemoveOrPasteOver_ContainerWithLastNestedFallback_KeepsSuppressionUntilContainerGoes(string operation)
    {
        var container = new FallbackContainer { Child = { Value = CreateBlocker() } };
        var other = new TestEngineObject();
        _service.Add(_element, container);
        _service.Add(_element, other);
        var suppression = new SuppressedStorageSource([], _element.Uri!);
        _element.SuppressedStorageSource = suppression;

        // The protected element is read-only: removing or replacing an object that holds nothing unavailable
        // is refused instead of being accepted and then dropped by the save.
        bool doneOnOther = RemoveOrPasteOver(operation, other);
        Assert.Multiple(() =>
        {
            Assert.That(doneOnOther, Is.False);
            Assert.That(_element.Objects, Is.EqualTo(new EngineObject[] { container, other }));
            Assert.That(_element.SuppressedStorageSource, Is.SameAs(suppression));
        });

        bool done = RemoveOrPasteOver(operation, container);

        Assert.Multiple(() =>
        {
            Assert.That(done, Is.True);
            Assert.That(_element.SuppressedStorageSource, Is.Null);
        });
    }

    [Test]
    public void Remove_LastFallbackAfterRehome_UndoRestoresRehomedSidecar()
    {
        var fallback = CreateBlocker();
        _service.Add(_element, fallback);
        byte[] originalBytes = "{ preserved fallback bytes"u8.ToArray();
        File.WriteAllBytes(_element.Uri!.LocalPath, originalBytes);
        var suppression = new SuppressedStorageSource(originalBytes, _element.Uri);
        _element.SuppressedStorageSource = suppression;
        var rehomedUri = new Uri(Path.Combine(_basePath, "save-as", "element.belm"));
        CoreSerializer.StoreToUri(_element, rehomedUri);

        bool removed = _service.Remove(_element, fallback);
        CoreSerializer.StoreToUri(_element, _element.Uri!);
        byte[] repairedBytes = File.ReadAllBytes(rehomedUri.LocalPath);
        bool undone = _history.Undo();
        CoreSerializer.StoreToUri(_element, _element.Uri!);

        Assert.Multiple(() =>
        {
            Assert.That(removed, Is.True);
            Assert.That(repairedBytes, Is.Not.EqualTo(originalBytes));
            Assert.That(undone, Is.True);
            Assert.That(_element.Objects.Single(), Is.SameAs(fallback));
            Assert.That(_element.SuppressedStorageSource, Is.SameAs(suppression));
            Assert.That(File.ReadAllBytes(rehomedUri.LocalPath), Is.EqualTo(originalBytes));
        });
    }

    [Test]
    public void Remove_LastFallback_UndoRecreatesDeletedSidecarAndDirectory()
    {
        var fallback = CreateBlocker();
        _service.Add(_element, fallback);
        byte[] originalBytes = "{ preserved fallback bytes"u8.ToArray();
        File.WriteAllBytes(_element.Uri!.LocalPath, originalBytes);
        var suppression = new SuppressedStorageSource(originalBytes, _element.Uri);
        _element.SuppressedStorageSource = suppression;

        bool removed = _service.Remove(_element, fallback);
        CoreSerializer.StoreToUri(_element, _element.Uri);
        Directory.Delete(_basePath, recursive: true);
        bool undone = _history.Undo();
        CoreSerializer.StoreToUri(_element, _element.Uri);

        Assert.Multiple(() =>
        {
            Assert.That(removed, Is.True);
            Assert.That(undone, Is.True);
            Assert.That(_element.Objects.Single(), Is.SameAs(fallback));
            Assert.That(_element.SuppressedStorageSource, Is.SameAs(suppression));
            Assert.That(File.ReadAllBytes(_element.Uri.LocalPath), Is.EqualTo(originalBytes));
        });
    }

    [TestCase("Remove")]
    [TestCase("PasteOver")]
    public void RemoveOrPasteOver_WhenAnotherFallbackRemains_KeepsPersistenceSuppression(string operation)
    {
        var first = CreateBlocker();
        var second = CreateBlocker();
        _service.Add(_element, first);
        _service.Add(_element, second);
        var suppression = new SuppressedStorageSource([], _element.Uri!);
        _element.SuppressedStorageSource = suppression;

        bool done = RemoveOrPasteOver(operation, first);

        Assert.Multiple(() =>
        {
            Assert.That(done, Is.True);
            Assert.That(_element.Objects, Does.Not.Contain(first));
            Assert.That(_element.Objects, Does.Contain(second));
            Assert.That(_element.SuppressedStorageSource, Is.SameAs(suppression));
        });
    }

    [Test]
    public void Move_SameIndex_NoOp()
    {
        _service.Add(_element, new TestEngineObject());
        int before = _history.UndoCount;

        bool moved = _service.Move(_element, 0, 0);

        Assert.Multiple(() =>
        {
            Assert.That(moved, Is.False);
            Assert.That(_history.UndoCount, Is.EqualTo(before));
        });
    }

    [Test]
    public void Move_DifferentIndices_ReordersAndCommits()
    {
        var a = new TestEngineObject();
        var b = new TestEngineObject();
        _service.Add(_element, a);
        _service.Add(_element, b);
        int before = _history.UndoCount;

        bool moved = _service.Move(_element, 0, 1);

        Assert.Multiple(() =>
        {
            Assert.That(moved, Is.True);
            Assert.That(_element.Objects[0], Is.SameAs(b));
            Assert.That(_element.Objects[1], Is.SameAs(a));
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
        });
    }

    [Test]
    public void PasteOver_InvalidJson_ReturnsInvalidJson_NoCommit()
    {
        _service.Add(_element, new TestEngineObject());
        int before = _history.UndoCount;

        ObjectPasteOutcome outcome = _service.PasteOver(_element, 0, "not json");

        Assert.Multiple(() =>
        {
            Assert.That(outcome, Is.EqualTo(ObjectPasteOutcome.InvalidJson));
            Assert.That(_history.UndoCount, Is.EqualTo(before));
        });
    }

    [Test]
    public void PasteOver_MissingType_ReturnsMissingType_NoCommit()
    {
        _service.Add(_element, new TestEngineObject());
        int before = _history.UndoCount;

        ObjectPasteOutcome outcome = _service.PasteOver(_element, 0, "{}");

        Assert.Multiple(() =>
        {
            Assert.That(outcome, Is.EqualTo(ObjectPasteOutcome.MissingType));
            Assert.That(_history.UndoCount, Is.EqualTo(before));
        });
    }

    [Test]
    public void PasteOver_ValidJson_ReplacesAndCommits()
    {
        var original = new TestEngineObject();
        _service.Add(_element, original);
        // Serialize a fresh instance with the proper $type discriminator.
        string json = CoreSerializer.SerializeToJsonString(new TestEngineObject());
        int before = _history.UndoCount;

        ObjectPasteOutcome outcome = _service.PasteOver(_element, 0, json);

        Assert.Multiple(() =>
        {
            Assert.That(outcome, Is.EqualTo(ObjectPasteOutcome.Pasted));
            Assert.That(_element.Objects[0], Is.Not.SameAs(original));
            Assert.That(_element.Objects[0], Is.InstanceOf<TestEngineObject>());
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
        });
    }

    [Test]
    public void PasteOver_StaleNonFallbackIncidentFlagWithoutLiveMarker_ResumesPersistence()
    {
        _service.Add(_element, CreateBlocker());
        byte[] originalBytes = "{ preserved lossy bytes"u8.ToArray();
        File.WriteAllBytes(_element.Uri!.LocalPath, originalBytes);
        var suppression = new SuppressedStorageSource(originalBytes, _element.Uri, true);
        _element.SuppressedStorageSource = suppression;
        string json = CoreSerializer.SerializeToJsonString(new TestEngineObject());

        ObjectPasteOutcome outcome = _service.PasteOver(_element, 0, json);
        CoreSerializer.StoreToUri(_element, _element.Uri);

        Assert.Multiple(() =>
        {
            Assert.That(outcome, Is.EqualTo(ObjectPasteOutcome.Pasted));
            Assert.That(_element.SuppressedStorageSource, Is.Null);
            Assert.That(File.ReadAllBytes(_element.Uri.LocalPath), Is.Not.EqualTo(originalBytes));
        });
    }

    // A fallback read from JSON saves turning it off. One given JSON it never read saves that JSON as it is, so the
    // change would be lost on save.
    [Test]
    public void SetEnabled_OnAFallback_IsSavedUnlessItSavesItsJsonAsItIs()
    {
        var json = new JsonObject { ["$type"] = "[Missing.Plugin]Missing.Namespace:MissingObject" };
        var missing = (FallbackEngineObject)CoreSerializer.DeserializeFromJsonObject(json, typeof(EngineObject));
        var unread = new FallbackEngineObject { Json = (JsonObject)json.DeepClone() };
        _service.Add(_element, missing);
        _service.Add(_element, unread);
        int before = _history.UndoCount;

        bool toggledMissing = _service.SetEnabled(missing, false);
        bool toggledUnread = _service.SetEnabled(unread, false);

        Assert.Multiple(() =>
        {
            Assert.That(toggledMissing, Is.True);
            Assert.That(
                CoreSerializer.SerializeToJsonObject(missing)[nameof(EngineObject.IsEnabled)]!.GetValue<bool>(),
                Is.False
            );
            Assert.That(toggledUnread, Is.False);
            Assert.That(unread.IsEnabled.Value, Is.True);
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
        });
    }

    [Test]
    public void SetEnabled_NoChange_NoCommit()
    {
        var obj = new TestEngineObject { IsEnabled = { Value = true } };
        _service.Add(_element, obj);
        int before = _history.UndoCount;

        bool changed = _service.SetEnabled(obj, true);

        Assert.Multiple(() =>
        {
            Assert.That(changed, Is.False);
            Assert.That(_history.UndoCount, Is.EqualTo(before));
        });
    }

    [Test]
    public void SetEnabled_DifferentValue_CommitsOnce()
    {
        var obj = new TestEngineObject { IsEnabled = { Value = true } };
        _service.Add(_element, obj);
        int before = _history.UndoCount;

        bool changed = _service.SetEnabled(obj, false);

        Assert.Multiple(() =>
        {
            Assert.That(changed, Is.True);
            Assert.That(obj.IsEnabled.Value, Is.False);
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void LockedElement_ObjectMutationsAreIgnoredWithoutHistory(bool lockLayer)
    {
        var first = new TestEngineObject();
        var second = new TestEngineObject();
        _service.Add(_element, first);
        _service.Add(_element, second);
        var scene = new Scene();
        scene.Children.Add(_element);
        var layer = new TimelineLayer { ZIndex = { Value = _element.ZIndex.Value }, IsLocked = { Value = lockLayer } };
        scene.Layers.Add(layer);
        _element.IsLocked.Value = !lockLayer;
        int before = _history.UndoCount;
        string json = CoreSerializer.SerializeToJsonObject(new TestEngineObject()).ToJsonString();

        _service.Add(_element, new TestEngineObject());
        _service.InsertAt(_element, 0, new TestEngineObject());
        bool removed = _service.Remove(_element, first);
        bool moved = _service.Move(_element, 0, 1);
        bool toggled = _service.SetEnabled(first, false);
        ObjectPasteOutcome pasted = _service.PasteOver(_element, 0, json);

        Assert.Multiple(() =>
        {
            Assert.That(scene.IsElementLocked(_element), Is.True);
            Assert.That(_element.Objects, Is.EqualTo(new[] { first, second }));
            Assert.That(first.IsEnabled.Value, Is.True);
            Assert.That(removed || moved || toggled, Is.False);
            Assert.That(pasted, Is.EqualTo(ObjectPasteOutcome.NotEditable));
            Assert.That(_history.UndoCount, Is.EqualTo(before));
        });

        _element.IsLocked.Value = false;
        layer.IsLocked.Value = false;
        Assert.That(_service.SetEnabled(first, false), Is.True);
        Assert.That(first.IsEnabled.Value, Is.False);
        Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
    }
}
