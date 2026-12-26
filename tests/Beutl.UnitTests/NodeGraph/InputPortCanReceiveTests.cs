using Beutl.Editor.Components.NodeGraphTab.ViewModels;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shaders;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes.Shaders;

namespace Beutl.UnitTests.NodeGraph;

[TestFixture]
public class InputPortCanReceiveTests
{
    [TestCase(typeof(float), typeof(float), true)]
    [TestCase(typeof(float), typeof(double), true)]
    [TestCase(typeof(char), typeof(int), true)]
    [TestCase(typeof(float), typeof(MediaTime), true)]
    [TestCase(typeof(float), typeof(Point), true)]
    [TestCase(typeof(Size), typeof(Point), true)]
    [TestCase(typeof(PixelSize), typeof(PixelRect), true)]
    [TestCase(typeof(float?), typeof(float), true)]
    [TestCase(typeof(float), typeof(float?), true)]
    [TestCase(typeof(RenderNode), typeof(Drawable), true)]
    [TestCase(typeof(Matrix), typeof(Transform), true)]
    [TestCase(typeof(RenderNode), typeof(ShaderGraphValue<ShaderImage>), true)]
    [TestCase(typeof(ShaderGraphValue<ShaderImage>), typeof(RenderNode), true)]
    [TestCase(typeof(Color), typeof(float), false)]
    [TestCase(typeof(Color), typeof(Point), false)]
    [TestCase(typeof(Rect), typeof(Point), false)]
    [TestCase(typeof(float), typeof(Color), false)]
    [TestCase(typeof(float), typeof(char), false)]
    [TestCase(typeof(Color), typeof(Transform), false)]
    [TestCase(typeof(Color), typeof(Drawable), false)]
    [TestCase(typeof(float), typeof(RenderNode), false)]
    [TestCase(typeof(ShaderGraphValue<ShaderBuffer>), typeof(RenderNode), false)]
    [TestCase(typeof(ShaderGraphValue<ShaderPassResult>), typeof(RenderNode), false)]
    [TestCase(typeof(ShaderImageParametersValue), typeof(RenderNode), false)]
    [TestCase(typeof(ShaderSampledImageValue), typeof(RenderNode), true)]
    [TestCase(typeof(IShaderGraphValue), typeof(RenderNode), true)]
    public void CanReceive_FollowsTheConversionsAnInputMakes(Type output, Type input, bool expected)
    {
        Assert.That(CreateInput(input).CanReceive(output), Is.EqualTo(expected));
    }

    // Parsing succeeds for some strings only, so the connection is allowed and may fail at evaluation.
    [TestCase(typeof(Point), true)]
    [TestCase(typeof(Thickness), true)]
    [TestCase(typeof(PixelRect), true)]
    [TestCase(typeof(float), false)]
    [TestCase(typeof(MediaTime), false)]
    [TestCase(typeof(Color), false)]
    public void CanReceive_AllowsAStringThatTheInputParses(Type input, bool expected)
    {
        Assert.That(CreateInput(input).CanReceive(typeof(string)), Is.EqualTo(expected));
    }

    // The value of an object output, as a switch or an expression gives, is known only at evaluation.
    [TestCase(typeof(float))]
    [TestCase(typeof(Color))]
    [TestCase(typeof(Drawable))]
    [TestCase(typeof(ShaderGraphValue<ShaderImage>))]
    public void CanReceive_AllowsAnObjectOutput(Type input)
    {
        Assert.Multiple(() =>
        {
            Assert.That(CreateInput(input).CanReceive(typeof(object)), Is.True);
            Assert.That(CreateListInput(input).CanReceive(typeof(object)), Is.True);
        });
    }

