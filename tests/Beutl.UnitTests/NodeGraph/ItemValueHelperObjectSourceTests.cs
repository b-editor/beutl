using Beutl.Graphics;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Composition;

namespace Beutl.UnitTests.NodeGraph;

// A switch or an expression holds its value as an object, so the conversions read the type of the value itself.
[TestFixture]
public sealed class ItemValueHelperObjectSourceTests
{
    [Test]
    public void NumberInput_ConvertsANumberOfAnotherType()
    {
        AssertConverts<float>(42, 42f);
        AssertConverts<int>(2.75, 2);
        AssertConverts<double>(3L, 3d);
        AssertConverts<byte>((short)7, (byte)7);
        AssertConverts<decimal>(1.5f, 1.5m);
        AssertConverts<int>('A', 65);
    }

    [Test]
    public void StructInput_ConvertsANumber()
    {
        AssertConverts(2, new Thickness(2, 2));
        AssertConverts(2, new Vector(2, 2));
        AssertConverts(2, new Point(2, 2));
        AssertConverts(2, new Size(2, 2));
        AssertConverts(2, new Rect(2, 2, 2, 2));
        AssertConverts(2.5, new PixelPoint(2, 2));
        AssertConverts(2.5, new PixelSize(2, 2));
        AssertConverts(2.5, new PixelRect(2, 2, 2, 2));
        AssertConverts(1.5, MediaTime.FromSeconds(1.5));
    }

    [Test]
    public void StructInput_ConvertsARelatedStruct()
    {
        AssertConverts(new Size(1, 2), new Vector(1, 2));
        AssertConverts(new Point(1, 2), new Vector(1, 2));
        AssertConverts(new Size(1, 2), new Point(1, 2));
        AssertConverts(new Vector(1, 2), new Point(1, 2));
        AssertConverts(new Point(1, 2), new Size(1, 2));
        AssertConverts(new Vector(1, 2), new Size(1, 2));
        AssertConverts(new Size(1, 2), new Rect(new Size(1, 2)));
        AssertConverts(new PixelSize(1, 2), new PixelPoint(1, 2));
        AssertConverts(new PixelPoint(1, 2), new PixelSize(1, 2));
        AssertConverts(new PixelSize(1, 2), new PixelRect(new PixelSize(1, 2)));
    }

    [Test]
    public void StructInput_ParsesAString()
    {
        AssertParses(new Thickness(1, 2));
        AssertParses(new Vector(1, 2));
        AssertParses(new Point(1, 2));
        AssertParses(new Size(1, 2));
        AssertParses(new Rect(1, 2, 3, 4));
        AssertParses(new PixelPoint(1, 2));
        AssertParses(new PixelSize(1, 2));
        AssertParses(new PixelRect(1, 2, 3, 4));
    }

    [Test]
    public void Input_TakesAValueOfItsOwnTypeAndRefusesOthers()
    {
        AssertConverts(new Point(1, 2), new Point(1, 2));
        AssertConverts(5f, 5f);

        using IItemValue input = new InputPort<Point>().CreateItemValue();
        Assert.Multiple(() =>
        {
            Assert.That(input.PropagateFrom(new ItemValue<object?>()), Is.EqualTo(PropagateResult.Failed));
            Assert.That(input.PropagateFrom(new ItemValue<object?> { Value = "none" }), Is.EqualTo(PropagateResult.Failed));
            Assert.That(input.PropagateFrom(new ItemValue<object?> { Value = true }), Is.EqualTo(PropagateResult.Failed));
        });
    }

    private static void AssertParses<T>(T expected) => AssertConverts(expected!.ToString()!, expected);

    private static void AssertConverts<T>(object source, T expected)
    {
        using IItemValue input = new InputPort<T>().CreateItemValue();

        PropagateResult result = input.PropagateFrom(new ItemValue<object?> { Value = source });

        Assert.That(result, Is.EqualTo(PropagateResult.Converted), $"{source.GetType().Name} -> {typeof(T).Name}");
        Assert.That(input.GetBoxed(), Is.EqualTo(expected), $"{source.GetType().Name} -> {typeof(T).Name}");
    }
}
