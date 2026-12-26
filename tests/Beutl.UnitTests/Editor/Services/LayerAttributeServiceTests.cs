using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor.Services;

[TestFixture]
public class LayerAttributeServiceTests
{
    private SceneHistoryHarness _harness = null!;
    private Scene _scene = null!;
    private HistoryManager _history = null!;
    private LayerAttributeService _service = null!;

    [SetUp]
    public void Setup()
    {
        _harness = new SceneHistoryHarness("beutl_lattr");
        _scene = _harness.Scene;
        _history = _harness.History;
        _service = new LayerAttributeService(_history);
    }

    [TearDown]
    public void TearDown()
    {
        _harness.Dispose();
    }

    private bool SetFlag(string flag, int zIndex, bool value)
    {
        return flag switch
        {
            "locked" => _service.SetLocked(_scene, zIndex, value),
            "audio-muted" => _service.SetAudioMuted(_scene, zIndex, value),
            "video-muted" => _service.SetVideoMuted(_scene, zIndex, value),
            "solo" => _service.SetSolo(_scene, zIndex, value),
            _ => throw new ArgumentOutOfRangeException(nameof(flag), flag, null),
        };
    }

    private static bool GetFlag(TimelineLayer layer, string flag)
    {
        return flag switch
        {
            "locked" => layer.IsLocked.Value,
            "audio-muted" => layer.IsAudioMuted.Value,
            "video-muted" => layer.IsVideoMuted.Value,
            "solo" => layer.IsSolo.Value,
            _ => throw new ArgumentOutOfRangeException(nameof(flag), flag, null),
        };
    }

