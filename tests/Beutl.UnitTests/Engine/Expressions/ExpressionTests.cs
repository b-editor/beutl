using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Threading;

namespace Beutl.UnitTests.Engine.Expressions;

[TestFixture]
public class ExpressionTests
{
    [Test]
    public void Reference_reads_a_string_Id_in_memory_just_as_from_text()
    {
        Guid id = Guid.NewGuid();
        var node = new JsonObject { ["ObjectId"] = id.ToString(), ["PropertyPath"] = "Opacity" };
        foreach (var input in new[] { node, JsonNode.Parse(node.ToJsonString())! })
        {
            var reference = (ReferenceExpression<float>)Expression.CreateFromNode<float>(input)!;
            Assert.That(reference.ObjectId, Is.EqualTo(id));
            Assert.That(reference.PropertyPath, Is.EqualTo("Opacity"));
        }

        node["ObjectId"] = "invalid";
        Assert.Throws<JsonException>(() => Expression.CreateFromNode<float>(node));
    }

    [TestCase("\"abc\"")]
    [TestCase("Time > 1")]
    [TestCase("return \"abc\";")]
    [TestCase("if (Time > 1) return true; return 1.0;")]
    [TestCase("new Point(1, 2)")]
    [TestCase("'a'")]
    public void TryParse_WithIncompatibleResult_RejectsExpression(string source)
    {
        bool result = Expression.TryParse<float>(source, out var expression, out string? error);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.False);
            Assert.That(expression, Is.Null);
            Assert.That(error, Does.Contain("float"));
        });
    }

    [Test]
    public void ComponentExpression_TakesItsComponentOfTheValue()
    {
        Assert.That(
            ComponentExpression<Size, float>.TryParse(
                "new Size(Sin(Time) * 100, 50)",
                out var expressions,
                out string? error
            ),
            Is.True,
            error
        );

        var context = TestHelper.CreateExpressionContext(MediaTime.Zero);
        Assert.Multiple(() =>
        {
            Assert.That(expressions!.Select(expression => expression.Evaluate(context)), Is.EqualTo(new[] { 0f, 50f }));
            Assert.That(
                expressions!.Select(expression => expression.ExpressionString),
                Is.EqualTo(new[] { "(new Size(Sin(Time) * 100, 50)).Width", "(new Size(Sin(Time) * 100, 50)).Height" })
            );
        });
    }

    // What the source returns may come after statements, and only that takes the component.
    [TestCase("new Point(1, 2)", 1f, 2f)]
    [TestCase("var size = 30; new Point(size, size * 2)", 30f, 60f)]
    [TestCase("var size = 30; return new Point(size, size * 2);", 30f, 60f)]
    [TestCase("if (Time < 0) return new Point(1, 2); new Point(3, 4)", 3f, 4f)]
    [TestCase("if (Time >= 0) return new Point(1, 2); new Point(3, 4)", 1f, 2f)]
    [TestCase("Func<int, int> twice = x => { return x * 2; }; new Point(twice(1), 3)", 2f, 3f)]
    [TestCase("new Point(1, 2) // the position", 1f, 2f)]
    public void ComponentExpression_ExpressionStringIsAScriptOfTheComponent(string source, float x, float y)
    {
        Assert.That(
            ComponentExpression<Point, float>.TryParse(source, out var expressions, out string? error),
            Is.True,
            error
        );

        var context = TestHelper.CreateExpressionContext(MediaTime.Zero);
        var values = expressions!.Select(expression =>
        {
            Assert.That(
                Expression.TryParse<float>(expression.ExpressionString, out var scalar, out string? scalarError),
                Is.True,
                scalarError
            );
            return scalar!.Evaluate(context);
        });
        Assert.That(values, Is.EqualTo(new[] { x, y }));
    }

    [Test]
    public void ComponentExpression_RejectsWhatDoesNotReturnTheValue()
    {
        Assert.That(
            ComponentExpression<Size, float>.TryParse("new Point(1, 2)", out var expressions, out string? error),
            Is.False
        );
        Assert.That(expressions, Is.Null);
        Assert.That(error, Does.Contain("Size"));
    }

    [Test]
    public void ComponentExpression_RoundTripsThroughJson()
    {
        Assert.That(
            ComponentExpression<Point, float>.TryParse("new Point(1, 2)", out var expressions, out string? error),
            Is.True,
            error
        );

        var copy = Expression.CreateFromNode<float>(Expression.ToNode(expressions![1]));

        Assert.That(copy, Is.TypeOf<ComponentExpression<Point, float>>());
        var component = (IComponentExpression)copy!;
        Assert.Multiple(() =>
        {
            Assert.That(component.Source, Is.EqualTo("new Point(1, 2)"));
            Assert.That(component.Component, Is.EqualTo("Y"));
            Assert.That(component.ComponentIndex, Is.EqualTo(1));
            Assert.That(copy!.Evaluate(TestHelper.CreateExpressionContext(MediaTime.Zero)), Is.EqualTo(2f));
        });
    }

    // Three properties share a Vector3, which an expression names in full.
    [Test]
    public void ComponentExpression_TakesEachComponentOfAVector3AndRoundTripsThroughJson()
    {
        Assert.That(
            ComponentExpression<Vector3, float>.TryParse(
                "new System.Numerics.Vector3(1, 2, 3)",
                out var expressions,
                out string? error
            ),
            Is.True,
            error
        );
        var context = TestHelper.CreateExpressionContext(MediaTime.Zero);
        Assert.That(expressions!.Select(expression => expression.Evaluate(context)), Is.EqualTo(new[] { 1f, 2f, 3f }));

        var copy = Expression.CreateFromNode<float>(Expression.ToNode(expressions![2]));

        Assert.That(copy, Is.TypeOf<ComponentExpression<Vector3, float>>());
        Assert.Multiple(() =>
        {
            Assert.That(((IComponentExpression)copy!).Component, Is.EqualTo("Z"));
            Assert.That(((IComponentExpression)copy!).ComponentIndex, Is.EqualTo(2));
            Assert.That(copy!.Evaluate(context), Is.EqualTo(3f));
        });
    }

    [Test]
    public void ComponentExpression_ReportsAComponentTheValueDoesNotHave()
    {
        var expression = new ComponentExpression<Point, float>("new Point(1, 2)", "Depth");

        Assert.That(expression.Validate(out string? error), Is.False);
        Assert.That(error, Does.Contain("Depth"));
        Assert.Throws<ExpressionException>(() =>
            expression.Evaluate(TestHelper.CreateExpressionContext(MediaTime.Zero))
        );
    }

    [Test]
    public void ComponentExpression_KeepsTheKeyFramesBelowIt()
    {
        var property = new AnimatableProperty<float>(0);
        var animation = new KeyFrameAnimation<float>();
        property.SetKeyFrameAnimation(animation);
        Assert.That(
            ComponentExpression<Point, float>.TryParse("new Point(1, 2)", out var expressions, out string? error),
            Is.True,
            error
        );

        property.Expression = expressions![0];

        Assert.That(property.HasExpression, Is.True);
        Assert.That(property.GetKeyFrameAnimation(), Is.SameAs(animation));
        Assert.That(property.Expression, Is.TypeOf<ComponentExpression<Point, float>>());
    }

    [TestCase("1.25", 1.25f)]
    [TestCase("1.25m", 1.25f)]
    [TestCase("(int?)2", 2f)]
    [TestCase("null", 0f)]
    [TestCase("Console.WriteLine()", 0f)]
    [TestCase("return 2.5;", 2.5f)]
    [TestCase("string Text() { return \"ignored\"; } 2.5", 2.5f)]
    [TestCase("Func<string> text = () => { return \"ignored\"; }; 2.5", 2.5f)]
    [TestCase("object result = 2.5; result", 2.5f)]
    public void TryParse_WithSupportedConversion_PreservesEvaluation(string source, float expected)
    {
        Assert.That(Expression.TryParse<float>(source, out var expression, out string? error), Is.True, error);
        Assert.That(expression!.Evaluate(TestHelper.CreateExpressionContext(MediaTime.Zero)), Is.EqualTo(expected));
    }

    [TestCase("(string)null")]
    [TestCase("default(string)")]
    [TestCase("return (string)null;")]
    [TestCase("const string result = null; result")]
    public void TryParse_WithTypedNull_ReturnsDefaultValue(string source)
    {
        Assert.That(Expression.TryParse<float>(source, out var expression, out string? error), Is.True, error);
        Assert.That(expression!.Evaluate(TestHelper.CreateExpressionContext(MediaTime.Zero)), Is.Zero);
    }

    [TestCase("0", false)]
    [TestCase("-0.5", true)]
    public void TryParse_NumericToBool_PreservesConversion(string source, bool expected)
    {
        Assert.That(Expression.TryParse<bool>(source, out var expression, out string? error), Is.True, error);
        Assert.That(expression!.Evaluate(TestHelper.CreateExpressionContext(MediaTime.Zero)), Is.EqualTo(expected));
    }

    [Test]
    public void TryParse_WithReferenceAndGenericResults_AcceptsAssignableValues()
    {
        Assert.That(
            Expression.TryParse<IEnumerable<int>>("new[] { 1, 2 }", out var expression, out string? error),
            Is.True,
            error
        );
        Assert.That(
            expression!.Evaluate(TestHelper.CreateExpressionContext(MediaTime.Zero)),
            Is.EqualTo(new[] { 1, 2 })
        );
        Assert.That(Expression.TryParse<Beutl.Media.Brush>("new SolidColorBrush()", out _, out error), Is.True, error);
        Assert.That(Expression.TryParse<int?>("1", out _, out error), Is.True, error);
    }

    [Test]
    public void Validate_DoesNotExecuteTheScript()
    {
        Assert.That(
            Expression.TryParse<float>("throw new InvalidOperationException();", out _, out string? error),
            Is.True,
            error
        );
    }

    [Test]
    public void Constructor_WithValidExpression_ShouldNotThrow()
    {
        // Arrange & Act
        var expression = new StringExpression<double>("1 + 2");

        // Assert
        Assert.That(expression.ExpressionString, Is.EqualTo("1 + 2"));
    }

    [Test]
    public void Constructor_WithNullExpression_ShouldThrowArgumentNullException()
    {
        // Arrange & Act & Assert
        Assert.Throws<ArgumentNullException>(() => new StringExpression<double>(null!));
    }

    [Test]
    public void ResultType_ShouldReturnCorrectType()
    {
        // Arrange
        IExpression expression = new StringExpression<double>("1.0");

        // Assert
        Assert.That(expression.ResultType, Is.EqualTo(typeof(double)));
    }

    [Test]
    public void Validate_WithValidExpression_ShouldReturnTrue()
    {
        // Arrange
        var expression = new StringExpression<double>("1 + 2 * 3");

        // Act
        bool result = expression.Validate(out string? error);

        // Assert
        Assert.That(result, Is.True);
        Assert.That(error, Is.Null);
    }

    [Test]
    public void Validate_WithInvalidExpression_ShouldReturnFalse()
    {
        // Arrange
        var expression = new StringExpression<double>("invalid syntax ++");

        // Act
        bool result = expression.Validate(out string? error);

        // Assert
        Assert.That(result, Is.False);
        Assert.That(error, Is.Not.Null);
    }

    [TestCase("await System.Threading.Tasks.Task.Delay(1); 42")]
    [TestCase("await System.Threading.Tasks.Task.Delay(-1); 42")]
    public void Validate_WithAwait_ShouldRejectBeforeEvaluation(string script)
    {
        var expression = new StringExpression<int>(script);

        Assert.That(expression.Validate(out string? error), Is.False);
        Assert.That(error, Does.Contain("synchronous").And.Contain("await"));
        var context = TestHelper.CreateExpressionContext(MediaTime.Zero);
        Assert.That(
            () => expression.Evaluate(context),
            Throws.TypeOf<ExpressionException>().With.Message.Contains("synchronous")
        );
    }

    [TestCase(1)]
    [TestCase(-1)]
    public async Task Evaluate_WithAwait_ShouldFailWithoutBlockingTheDispatcher(int delay)
    {
        var dispatcher = Dispatcher.Spawn();
        dispatcher.Thread.IsBackground = true;
        try
        {
            await dispatcher
                .InvokeAsync(() =>
                {
                    var expression = new StringExpression<int>($"await System.Threading.Tasks.Task.Delay({delay}); 42");
                    var context = TestHelper.CreateExpressionContext(MediaTime.Zero);

                    Assert.That(() => expression.Evaluate(context), Throws.TypeOf<ExpressionException>());
                    Assert.That(expression.Validate(out string? error), Is.False);
                    Assert.That(error, Does.Contain("synchronous"));
                    Assert.That(new StringExpression<int>("21 * 2").Evaluate(context), Is.EqualTo(42));
                })
                .WaitAsync(TimeSpan.FromSeconds(10));

            await dispatcher.InvokeAsync(() => { }).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            dispatcher.Shutdown();
            Assert.That(dispatcher.Thread.Join(TimeSpan.FromSeconds(5)), Is.True);
        }
    }

    [Test]
    public void Evaluate_WithSimpleArithmetic_ShouldReturnCorrectResult()
    {
        // Arrange
        var expression = new StringExpression<double>("1 + 2 * 3");
        var context = TestHelper.CreateExpressionContext(MediaTime.Zero);

        // Act
        double result = expression.Evaluate(context);

        // Assert
        Assert.That(result, Is.EqualTo(7.0));
    }

    [Test]
    public void Evaluate_WithMathFunctions_ShouldWork()
    {
        // Arrange
        var expression = new StringExpression<double>("Sin(0.0)");
        var context = TestHelper.CreateExpressionContext(MediaTime.Zero);

        // Act
        double result = expression.Evaluate(context);

        // Assert
        Assert.That(result, Is.EqualTo(0.0).Within(0.0001));
    }

    [Test]
    public void Evaluate_WithTimeProperty_ShouldWork()
    {
        // Arrange
        var expression = new StringExpression<double>("Time");
        var context = TestHelper.CreateExpressionContext(MediaTime.FromSeconds(5));

        // Act
        double result = expression.Evaluate(context);

        // Assert
        Assert.That(result, Is.EqualTo(5.0));
    }

    [Test]
    public void Evaluate_WithInvalidExpression_ShouldThrowExpressionException()
    {
        // Arrange
        var expression = new StringExpression<double>("invalid syntax ++");
        var context = TestHelper.CreateExpressionContext(MediaTime.Zero);

        // Act & Assert
        Assert.Throws<ExpressionException>(() => expression.Evaluate(context));
    }

    [Test]
    public void Evaluate_WithIntExpression_ShouldWork()
    {
        // Arrange
        var expression = new StringExpression<int>("1 + 2");
        var context = TestHelper.CreateExpressionContext(MediaTime.Zero);

        // Act
        int result = expression.Evaluate(context);

        // Assert
        Assert.That(result, Is.EqualTo(3));
    }

    [Test]
    public void Evaluate_WithBoolExpression_ShouldWork()
    {
        // Arrange
        var expression = new StringExpression<bool>("1 > 0");
        var context = TestHelper.CreateExpressionContext(MediaTime.Zero);

        // Act
        bool result = expression.Evaluate(context);

        // Assert
        Assert.That(result, Is.True);
    }

    [Test]
    public void Evaluate_WithStringExpression_ShouldWork()
    {
        // Arrange
        var expression = new StringExpression<string>("\"Hello\"");
        var context = TestHelper.CreateExpressionContext(MediaTime.Zero);

        // Act
        string result = expression.Evaluate(context);

        // Assert
        Assert.That(result, Is.EqualTo("Hello"));
    }

    [Test]
    public void ToString_ShouldReturnExpressionString()
    {
        // Arrange
        var expression = new StringExpression<double>("1 + 2");

        // Act
        string result = expression.ToString();

        // Assert
        Assert.That(result, Is.EqualTo("1 + 2"));
    }

    [Test]
    public void Create_ShouldCreateExpressionWithCorrectString()
    {
        // Act
        var expression = Expression.Create<double>("1 + 2");

        // Assert
        Assert.That(expression.ExpressionString, Is.EqualTo("1 + 2"));
    }

    [Test]
    public void TryParse_WithValidExpression_ShouldReturnTrue()
    {
        // Act
        bool result = Expression.TryParse<double>("1 + 2", out var expression, out string? error);

        // Assert
        Assert.That(result, Is.True);
        Assert.That(expression, Is.Not.Null);
        Assert.That(error, Is.Null);
    }

    [Test]
    public void TryParse_WithInvalidExpression_ShouldReturnFalse()
    {
        // Act
        bool result = Expression.TryParse<double>("invalid ++", out var expression, out string? error);

        // Assert
        Assert.That(result, Is.False);
        Assert.That(expression, Is.Null);
        Assert.That(error, Is.Not.Null);
    }
}
