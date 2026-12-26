using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.E2ETests.Scenarios;

[TestFixture]
public class ClipboardPipelineTests
{
    private SceneHistoryHarness _harness = null!;
    private Scene _scene = null!;
    private HistoryManager _history = null!;
    private FakeClipboardGateway _clipboard = null!;
    private ElementClipboardService _service = null!;

    [SetUp]
    public void SetUp()
    {
        _harness = new SceneHistoryHarness(
            "beutl-e2e-clip",
            start: MediaTime.Zero,
            duration: MediaTime.FromSeconds(120)
        );
        _scene = _harness.Scene;
        _history = _harness.History;
        _clipboard = new FakeClipboardGateway();
        _service = new ElementClipboardService(
            _history,
            new Beutl.Configuration.EditorConfig(),
            _clipboard,
            new ElementDuplicateService(_history, new Beutl.Configuration.EditorConfig()),
            imageAccentColorFactory: () => Colors.Magenta,
            fileImporter: null,
            chooseCaptionTemplate: null
        );
    }

    [TearDown]
    public void TearDown() => _harness.Dispose();

    [Test]
    public async Task Copy_then_paste_adds_a_cloned_element_at_the_clicked_position()
    {
        Element original = _harness.AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2), 0);
        original.AccentColor.Value = Color.FromArgb(255, 5, 6, 7);

        bool copied = await _service.CopyAsync([original]);
        Assert.That(copied, Is.True);

        Element[] childrenBefore = [.. _scene.Children];
        ElementPasteOutcome outcome = await _service.PasteAsync(_scene, MediaTime.FromSeconds(30), 2);

        Element[] added = [.. _scene.Children.Except(childrenBefore)];
        Assert.Multiple(() =>
        {
            Assert.That(outcome.Pasted, Is.True);
            Assert.That(added, Has.Length.EqualTo(1));
            Assert.That(_scene.Children.Count, Is.EqualTo(childrenBefore.Length + 1));
            Assert.That(added[0].Start.Value, Is.EqualTo(MediaTime.FromSeconds(30)));
            Assert.That(added[0].ZIndex.Value, Is.EqualTo(2));
            Assert.That(added[0].Id.Value, Is.Not.EqualTo(original.Id.Value));
        });
    }

    [Test]
    public async Task Cut_removes_the_element_and_a_paste_restores_an_equivalent_clone()
    {
        Element original = _harness.AddElement(MediaTime.FromSeconds(4), MediaTime.FromSeconds(3), 1);
        _history.Commit("Setup");
        int historyBefore = _history.UndoCount;

        bool cut = await _service.CutAsync(_scene, [original]);
        Assert.Multiple(() =>
        {
            Assert.That(cut, Is.True);
            Assert.That(_scene.Children, Does.Not.Contain(original));
            Assert.That(_history.UndoCount, Is.EqualTo(historyBefore + 1));
        });

        ElementPasteOutcome outcome = await _service.PasteAsync(_scene, MediaTime.FromSeconds(40), 0);

        Assert.Multiple(() =>
        {
            Assert.That(outcome.Pasted, Is.True);
            Assert.That(_scene.Children, Has.Count.EqualTo(1));
            Assert.That(_scene.Children.Single().Length.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
        });
    }

    private sealed class FakeClipboardGateway : IClipboardGateway
    {
        private readonly Dictionary<string, string> _entries = new();

        public Task<IReadOnlyList<string>> GetFormatsAsync() =>
            Task.FromResult<IReadOnlyList<string>>(new List<string>(_entries.Keys));

        public Task<string?> TryGetStringAsync(string format) =>
            Task.FromResult(_entries.TryGetValue(format, out string? value) ? value : null);

        public Task<IReadOnlyList<string>?> TryGetFilePathsAsync() => Task.FromResult<IReadOnlyList<string>?>(null);

        public Task<ReadOnlyMemory<byte>?> TryGetBitmapPngAsync() => Task.FromResult<ReadOnlyMemory<byte>?>(null);

        public Task<bool> SetAsync(IReadOnlyList<ClipboardEntry> entries)
        {
            _entries.Clear();
            foreach (ClipboardEntry entry in entries)
            {
                _entries[entry.Format] = entry.Text;
            }

            return Task.FromResult(true);
        }
    }
}
