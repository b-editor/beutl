using Beutl.Animation.Easings;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Engine.Expressions;
using Beutl.Graphics.Transitions;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor.Services;

[TestFixture]
public class ElementAttributeServiceTests
{
    private SceneHistoryHarness _harness = null!;
    private HistoryManager _history = null!;
    private ElementAttributeService _service = null!;

    [SetUp]
    public void Setup()
    {
        _harness = new SceneHistoryHarness("beutl_attr", start: MediaTime.Zero, duration: MediaTime.FromSeconds(60));
        _history = _harness.History;
        _service = new ElementAttributeService(_history);
    }

    [TearDown]
    public void TearDown()
    {
        _harness.Dispose();
    }

    private Element AddElement(bool isEnabled = true)
        => _harness.AddElement(isEnabled);

    [Test]
    public void Constructor_NullHistoryManager_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new ElementAttributeService(null!));
    }

    [Test]
    public void SetEnabled_TogglesAndCommitsOnce()
    {
        Element element = AddElement();
        int before = _history.UndoCount;

        _service.SetEnabled(element, false);

        Assert.Multiple(() =>
        {
            Assert.That(element.IsEnabled.Value, Is.False);
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
        });
    }

    [Test]
    public void SetEnabled_NoChange_NoCommit()
    {
        Element element = AddElement();
        int before = _history.UndoCount;

        _service.SetEnabled(element, element.IsEnabled.Value);

        Assert.That(_history.UndoCount, Is.EqualTo(before));
    }

    [Test]
    public void SetAccentColor_AppliesAndCommitsOnce()
    {
        Element element = AddElement();
        int before = _history.UndoCount;
        var target = Color.FromArgb(255, 10, 20, 30);

        _service.SetAccentColor(element, target);

        Assert.Multiple(() =>
        {
            Assert.That(element.AccentColor.Value, Is.EqualTo(target));
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
        });
    }

    [Test]
    public void SetAccentColor_LockedElement_IsIgnored()
    {
        Element element = AddElement();
        Color initial = element.AccentColor.Value;
        element.IsLocked.Value = true;
        int before = _history.UndoCount;

        _service.SetAccentColor(element, Color.FromArgb(255, 10, 20, 30));

        Assert.Multiple(() =>
        {
            Assert.That(element.AccentColor.Value, Is.EqualTo(initial), "a locked clip's color must not change");
            Assert.That(_history.UndoCount, Is.EqualTo(before));
        });
    }

    [Test]
    public void SetAccentColor_NoChange_NoCommit()
    {
        Element element = AddElement();
        Color initial = element.AccentColor.Value;
        int before = _history.UndoCount;

        _service.SetAccentColor(element, initial);

        Assert.That(_history.UndoCount, Is.EqualTo(before));
    }

    [Test]
    public void SetLocked_TogglesAndCommitsOnce()
    {
        Element element = AddElement();
        int before = _history.UndoCount;

        _service.SetLocked(element, true);

        Assert.Multiple(() =>
        {
            Assert.That(element.IsLocked.Value, Is.True);
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
        });
    }

    [Test]
    public void SetLocked_NoChange_NoCommit()
    {
        Element element = AddElement();
        int before = _history.UndoCount;

        _service.SetLocked(element, element.IsLocked.Value);

        Assert.That(_history.UndoCount, Is.EqualTo(before));
    }

    [Test]
    public void EditsOfSeveralElements_JoinTheTransactionOfTheCaller()
    {
        Element on = AddElement();
        Element off = AddElement(isEnabled: false);
        _history.Commit("Set up");
        Color initial = on.AccentColor.Value;
        var color = Color.FromArgb(255, 10, 20, 30);
        int before = _history.UndoCount;

        _history.ExecuteInTransaction(() =>
        {
            foreach (Element element in new[] { on, off })
            {
                _service.SetEnabled(element, false);
                _service.SetAccentColor(element, color);
                _service.SetLocked(element, true);
            }
        }, "Several");

        Assert.Multiple(() =>
        {
            Assert.That((on.IsEnabled.Value, on.AccentColor.Value, on.IsLocked.Value), Is.EqualTo((false, color, true)));
            Assert.That((off.IsEnabled.Value, off.AccentColor.Value, off.IsLocked.Value), Is.EqualTo((false, color, true)));
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
        });
        Assert.That(_history.Undo(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That((on.IsEnabled.Value, on.AccentColor.Value, on.IsLocked.Value), Is.EqualTo((true, initial, false)));
            Assert.That((off.IsEnabled.Value, off.AccentColor.Value, off.IsLocked.Value), Is.EqualTo((false, initial, false)));
        });
    }

    [Test]
    public void SetLocked_NullElement_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => _service.SetLocked(null!, true));
    }

    [Test]
    public void ApplyTransition_AtACut_CentresTheDefaultOnItWithOneCommit()
    {
        (Element outgoing, Element incoming) = AddCut();
        int before = _history.UndoCount;

        _service.ApplyTransition(incoming, ElementEdge.Start, typeof(CrossDissolveTransition));

        Assert.Multiple(() =>
        {
            Assert.That(incoming.EnterTransition.Value?.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(0.25)));
            Assert.That(outgoing.ExitTransition.Value?.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(0.25)));
            Assert.That(incoming.EnterTransition.Value, Is.TypeOf<CrossDissolveTransition>());
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
        });

        _history.Undo();
        Assert.Multiple(() =>
        {
            Assert.That(incoming.EnterTransition.Value, Is.Null);
            Assert.That(outgoing.ExitTransition.Value, Is.Null);
        });
    }

    [Test]
    public void ApplyTransition_AtALoneEdge_GivesItTheWholeDefault()
    {
        Element element = AddElement();

        _service.ApplyTransition(element, ElementEdge.End, typeof(FadeTransition));

        Assert.Multiple(() =>
        {
            Assert.That(element.ExitTransition.Value?.Duration.Value, Is.EqualTo(ClipTransition.DefaultDuration));
            Assert.That(element.ExitTransition.Value, Is.TypeOf<FadeTransition>());
        });
    }

    [Test]
    public void ApplyTransition_OnAnExistingBoundary_ChangesBothSidesTypeAndKeepsTheirTiming()
    {
        (Element outgoing, Element incoming) = AddCut();
        _service.ApplyTransition(incoming, ElementEdge.Start, typeof(CrossDissolveTransition));
        ClipTransition enter = incoming.EnterTransition.Value!;
        var easing = new CubicEaseInOut();
        enter.Duration.Value = MediaTime.FromSeconds(1);
        enter.Easing.Value = easing;
        _history.Commit("duration");
        int before = _history.UndoCount;

        _service.ApplyTransition(outgoing, ElementEdge.End, typeof(WipeTransition));

        Assert.Multiple(() =>
        {
            Assert.That(incoming.EnterTransition.Value, Is.TypeOf<WipeTransition>());
            Assert.That(outgoing.ExitTransition.Value, Is.TypeOf<WipeTransition>());
            Assert.That(incoming.EnterTransition.Value?.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(outgoing.ExitTransition.Value?.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(0.25)));
            Assert.That(incoming.EnterTransition.Value?.Easing.Value, Is.SameAs(easing));
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
        });

        _history.Undo();
        Assert.That(incoming.EnterTransition.Value, Is.SameAs(enter), "undo brings back the transition it replaced");
    }

    [Test]
    public void ApplyTransition_ChangingTheType_KeepsAnEasingExpression()
    {
        (_, Element incoming) = AddCut();
        _service.ApplyTransition(incoming, ElementEdge.Start, typeof(CrossDissolveTransition));
        var expression = new ConstantEasingExpression(new CubicEaseInOut());
        incoming.EnterTransition.Value!.Easing.Expression = expression;

        _service.ApplyTransition(incoming, ElementEdge.Start, typeof(WipeTransition));

        Assert.That(incoming.EnterTransition.Value?.Easing.Expression, Is.SameAs(expression));
    }

    // The element after a cut decides how the boundary blends, so when it is locked with an enter
    // transition, picking a type at the end before it would commit a change nobody can see.
    [Test]
    public void ApplyTransition_AtAnEndBeforeALockedDecidingSide_ChangesNothing()
    {
        (Element outgoing, Element incoming) = AddCut();
        incoming.EnterTransition.Value = new WipeTransition();
        incoming.IsLocked.Value = true;
        _history.Commit("lock");
        int before = _history.UndoCount;

        _service.ApplyTransition(outgoing, ElementEdge.End, typeof(FadeTransition));

        Assert.Multiple(() =>
        {
            Assert.That(outgoing.ExitTransition.Value, Is.Null);
            Assert.That(incoming.EnterTransition.Value, Is.TypeOf<WipeTransition>());
            Assert.That(_history.UndoCount, Is.EqualTo(before));
        });
    }

    [Test]
    public void ApplyTransition_OfTheSameType_ChangesNothing()
    {
        (_, Element incoming) = AddCut();
        _service.ApplyTransition(incoming, ElementEdge.Start, typeof(CrossDissolveTransition));
        ClipTransition enter = incoming.EnterTransition.Value!;
        int before = _history.UndoCount;

        _service.ApplyTransition(incoming, ElementEdge.Start, typeof(CrossDissolveTransition));

        Assert.Multiple(() =>
        {
            Assert.That(incoming.EnterTransition.Value, Is.SameAs(enter));
            Assert.That(_history.UndoCount, Is.EqualTo(before));
        });
    }

    [TestCase(typeof(ClipTransition))]
    [TestCase(typeof(FallbackClipTransition))]
    [TestCase(typeof(Element))]
    public void ApplyTransition_RejectsATypeThatIsNotACreatableTransition(Type type)
    {
        Element element = AddElement();

        Assert.Throws<ArgumentException>(() => _service.ApplyTransition(element, ElementEdge.Start, type));
    }

    [Test]
    public void RemoveTransition_ClearsBothSidesOfTheBoundary()
    {
        (Element outgoing, Element incoming) = AddCut();
        _service.ApplyTransition(incoming, ElementEdge.Start, typeof(CrossDissolveTransition));
        int before = _history.UndoCount;

        _service.RemoveTransition(incoming, ElementEdge.Start);

        Assert.Multiple(() =>
        {
            Assert.That(incoming.EnterTransition.Value, Is.Null);
            Assert.That(outgoing.ExitTransition.Value, Is.Null);
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
        });
    }

    // Removing only the unlocked side would leave the locked element's side blending the boundary.
    [Test]
    public void RemoveTransition_LeavesABoundaryALockedSideHolds()
    {
        (Element outgoing, Element incoming) = AddCut();
        _service.ApplyTransition(incoming, ElementEdge.Start, typeof(CrossDissolveTransition));
        incoming.IsLocked.Value = true;
        _history.Commit("lock");
        int before = _history.UndoCount;

        _service.RemoveTransition(outgoing, ElementEdge.End);

        Assert.Multiple(() =>
        {
            Assert.That(ElementTransitionEdits.HasLockedSideAcross(outgoing, ElementEdge.End), Is.True);
            Assert.That(outgoing.ExitTransition.Value, Is.Not.Null);
            Assert.That(incoming.EnterTransition.Value, Is.Not.Null);
            Assert.That(_history.UndoCount, Is.EqualTo(before));
        });
    }

    // A disabled side on the locked element blends nothing, so the unlocked side can still be removed.
    [Test]
    public void RemoveTransition_IgnoresADisabledLockedSide()
    {
        (Element outgoing, Element incoming) = AddCut();
        _service.ApplyTransition(incoming, ElementEdge.Start, typeof(CrossDissolveTransition));
        incoming.EnterTransition.Value!.IsEnabled.Value = false;
        incoming.IsLocked.Value = true;
        _history.Commit("lock");

        _service.RemoveTransition(outgoing, ElementEdge.End);

        Assert.Multiple(() =>
        {
            Assert.That(ElementTransitionEdits.HasLockedSideAcross(outgoing, ElementEdge.End), Is.False);
            Assert.That(outgoing.ExitTransition.Value, Is.Null);
            Assert.That(incoming.EnterTransition.Value, Is.Not.Null, "the locked element is left alone");
        });
    }

    [Test]
    public void ApplyTransition_LeavesALockedPartnerAlone()
    {
        (Element outgoing, Element incoming) = AddCut();
        outgoing.IsLocked.Value = true;
        _history.Commit("lock");

        _service.ApplyTransition(incoming, ElementEdge.Start, typeof(CrossDissolveTransition));

        Assert.Multiple(() =>
        {
            Assert.That(outgoing.ExitTransition.Value, Is.Null);
            Assert.That(incoming.EnterTransition.Value?.Duration.Value, Is.EqualTo(ClipTransition.DefaultDuration));
        });
    }

    [Test]
    public void ApplyTransition_LockedElement_IsIgnored()
    {
        Element element = AddElement();
        element.IsLocked.Value = true;
        _history.Commit("lock");
        int before = _history.UndoCount;

        _service.ApplyTransition(element, ElementEdge.Start, typeof(CrossDissolveTransition));

        Assert.Multiple(() =>
        {
            Assert.That(element.EnterTransition.Value, Is.Null);
            Assert.That(_history.UndoCount, Is.EqualTo(before));
        });
    }

    [Test]
    public void SetTransitionDuration_ChangesOnlyThisSide()
    {
        (Element outgoing, Element incoming) = AddCut();
        _service.ApplyTransition(incoming, ElementEdge.Start, typeof(CrossDissolveTransition));
        int before = _history.UndoCount;

        _service.SetTransitionDuration(incoming, ElementEdge.Start, MediaTime.FromSeconds(1));
        _service.SetTransitionDuration(incoming, ElementEdge.Start, MediaTime.FromSeconds(1));

        Assert.Multiple(() =>
        {
            Assert.That(incoming.EnterTransition.Value?.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(outgoing.ExitTransition.Value?.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(0.25)));
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1), "an unchanged duration must not commit");
        });
    }

    private (Element Outgoing, Element Incoming) AddCut()
    {
        Element outgoing = _harness.AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        Element incoming = _harness.AddElement(MediaTime.FromSeconds(3), MediaTime.FromSeconds(2));
        _history.Commit("cut");
        return (outgoing, incoming);
    }

    private sealed class ConstantEasingExpression(Easing value) : IExpression<Easing>
    {
        public string ExpressionString => "test constant";

        public bool Validate(out string? error)
        {
            error = null;
            return true;
        }

        public Easing Evaluate(ExpressionContext context) => value;
    }
}
