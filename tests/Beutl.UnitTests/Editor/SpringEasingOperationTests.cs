using System.Reactive;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Editor;
using Beutl.Editor.Observers;
using Beutl.Editor.Operations;
using Beutl.Engine;

namespace Beutl.UnitTests.Editor;

public class SpringEasingOperationTests
{
    private OperationSequenceGenerator _sequenceGenerator = null!;
    private TestCoreObject _parent = null!;

    [SetUp]
    public void Setup()
    {
        _sequenceGenerator = new OperationSequenceGenerator();
        _parent = new TestCoreObject();
    }

    private UpdateSpringEasingOperation CreateOp(SpringEasing easing, string path, float newValue, float oldValue) =>
        new(easing, path, newValue, oldValue) { SequenceNumber = _sequenceGenerator.GetNext() };

    [Test]
    public void Observer_PublishesSpringParameterChangesWithPaths()
    {
        var easing = new SpringEasing(1f, 100f, 10f, 0f);
        var received = new List<ChangeOperation>();
        using var observer = new SpringEasingOperationObserver(
            Observer.Create<ChangeOperation>(op => received.Add(op)),
            easing,
            _sequenceGenerator,
            _parent,
            "Easing"
        );

        easing.Mass = 2f;
        easing.Stiffness = 250f;
        easing.Damping = 4f;
        easing.InitialVelocity = -1f;

        Assert.Multiple(() =>
        {
            Assert.That(
                received.Cast<UpdateSpringEasingOperation>().Select(op => op.PropertyPath),
                Is.EqualTo(new[] { "Easing.Mass", "Easing.Stiffness", "Easing.Damping", "Easing.InitialVelocity" })
            );
            Assert.That(received, Has.All.InstanceOf<UpdateSpringEasingOperation>());
            Assert.That(received.Cast<UpdateSpringEasingOperation>().Select(op => op.Parent), Has.All.SameAs(_parent));
        });
    }

    [Test]
    public void Observer_DoesNotPublishUnchangedOrSuppressedValues()
    {
        var easing = new SpringEasing();
        var received = new List<ChangeOperation>();
        using var observer = new SpringEasingOperationObserver(
            Observer.Create<ChangeOperation>(op => received.Add(op)),
            easing,
            _sequenceGenerator,
            _parent
        );

        easing.Mass = easing.Mass;
        using (PublishingSuppression.Enter())
        {
            easing.Mass = 3f;
        }

        Assert.That(received, Is.Empty);
    }

    [Test]
    public void Operation_ApplyRevertAndMerge_RoundTrip()
    {
        var easing = new SpringEasing();
        var op = CreateOp(easing, "Easing.Mass", 5f, 1f);

        op.Apply();
        var merged = CreateOp(easing, "Easing.Mass", 7f, 5f);
        Assert.That(op.TryMerge(merged), Is.True);
        Assert.That(easing.Mass, Is.EqualTo(5f));

        op.Apply();
        Assert.That(easing.Mass, Is.EqualTo(7f));

        op.Revert();
        Assert.Multiple(() =>
        {
            Assert.That(easing.Mass, Is.EqualTo(1f));
            Assert.That(op.IsNoop, Is.False);
            Assert.That(CreateOp(easing, "Easing.Mass", 1f, 1f).IsNoop, Is.True);
            Assert.That(op.TryMerge(CreateOp(easing, "Easing.Damping", 1f, 2f)), Is.False);
            Assert.Throws<ArgumentException>(() => CreateOp(easing, "Easing.Nope", 1f, 0f).Apply());
        });
    }

    [Test]
    public void Observer_OperationRevert_RestoresOldValueWithoutPublishing()
    {
        var easing = new SpringEasing();
        var received = new List<ChangeOperation>();
        using var observer = new SpringEasingOperationObserver(
            Observer.Create<ChangeOperation>(op => received.Add(op)),
            easing,
            _sequenceGenerator,
            null
        );

        easing.Stiffness = 300f;
        var operation = (UpdateSpringEasingOperation)received.Single();

        using (PublishingSuppression.Enter())
        {
            operation.Revert();
        }

        Assert.That(easing.Stiffness, Is.EqualTo(100f));
    }

    [Test]
    public void CoreObjectObserver_TracksSpringAfterTheEasingIsReplaced()
    {
        var frame = new KeyFrame<float> { Easing = { Value = new SplineEasing() } };
        var received = new List<ChangeOperation>();
        using var observer = new CoreObjectOperationObserver(
            Observer.Create<ChangeOperation>(op => received.Add(op)),
            frame,
            _sequenceGenerator
        );

        var spring = new SpringEasing();
        frame.Easing.Value = spring;
        received.Clear();

        spring.Mass = 4f;

        Assert.That(
            received.OfType<UpdateSpringEasingOperation>().Select(op => op.PropertyPath),
            Is.EqualTo(new[] { "Easing.Mass" })
        );
    }

    private sealed class TestCoreObject : CoreObject
    {
        public TestCoreObject()
        {
            ScanProperties<TestCoreObject>();
        }
    }
}
