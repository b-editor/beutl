using Beutl.Animation;
using Beutl.Engine;
using Beutl.Engine.Expressions;

namespace Beutl.UnitTests.Engine;

[TestFixture]
public class SimplePropertyTests
{
    [TestCase(false)]
    [TestCase(true)]
    public void UntypedNullableValueAcceptsNull(bool replace)
    {
        IExpressionProperty<Guid?> typed = Property.CreateExpression<Guid?>();
        typed.Value = Guid.NewGuid();
        IProperty property = typed;
        if (replace) property.SetValueEvenIfEqual(null);
        else property.Value = null;
        Assert.That(typed.Value, Is.Null);
    }

    private static SimpleProperty<T> Make<T>(T defaultValue, string name = "Value")
    {
        var property = new SimpleProperty<T>(defaultValue);
        property.SetAttributes(name, []);
        return property;
    }

    [Test]
    public void ValueType_ReportsGenericArgument()
    {
        var property = Make(0);

        Assert.That(property.ValueType, Is.EqualTo(typeof(int)));
    }

    [Test]
    public void CompoundAssign_SetsCurrentValue()
    {
        var property = Make(0);

        property <<= 7;

        Assert.That(property.Value, Is.EqualTo(7));
    }

    [Test]
    public void Animation_SetNonNull_Throws()
    {
        var property = Make(0);

        Assert.Throws<InvalidOperationException>(() => property.SetKeyFrameAnimation(new Beutl.Animation.KeyFrameAnimation<int>()));
    }

    [Test]
    public void Animation_SetNull_DoesNotThrow()
    {
        var property = Make(0);

        Assert.DoesNotThrow(() => property.SetKeyFrameAnimation(null));
        Assert.That(property.GetKeyFrameAnimation(), Is.Null);
    }

    [Test]
    public void Expression_AssigningSameValue_DoesNotRaise()
    {
        var property = Make(0.0);
        var expression = Expression.Create<double>("1+2");
        property.Expression = expression;
        int edited = 0;
        property.Edited += (_, _) => edited++;

        property.Expression = expression;

        Assert.That(edited, Is.Zero);
    }

    [Test]
    public void GetAttributes_ReturnsAttributesPassedToSetAttributes()
    {
        var attrs = new Attribute[] { new ObsoleteAttribute("test") };
        var property = new SimpleProperty<int>(0);
        property.SetAttributes("Foo", attrs);

        Assert.That(property.GetAttributes(), Is.SameAs(attrs));
        Assert.That(property.Name, Is.EqualTo("Foo"));
    }

    [Test]
    public void SetOwnerObject_SameValue_NoEffect()
    {
        var property = Make(0);
        var owner = new TestEngineObjectForProperty();
        property.SetOwnerObject(owner);

        // Should not throw or alter behavior.
        property.SetOwnerObject(owner);

        Assert.That(property.GetOwnerObject(), Is.SameAs(owner));
    }

    [Test]
    public void ToString_WithoutExpression_FormatsSimpleSummary()
    {
        var property = Make(5);

        Assert.That(property.ToString(), Does.Contain("Simple"));
        Assert.That(property.ToString(), Does.Contain("Default: 5"));
    }

    [Test]
    public void ToString_WithExpression_IncludesExpressionString()
    {
        var property = Make(0.0);
        property.Expression = Expression.Create<double>("1+2");

        Assert.That(property.ToString(), Does.Contain("Expression"));
        Assert.That(property.ToString(), Does.Contain("1+2"));
    }

    [Test]
    public void ToAnimatable_PreservesLocalValue()
    {
        var property = Make(1);
        property.Value = 42;

        IExpressionProperty<int> animatable = property.ToAnimatable();

        Assert.That(animatable, Is.InstanceOf<AnimatableProperty<int>>());
        Assert.That(animatable.DefaultValue, Is.EqualTo(1));
        Assert.That(animatable.Value, Is.EqualTo(42));
        Assert.That(animatable.IsAnimatable, Is.True);
    }

    [Test]
    public void ToAnimatable_WithoutLocalValue_KeepsDefault()
    {
        var property = Make(7);

        IExpressionProperty<int> animatable = property.ToAnimatable();

        Assert.That(animatable.Value, Is.EqualTo(7));
        Assert.That(animatable.IsValueSet, Is.False);
    }

    [Test]
    public void Evaluate_NonFiniteOverride_FallsBackAndReportsError(
        [Values(float.NaN, float.PositiveInfinity, float.NegativeInfinity)] float invalidValue,
        [Values] bool withExpression)
    {
        var range = new System.ComponentModel.DataAnnotations.RangeAttribute(0f, 100f);
        var property = new SimpleProperty<float>(7f);
        property.SetAttributes("Value", [range]);
        property.SetValidator(property.CreateValidator([range]));
        property.Value = 42f;
        if (withExpression)
        {
            property.Expression = Expression.Create<float>("5");
        }

        var overrideProvider = new SinglePropertyOverride<float>(property, invalidValue);
        var context = new EvaluationContext(MediaTime.Zero) { PropertyOverrides = overrideProvider };

        float result = property.Evaluate(context);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo(42f));
            Assert.That(property.ExpressionError, withExpression ? Does.Contain("finite number") : Is.Null);
        });

        overrideProvider.Value = 15f;
        Assert.Multiple(() =>
        {
            Assert.That(property.Evaluate(context), Is.EqualTo(15f));
            Assert.That(property.ExpressionError, Is.Null);
        });
    }

    private sealed class SinglePropertyOverride<T>(IProperty<T> target, T value) : IPropertyValueOverride
    {
        public T Value { get; set; } = value;

        public bool TryGetValue<TValue>(IProperty<TValue> property, out TValue value)
        {
            if (ReferenceEquals(property, target) && Value is TValue typed)
            {
                value = typed;
                return true;
            }

            value = default!;
            return false;
        }

        public bool IsNodePortSuppressed(IProperty property) => false;

        public IPropertyValueOverride Snapshot() => new SinglePropertyOverride<T>(target, Value);

        public bool ContentEquals(IPropertyValueOverride? other)
            => other is SinglePropertyOverride<T> that && EqualityComparer<T>.Default.Equals(Value, that.Value);
    }
}

public partial class TestEngineObjectForProperty : EngineObject
{
    public TestEngineObjectForProperty()
    {
        ScanProperties<TestEngineObjectForProperty>();
    }
}
