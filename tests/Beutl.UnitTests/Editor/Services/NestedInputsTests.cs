using System.Reflection;
using Beutl.Editor.Services.Captions;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Graphics3D;
using Beutl.ProjectSystem;

namespace Beutl.UnitTests.Editor.Services;

[TestFixture]
public class NestedInputsTests
{
    [Test]
    public void TheSubtitleTextOfACardInA3DSceneIsFound()
    {
        var text = new TextBlock();
        var element = new Element();
        element.AddObject(
            new Scene3D
            {
                Objects =
                {
                    new Group3D
                    {
                        Children =
                        {
                            new DrawableObject3D { Children = { new DrawableGroup { Children = { text } } } },
                        },
                    },
                },
            }
        );

        Assert.That(CaptionTextUtilities.FindTextBlocks(element), Is.EqualTo(new[] { text }));
    }

    // A container the editor's walks do not know would hide what it holds from slip, cut detection and subtitles.
    [Test]
    public void EveryFlowOperatorThatHoldsObjectsListsThem()
    {
        Type[] holders = typeof(IFlowInputOperator)
            .Assembly.GetTypes()
            .Where(type =>
                !type.IsAbstract
                && type.IsAssignableTo(typeof(IFlowInputOperator))
                && type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                    .Any(property =>
                        property.PropertyType.IsGenericType
                        && property.PropertyType.GetGenericTypeDefinition() == typeof(IListProperty<>)
                        && property.PropertyType.GenericTypeArguments[0].IsAssignableTo(typeof(EngineObject))
                    )
            )
            .ToArray();

        Assert.That(holders, Is.Not.Empty);
        Assert.That(holders.Where(type => !type.IsAssignableTo(typeof(INestedInputs))), Is.Empty);
    }
}