    [Test]
    public void Constructor_NullHistoryManager_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new LayerAttributeService(null!));
    }

    // A scene in a project answers from the effects it has been told of, which every change has to reach.
    [TestCase(false)]
    [TestCase(true)]
    public void SetAudioMuted_Off_KeepsTheModelADuckingEffectReads(bool inProject)
    {
        if (inProject)
            _ = new BeutlApplication { Projects = { new Project { Items = { _scene } } } };
        var effect = new DuckingEffect();
        var clip = new Element { ZIndex = { Value = 0 } };
        clip.Objects.Add(new SourceSound { Effect = { Value = effect } });
        var layer = new TimelineLayer { ZIndex = { Value = 2 } };
        _scene.Layers.Add(layer);

        bool KeptAfterMuting()
        {
            _service.SetAudioMuted(_scene, 2, true);
            _service.SetAudioMuted(_scene, 2, false);
            bool kept = _scene.Layers.Contains(layer);
            if (!kept)
                _scene.Layers.Add(layer);
            return kept;
        }

        Assert.That(KeptAfterMuting(), Is.False, "Nothing reads the layer yet.");

        _scene.Children.Add(clip);
        effect.SourceLayers.Add(layer);
        Assert.That(KeptAfterMuting(), Is.True, "An effect added to the scene reads it.");

        _scene.Children.Remove(clip);
        Assert.That(KeptAfterMuting(), Is.False, "A removed effect reads nothing.");

        _scene.Children.Add(clip);
        Assert.That(KeptAfterMuting(), Is.True, "The effect is back.");
    }

    [Test]
    public void SetColor_NoExistingModel_CreatesLayerAndCommits()
    {
        int beforeUndo = _history.UndoCount;
        int beforeLayers = _scene.Layers.Count;
        var color = Color.FromArgb(255, 10, 20, 30);

        bool changed = _service.SetColor(_scene, zIndex: 3, color, defaultName: "Layer 3");

        Assert.Multiple(() =>
        {
            Assert.That(changed, Is.True);
            Assert.That(_scene.Layers.Count, Is.EqualTo(beforeLayers + 1));
            TimelineLayer created = _scene.Layers.First(l => l.ZIndex.Value == 3);
            Assert.That(created.Color.Value, Is.EqualTo(color));
            Assert.That(created.Name.Value, Is.EqualTo("Layer 3"));
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo + 1));
        });
    }

    [Test]
    public void SetColor_ExistingModel_UpdatesInPlace()
    {
        var existing = new TimelineLayer
        {
            Name = { Value = "Existing" },
            ZIndex = { Value = 7 },
            Color = { Value = Color.FromArgb(255, 1, 2, 3) },
        };
        _scene.Layers.Add(existing);
        int beforeUndo = _history.UndoCount;
        int beforeLayers = _scene.Layers.Count;
        var target = Color.FromArgb(255, 200, 100, 50);

        bool changed = _service.SetColor(_scene, zIndex: 7, target, defaultName: "should-not-be-used");

        Assert.Multiple(() =>
        {
            Assert.That(changed, Is.True);
            Assert.That(_scene.Layers.Count, Is.EqualTo(beforeLayers));
            Assert.That(existing.Color.Value, Is.EqualTo(target));
            Assert.That(existing.Name.Value, Is.EqualTo("Existing"));
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo + 1));
        });
    }

    [Test]
    public void SetColor_NoChange_DoesNotCommit()
    {
        var color = Color.FromArgb(255, 50, 60, 70);
        var existing = new TimelineLayer
        {
            Name = { Value = "L" },
            ZIndex = { Value = 4 },
            Color = { Value = color },
        };
        _scene.Layers.Add(existing);
        int before = _history.UndoCount;

        bool changed = _service.SetColor(_scene, zIndex: 4, color, defaultName: "L");

        Assert.Multiple(() =>
        {
            Assert.That(changed, Is.False);
            Assert.That(_history.UndoCount, Is.EqualTo(before));
        });
    }

    [Test]
    public void SetName_NoExistingModel_CreatesLayerAndCommits()
    {
        int beforeUndo = _history.UndoCount;

        bool changed = _service.SetName(_scene, zIndex: 3, "BG");

        Assert.Multiple(() =>
        {
            Assert.That(changed, Is.True);
            TimelineLayer created = _scene.Layers.Single();
            Assert.That(created.ZIndex.Value, Is.EqualTo(3));
            Assert.That(created.Name.Value, Is.EqualTo("BG"));
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo + 1));
        });
    }

    [Test]
    public void SetName_SameNameOrEmptyWithoutModel_DoesNotCommit()
    {
        _scene.Layers.Add(new TimelineLayer { Name = { Value = "BG" }, ZIndex = { Value = 4 } });
        int beforeUndo = _history.UndoCount;

        bool same = _service.SetName(_scene, zIndex: 4, "BG");
        bool empty = _service.SetName(_scene, zIndex: 5, string.Empty);

        Assert.Multiple(() =>
        {
            Assert.That(same, Is.False);
            Assert.That(empty, Is.False);
            Assert.That(_scene.Layers, Has.Count.EqualTo(1));
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo));
        });
    }

    // A name is one of the things a model holds; clearing it removes the model only when nothing else is left.
    [Test]
    public void SetName_Clearing_PrunesOnlyAModelLeftWithDefaults()
    {
        var namedOnly = new TimelineLayer { Name = { Value = "Text" }, ZIndex = { Value = 1 } };
        var muted = new TimelineLayer
        {
            Name = { Value = "Music" },
            ZIndex = { Value = 2 },
            IsAudioMuted = { Value = true },
        };
        _scene.Layers.Add(namedOnly);
        _scene.Layers.Add(muted);
        _history.Commit("Setup");
        int beforeUndo = _history.UndoCount;

        bool clearedNamedOnly = _service.SetName(_scene, zIndex: 1, string.Empty);
        bool clearedMuted = _service.SetName(_scene, zIndex: 2, string.Empty);

        Assert.Multiple(() =>
        {
            Assert.That(clearedNamedOnly, Is.True);
            Assert.That(clearedMuted, Is.True);
            Assert.That(_scene.Layers, Is.EqualTo(new[] { muted }));
            Assert.That(muted.Name.Value, Is.Empty);
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo + 2));
        });

        Assert.That(_history.Undo(), Is.True);
        Assert.That(_history.Undo(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(_scene.Layers.Single(l => l.ZIndex.Value == 1).Name.Value, Is.EqualTo("Text"));
            Assert.That(muted.Name.Value, Is.EqualTo("Music"));
        });
    }

    [TestCase("locked")]
    [TestCase("audio-muted")]
    [TestCase("video-muted")]
    [TestCase("solo")]
    public void SetFlag_NoExistingModel_TrueValue_CreatesLayerAndCommits(string flag)
    {
        int beforeUndo = _history.UndoCount;
        int beforeLayers = _scene.Layers.Count;

        bool changed = SetFlag(flag, zIndex: 3, value: true);

        Assert.Multiple(() =>
        {
            Assert.That(changed, Is.True);
            Assert.That(_scene.Layers.Count, Is.EqualTo(beforeLayers + 1));
            Assert.That(GetFlag(_scene.Layers.First(l => l.ZIndex.Value == 3), flag), Is.True);
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo + 1));
        });
    }

    [TestCase("locked")]
    [TestCase("audio-muted")]
    [TestCase("video-muted")]
    [TestCase("solo")]
    public void SetFlag_NoExistingModel_FalseValue_DoesNotCreateOrCommit(string flag)
    {
        int beforeUndo = _history.UndoCount;
        int beforeLayers = _scene.Layers.Count;

        bool changed = SetFlag(flag, zIndex: 8, value: false);

        Assert.Multiple(() =>
        {
            Assert.That(changed, Is.False);
            Assert.That(_scene.Layers.Count, Is.EqualTo(beforeLayers));
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo));
        });
    }

    [TestCase("locked")]
    [TestCase("audio-muted")]
    [TestCase("video-muted")]
    [TestCase("solo")]
    public void SetFlag_ExistingModel_UpdatesInPlaceAndCommits(string flag)
    {
        var existing = new TimelineLayer { ZIndex = { Value = 7 } };
        _scene.Layers.Add(existing);
        int beforeUndo = _history.UndoCount;
        int beforeLayers = _scene.Layers.Count;

        bool changed = SetFlag(flag, zIndex: 7, value: true);

        Assert.Multiple(() =>
        {
            Assert.That(changed, Is.True);
            Assert.That(_scene.Layers.Count, Is.EqualTo(beforeLayers));
            Assert.That(GetFlag(existing, flag), Is.True);
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo + 1));
        });
    }

    [TestCase("locked")]
    [TestCase("audio-muted")]
    [TestCase("video-muted")]
    [TestCase("solo")]
    public void SetFlag_NoChange_DoesNotCommit(string flag)
    {
        var existing = new TimelineLayer { ZIndex = { Value = 4 } };
        _scene.Layers.Add(existing);
        SetFlag(flag, zIndex: 4, value: true);
        int beforeUndo = _history.UndoCount;
        int beforeLayers = _scene.Layers.Count;

        bool changed = SetFlag(flag, zIndex: 4, value: true);

        Assert.Multiple(() =>
        {
            Assert.That(changed, Is.False);
            Assert.That(_scene.Layers.Count, Is.EqualTo(beforeLayers));
            Assert.That(GetFlag(existing, flag), Is.True);
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo));
        });
    }

    [TestCase("locked")]
    [TestCase("audio-muted")]
    [TestCase("video-muted")]
    [TestCase("solo")]
    public void SetFlag_ClearingLastFlag_PrunesEmptyModel(string flag)
    {
        SetFlag(flag, zIndex: 5, value: true);
        Assert.That(_scene.Layers.Any(l => l.ZIndex.Value == 5), Is.True);
        int beforeUndo = _history.UndoCount;

        bool changed = SetFlag(flag, zIndex: 5, value: false);

        Assert.Multiple(() =>
        {
            Assert.That(changed, Is.True);
            Assert.That(_scene.Layers.Any(l => l.ZIndex.Value == 5), Is.False);
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo + 1));
        });
    }

    [Test]
    public void SetFlag_ClearingFlag_KeepsCustomizedModel()
    {
        var named = new TimelineLayer { ZIndex = { Value = 5 }, Name = { Value = "BG" } };
        _scene.Layers.Add(named);
        var colored = new TimelineLayer { ZIndex = { Value = 6 }, Color = { Value = Colors.Red } };
        _scene.Layers.Add(colored);
        var multiFlag = new TimelineLayer { ZIndex = { Value = 7 }, IsSolo = { Value = true } };
        _scene.Layers.Add(multiFlag);
        _service.SetLocked(_scene, zIndex: 5, isLocked: true);
        _service.SetLocked(_scene, zIndex: 6, isLocked: true);
        _service.SetLocked(_scene, zIndex: 7, isLocked: true);

        _service.SetLocked(_scene, zIndex: 5, isLocked: false);
        _service.SetLocked(_scene, zIndex: 6, isLocked: false);
        _service.SetLocked(_scene, zIndex: 7, isLocked: false);

        Assert.Multiple(() =>
        {
            Assert.That(_scene.Layers, Does.Contain(named));
            Assert.That(_scene.Layers, Does.Contain(colored));
            Assert.That(_scene.Layers, Does.Contain(multiFlag));
            Assert.That(named.IsLocked.Value, Is.False);
        });
    }
}