    [TestCase(typeof(Animal), typeof(Dog), true, Description = "A base class may hold the subclass")]
    [TestCase(typeof(Dog), typeof(Animal), true)]
    [TestCase(typeof(IPet), typeof(Animal), true, Description = "A subclass of Animal may be a pet")]
    [TestCase(typeof(Animal), typeof(IPet), true)]
    [TestCase(typeof(IPet), typeof(Stone), false, Description = "A sealed class that is no pet")]
    [TestCase(typeof(Stone), typeof(Animal), false)]
    [TestCase(typeof(object), typeof(Stone), true)]
    [TestCase(typeof(Color), typeof(object), true)]
    public void CanReceive_AllowsAValueThatMayBeOfTheInputType(Type output, Type input, bool expected)
    {
        Assert.Multiple(() =>
        {
            Assert.That(CreateInput(input).CanReceive(output), Is.EqualTo(expected));
            Assert.That(CreateListInput(input).CanReceive(output), Is.EqualTo(expected));
        });
    }

    // A list collects the values as they are, without the conversions a single input makes.
    [TestCase(typeof(float), typeof(float), true)]
    [TestCase(typeof(ShaderGraphValue<ShaderImage>), typeof(RenderNode), true)]
    [TestCase(typeof(float), typeof(double), false)]
    [TestCase(typeof(float), typeof(Point), false)]
    [TestCase(typeof(string), typeof(Point), false)]
    [TestCase(typeof(RenderNode), typeof(Drawable), false)]
    [TestCase(typeof(RenderNode), typeof(ShaderGraphValue<ShaderImage>), false)]
    [TestCase(typeof(ShaderGraphValue<ShaderBuffer>), typeof(RenderNode), false)]
    [TestCase(typeof(ShaderGraphValue<ShaderPassResult>), typeof(RenderNode), false)]
    [TestCase(typeof(ShaderGraphValue<ShaderBuffer>), typeof(object), true)]
    public void CanReceive_InAList_TakesValuesAsTheyAre(Type output, Type input, bool expected)
    {
        Assert.That(CreateListInput(input).CanReceive(output), Is.EqualTo(expected));
    }

    // The editor suggests only guaranteed conversions, so each of them must also be allowed to connect.
    [Test]
    public void CanReceive_AllowsEveryConversionTheEditorSuggests()
    {
        Type[] types =
        [
            typeof(byte),
            typeof(sbyte),
            typeof(short),
            typeof(ushort),
            typeof(int),
            typeof(uint),
            typeof(long),
            typeof(ulong),
            typeof(nint),
            typeof(nuint),
            typeof(Int128),
            typeof(UInt128),
            typeof(Half),
            typeof(float),
            typeof(double),
            typeof(decimal),
            typeof(char),
            typeof(bool),
            typeof(string),
            typeof(object),
            typeof(MediaTime),
            typeof(Thickness),
            typeof(Vector),
            typeof(Point),
            typeof(Size),
            typeof(Rect),
            typeof(PixelPoint),
            typeof(PixelSize),
            typeof(PixelRect),
            typeof(Color),
            typeof(Matrix),
            typeof(Transform),
            typeof(Drawable),
            typeof(RenderNode),
            typeof(ShaderGraphValue<ShaderImage>),
            typeof(float?),
            typeof(Point?),
        ];

        var missing = new List<string>();
        foreach (Type input in types)
        {
            IInputPort port = CreateInput(input);
            foreach (Type output in types)
            {
                if (CompatibleNodeFinder.CanPropagate(output, input) && !port.CanReceive(output))
                    missing.Add($"{output.Name} -> {input.Name}");
            }
        }

        Assert.That(missing, Is.Empty);
    }

    [Test]
    public void CanReceive_NullOutputType_Throws()
    {
        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentNullException>(() => new InputPort<float>().CanReceive(null!));
            Assert.Throws<ArgumentNullException>(() => new ListInputPort<float>().CanReceive(null!));
        });
    }

    private static IInputPort CreateInput(Type type) =>
        (IInputPort)Activator.CreateInstance(typeof(InputPort<>).MakeGenericType(type))!;

    private static IInputPort CreateListInput(Type type) =>
        (IInputPort)Activator.CreateInstance(typeof(ListInputPort<>).MakeGenericType(type))!;

    public interface IPet;

    public class Animal;

    public class Dog : Animal, IPet;

    public sealed class Stone;
}
