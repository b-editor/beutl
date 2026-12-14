using Beutl.Animation;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Engine.Expressions;

[TestFixture]
public class ExpressionBoundsTests
{
    [Test]
    public void GetBounds_RectShape_ReturnsMeasuredLocalBounds()
    {
        var target = new RectShape { Width = { Value = 120 }, Height = { Value = 80 } };
        var caller = new RoundedRectShape();
        AnimationSamplerTestRoot root = MakeRoot(target, caller);
        ExpressionGlobals globals = MakeGlobals(root, caller.Width);

        Rect bounds = globals.GetBounds(target.Id.Value);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(bounds, Is.EqualTo(new Rect(0, 0, 120, 80)));
            Assert.That(bounds.X, Is.EqualTo(0));
            Assert.That(bounds.Y, Is.EqualTo(0));
            Assert.That(bounds.Left, Is.EqualTo(0));
            Assert.That(bounds.Top, Is.EqualTo(0));
            Assert.That(bounds.Right, Is.EqualTo(120));
            Assert.That(bounds.Bottom, Is.EqualTo(80));
            Assert.That(bounds.Width, Is.EqualTo(120));
            Assert.That(bounds.Height, Is.EqualTo(80));

            // The guard is released after measuring, so a later lookup measures again.
            Assert.That(globals.GetBounds(target.Id.Value), Is.EqualTo(bounds));
        }
    }

    [Test]
    public void GetBounds_StringOverloads_AcceptGuidText()
    {
        var target = new RectShape { Width = { Value = 120 }, Height = { Value = 80 } };
        var caller = new RoundedRectShape();
        AnimationSamplerTestRoot root = MakeRoot(target, caller);
        ExpressionGlobals globals = MakeGlobals(root, caller.Width);
        Rect expected = new(0, 0, 120, 80);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(globals.GetBounds(target.Id.Value.ToString()), Is.EqualTo(expected));
            Assert.That(globals.GetBounds($"{{{target.Id.Value}}}"), Is.EqualTo(expected));
            Assert.That(globals.GetBounds($"{target.Id.Value}.Width"), Is.EqualTo(expected));
        }
    }

    [Test]
    public void GetBounds_TextWidthDrivesPillWidthAsTextChanges()
    {
        var text = new TextBlock { Text = { Value = "Hi" } };
        var pill = new RoundedRectShape();
        MakeRoot(text, pill);
        pill.Width.Expression = Expression.Create<float>(
            $"GetBounds(new Guid(\"{text.Id.Value}\")).Width + 40");
        var context = new CompositionContext(MediaTime.Zero) { Fonts = TestFonts.Manager };

        float narrow = pill.Width.Evaluate(context);

        text.Text.Value = "Hello, a much longer caption";
        float wide = pill.Width.Evaluate(context);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(narrow, Is.GreaterThan(40));
            Assert.That(wide, Is.GreaterThan(narrow));
            Assert.That(pill.Width.ExpressionError, Is.Null);
        }
    }

    [Test]
    public void GetBounds_WithTime_ReflectsAnimatedSizeAtRequestedTime()
    {
        var target = new RectShape { Height = { Value = 50 } };
        target.Width.SetKeyFrameAnimation(
            TestAnimations.Linear(0f, 100f, MediaTime.FromSeconds(2)));
        var caller = new RectShape();
        AnimationSamplerTestRoot root = MakeRoot(target, caller);
        caller.Width.Expression = Expression.Create<float>(
            $"GetBounds(new Guid(\"{target.Id.Value}\"), 0.5).Width");

        // Evaluating late in the scene still measures the target at the requested local time.
        float value = caller.Width.Evaluate(new CompositionContext(MediaTime.FromSeconds(9)));
        Rect bounds = MakeGlobals(root, caller.Width).GetBounds(target.Id.Value, 1.5);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(value, Is.EqualTo(25f).Within(1e-4f));
            Assert.That(bounds.Width, Is.EqualTo(75f).Within(1e-4f));
            Assert.That(bounds.Height, Is.EqualTo(50f).Within(1e-4f));
            Assert.That(caller.Width.ExpressionError, Is.Null);
        }
    }

    [Test]
    public void GetBounds_CycleBetweenObjects_Terminates()
    {
        var a = new RectShape();
        var b = new RectShape();
        MakeRoot(a, b);
        a.Width.Expression = Expression.Create<float>(
            $"GetBounds(new Guid(\"{b.Id.Value}\")).Width + 1");
        b.Width.Expression = Expression.Create<float>(
            $"GetBounds(new Guid(\"{a.Id.Value}\")).Width + 1");

        float value = a.Width.Evaluate(new CompositionContext(MediaTime.Zero));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(float.IsFinite(value), Is.True);
            Assert.That(a.Width.ExpressionError, Is.Null);
            Assert.That(b.Width.ExpressionError, Is.Null);
        }
    }

    [Test]
    public void GetBounds_SelfReference_Terminates()
    {
        var a = new RectShape();
        MakeRoot(a);
        a.Width.Expression = Expression.Create<float>(
            $"GetBounds(new Guid(\"{a.Id.Value}\")).Width + 1");

        float value = a.Width.Evaluate(new CompositionContext(MediaTime.Zero));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(float.IsFinite(value), Is.True);
            Assert.That(value, Is.EqualTo(101f).Within(1e-4f));
            Assert.That(a.Width.ExpressionError, Is.Null);
        }
    }

    [Test]
    public void GetBounds_MissingOrNonDrawable_ReturnsEmpty()
    {
        var plain = new TestEngineObject();
        var caller = new RoundedRectShape();
        AnimationSamplerTestRoot root = MakeRoot(plain, caller);
        ExpressionGlobals globals = MakeGlobals(root, caller.Width);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(globals.GetBounds(Guid.NewGuid()), Is.EqualTo(Rect.Empty));
            Assert.That(globals.GetBounds(Guid.Empty), Is.EqualTo(Rect.Empty));
            Assert.That(globals.GetBounds(plain.Id.Value), Is.EqualTo(Rect.Empty));
            Assert.That(globals.GetBounds("not-a-guid"), Is.EqualTo(Rect.Empty));
            Assert.That(globals.GetBounds(""), Is.EqualTo(Rect.Empty));
            Assert.That(globals.GetBounds((string?)null), Is.EqualTo(Rect.Empty));
            Assert.That(globals.GetBounds($"{Guid.NewGuid()}.Width"), Is.EqualTo(Rect.Empty));
            Assert.That(globals.GetBounds(Guid.NewGuid(), 1.0), Is.EqualTo(Rect.Empty));
        }
    }

    [Test]
    public void BoundsEvaluation_IsSharedAcrossWithTimeClones()
    {
        var context = TestHelper.CreateExpressionContext(MediaTime.Zero);
        var id = Guid.NewGuid();

        Assert.That(context.TryBeginBoundsEvaluation(id), Is.True);
        Assert.That(context.TryBeginBoundsEvaluation(id), Is.False);
        Assert.That(context.WithTime(MediaTime.FromSeconds(1)).IsEvaluatingBounds(id), Is.True);

        context.WithTime(MediaTime.FromSeconds(1)).EndBoundsEvaluation(id);

        Assert.That(context.IsEvaluatingBounds(id), Is.False);
    }

    private static AnimationSamplerTestRoot MakeRoot(params EngineObject[] children)
    {
        var root = new AnimationSamplerTestRoot
        {
            TimeRange = { Value = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(10)) }
        };
        foreach (EngineObject child in children)
        {
            ((IModifiableHierarchical)root).AddChild(child);
        }

        return root;
    }

    private static ExpressionGlobals MakeGlobals(AnimationSamplerTestRoot root, IProperty currentProperty)
    {
        var context = new ExpressionContext(MediaTime.Zero, currentProperty, new PropertyLookup(root));
        return new ExpressionGlobals(context);
    }
}
