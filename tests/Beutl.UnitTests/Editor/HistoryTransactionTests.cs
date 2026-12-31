using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Editor;
using Beutl.Editor.Observers;
using Beutl.Editor.Operations;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.UnitTests.Editor;

[TestFixture]
public class HistoryTransactionTests
{
    [Test]
    public void RecordingDoesNotRecompareUnchangedOperations()
    {
        var transaction = new HistoryTransaction(1);
        int comparisons = 0;
        for (int i = 0; i < 100; i++)
            transaction.AddOperation(new UnmergeableOperation(() => comparisons++) { SequenceNumber = i });

        Assert.That(transaction.OperationCount, Is.EqualTo(100));
        Assert.That(comparisons, Is.LessThanOrEqualTo(100 * 99 / 2));
    }

    [Test]
    public void InterleavedWritesMergeAndNoopsDisappearWithoutLosingUndoRedo()
    {
        var element = new Element();
        var transaction = new HistoryTransaction(1);
        long sequence = 0;
        Write(nameof(Element.Start), MediaTime.FromSeconds(1), MediaTime.Zero);
        Write(nameof(Element.Length), MediaTime.FromSeconds(10), element.Length.Value);
        Write(nameof(Element.Start), MediaTime.FromSeconds(2), MediaTime.FromSeconds(1));
        Assert.That(transaction.OperationCount, Is.EqualTo(2));
        Write(nameof(Element.Start), MediaTime.Zero, MediaTime.FromSeconds(2));
        Assert.That(transaction.OperationCount, Is.EqualTo(1));
        Write(nameof(Element.Start), MediaTime.FromSeconds(3), MediaTime.Zero);
        transaction.Revert();
        Assert.That(element.Start.Value, Is.EqualTo(MediaTime.Zero));
        transaction.Apply();
        Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
        Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(10)));

        void Write(string property, MediaTime value, MediaTime old)
        {
            var operation = new UpdatePropertyValueOperation<MediaTime>(element, property, value, old) { SequenceNumber = sequence++ };
            operation.Apply();
            transaction.AddOperation(operation);
        }
    }

    // As when an edit takes back a keyframe it added, and the easing that the keyframe split.
    [Test]
    public void TakingOutWhatWasPutInLeavesNothing()
    {
        using var scope = new KeyFramesScope();
        Easing easing = scope.Last.Easing.Value;

        scope.Animation.KeyFrames.Insert(1, scope.Added);
        scope.Last.Easing.Value = new LinearEasing();
        Assert.That(scope.History.HasPendingOperations, Is.True);
        scope.Last.Easing.Value = easing;
        scope.Animation.KeyFrames.Remove(scope.Added);
        Assert.That(scope.History.HasPendingOperations, Is.False);

        scope.History.Commit();
        Assert.That(scope.History.UndoCount, Is.Zero);
    }

    [Test]
    public void TakingOutWhatWasPutInStaysWhenTheItemOrTheListChangedInBetween([Values] bool editsItem)
    {
        using var scope = new KeyFramesScope();
        scope.Animation.KeyFrames.Insert(1, scope.Added);
        if (editsItem)
            scope.Added.Value.Value = 5;
        else
            scope.Animation.KeyFrames.Insert(1, new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(0.5) } });
        IKeyFrame[] edited = [.. scope.Animation.KeyFrames.Where(keyFrame => keyFrame != scope.Added)];
        scope.Animation.KeyFrames.Remove(scope.Added);
        Assert.That(scope.History.HasPendingOperations, Is.True);

        scope.History.Commit();
        scope.History.Undo();
        Assert.That(scope.Animation.KeyFrames, Is.EqualTo(new[] { scope.First, scope.Last }));
        Assert.That(scope.Added.Value.Value, Is.Zero);
        scope.History.Redo();
        Assert.That(scope.Animation.KeyFrames, Is.EqualTo(edited));
    }

    // A later undo would change something that is no longer there, such as the value that a panel still shows.
    [Test]
    public void TakingOutWhatWasPutInTakesTheEditsInsideItToo()
    {
        var group = new DrawableGroup();
        var brush = new SolidColorBrush();
        var shape = new RectShape { Fill = { Value = brush } };
        var sequence = new OperationSequenceGenerator();
        using var history = new HistoryManager(sequence);
        using var observer = new CoreObjectOperationObserver(null, group, sequence);
        using IDisposable subscription = history.Subscribe(observer);

        group.Children.Add(shape);
        brush.Opacity.Value = 40;
        group.Children.Remove(shape);
        Assert.That(history.HasPendingOperations, Is.False);

        // One that was there before gets back what it held.
        group.Children.Add(shape);
        history.Commit();
        group.Children.Remove(shape);
        group.Children.Add(shape);
        brush.Opacity.Value = 70;
        group.Children.Remove(shape);
        history.Commit();
        history.Undo();
        Assert.Multiple(() =>
        {
            Assert.That(group.Children, Is.EqualTo(new[] { shape }));
            Assert.That(brush.Opacity.Value, Is.EqualTo(40));
        });
    }

    // What came from another place goes back there with what it held.
    [Test]
    public void AnEditOfWhatWasMovedIntoWhatIsTakenOutAgainIsUndone([Values] bool movedFirst)
    {
        var brush = new SolidColorBrush();
        var shape = new RectShape { Fill = { Value = brush } };
        var former = new DrawableGroup { Children = { shape } };
        var root = new DrawableGroup { Children = { former } };
        var sequence = new OperationSequenceGenerator();
        using var history = new HistoryManager(sequence);
        using var observer = new CoreObjectOperationObserver(null, root, sequence);
        using IDisposable subscription = history.Subscribe(observer);

        var place = new DrawableGroup();
        var added = new DrawableGroup { Children = { place } };
        if (!movedFirst) root.Children.Add(added);
        former.Children.Remove(shape);
        place.Children.Add(shape);
        if (movedFirst) root.Children.Add(added);
        brush.Opacity.Value = 40;
        root.Children.Remove(added);
        history.Commit();
        history.Undo();
        Assert.Multiple(() =>
        {
            Assert.That(former.Children, Is.EqualTo(new[] { shape }));
            Assert.That(brush.Opacity.Value, Is.EqualTo(100));
        });
    }

    [Test]
    public void ARemovalStaysWithoutTheInsertionInItsTransaction()
    {
        using var scope = new KeyFramesScope();
        scope.Animation.KeyFrames.Insert(1, scope.Added);
        scope.History.Commit();
        scope.Animation.KeyFrames.Remove(scope.Added);
        scope.History.Commit();
        Assert.That(scope.History.UndoCount, Is.EqualTo(2));

        scope.History.Undo();
        Assert.That(scope.Animation.KeyFrames, Is.EqualTo(new IKeyFrame[] { scope.First, scope.Added, scope.Last }));
        scope.History.Undo();
        Assert.That(scope.Animation.KeyFrames, Is.EqualTo(new[] { scope.First, scope.Last }));
    }

    // Two keyframes, and one to put between them, under a history.
    private sealed class KeyFramesScope : IDisposable
    {
        private readonly CoreObjectOperationObserver _observer;
        private readonly IDisposable _subscription;

        public KeyFramesScope()
        {
            Animation.KeyFrames.Add(First);
            Animation.KeyFrames.Add(Last);
            var sequence = new OperationSequenceGenerator();
            History = new HistoryManager(sequence);
            _observer = new CoreObjectOperationObserver(null, Animation, sequence);
            _subscription = History.Subscribe(_observer);
        }

        public KeyFrameAnimation<float> Animation { get; } = new();

        public KeyFrame<float> First { get; } = new();

        public KeyFrame<float> Added { get; } = new() { KeyTime = { Value = MediaTime.FromSeconds(1) } };

        public KeyFrame<float> Last { get; } = new() { KeyTime = { Value = MediaTime.FromSeconds(2) } };

        public HistoryManager History { get; }

        public void Dispose()
        {
            _subscription.Dispose();
            _observer.Dispose();
            History.Dispose();
        }
    }

    private sealed class UnmergeableOperation(Action compared) : ChangeOperation, IMergableChangeOperation
    {
        public override void Apply() { }
        public override void Revert() { }
        public bool TryMerge(ChangeOperation other) { compared(); return false; }
    }
}
