using System.Reflection;
using Beutl.Audio;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics3D;
using Beutl.ProjectSystem;

namespace Beutl.PublicApiContractTests;

// An extension flow operator opts into timeline missing-input warnings by describing the input it needs,
// any nested content that satisfies it, and the warning to show (#4543).
[TestFixture]
public sealed class FlowInputWarningExtensionContractTests
{
    [Test]
    public void ExtensionOperator_DescribesItsInputAndWarningThroughThePublicContract()
    {
        var operatorObject = new PluginFlowOperator();
        IFlowInputOperator operatorContract = operatorObject;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(operatorContract, Is.InstanceOf<IFlowOperator>());
            Assert.That(operatorContract.RequiredInput, Is.EqualTo(FlowInputKind.Drawable));
            Assert.That(operatorContract.ConsumedInputs, Is.EqualTo(FlowInputKind.Drawable));
            Assert.That(operatorContract.HasNestedInput, Is.False);
            Assert.That(
                operatorContract.MissingInputMessage,
                Is.EqualTo("Plugin flow operator needs a visual input ({0}).")
            );
        }

        operatorObject.Children.Add(new RectShape());
        Assert.That(operatorContract.HasNestedInput, Is.True);
    }

    [Test]
    public void OptionalContractMembers_DefaultForExternalImplementations()
    {
        IFlowInputOperator operatorContract = new MinimalFlowInputOperator();
        MethodInfo consumed = typeof(IFlowInputOperator)
            .GetProperty(nameof(IFlowInputOperator.ConsumedInputs))!
            .GetMethod!;
        MethodInfo nested = typeof(IFlowInputOperator)
            .GetProperty(nameof(IFlowInputOperator.HasNestedInput))!
            .GetMethod!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(operatorContract.RequiredInput, Is.EqualTo(FlowInputKind.Object3D));
            Assert.That(operatorContract.ConsumedInputs, Is.EqualTo(FlowInputKind.Object3D));
            Assert.That(operatorContract.HasNestedInput, Is.False);
            Assert.That(operatorContract.MissingInputMessage, Is.EqualTo("Needs input for {0}."));
            Assert.That(consumed.IsAbstract, Is.False);
            Assert.That(nested.IsAbstract, Is.False);
        }
    }

    [Test]
    public void ExistingFlowOperatorImplementations_StaySourceCompatibleAndDoNotOptIn()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                typeof(IFlowOperator).GetMembers(
                    BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly
                ),
                Is.Empty
            );
            Assert.That(typeof(IFlowOperator).GetInterfaces(), Is.Empty);
            Assert.That(typeof(IFlowInputOperator).IsAssignableFrom(typeof(LegacyPluginFlowOperator)), Is.False);
        }

        var legacy = new LegacyPluginFlowOperator();
        var element = new Element { Start = { Value = MediaTime.Zero }, Length = { Value = MediaTime.FromSeconds(2) } };
        element.AddObject(legacy);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(element.Objects.OfType<PortalObject>().Single(), Is.TypeOf<PortalObject>());
            Assert.That(element.Objects.Last(), Is.SameAs(legacy));
        }
    }

    [Test]
    public void BuiltInFlowInputOperators_ImplementThePublicContract()
    {
        Type[] builtIns =
        [
            typeof(Scene3D),
            typeof(DrawableGroup),
            typeof(DrawableDecorator),
            typeof(DrawableTimeController),
            typeof(SoundGroup),
            typeof(DrawableObject3D),
            typeof(Extrusion3D),
        ];

        Assert.That(builtIns.All(type => typeof(IFlowInputOperator).IsAssignableFrom(type)), Is.True);
        Assert.That(
            FlowInputKind.Any,
            Is.EqualTo(FlowInputKind.Drawable | FlowInputKind.Object3D | FlowInputKind.Light3D | FlowInputKind.Sound)
        );
    }

    private sealed class MinimalFlowInputOperator : IFlowInputOperator
    {
        public FlowInputKind RequiredInput => FlowInputKind.Object3D;

        public string MissingInputMessage => "Needs input for {0}.";
    }
}

public sealed partial class PluginFlowOperator : Drawable, IFlowInputOperator
{
    public PluginFlowOperator()
    {
        ScanProperties<PluginFlowOperator>();
    }

    [SuppressResourceClassGeneration]
    public IListProperty<Drawable> Children { get; } = Property.CreateList<Drawable>();

    public FlowInputKind RequiredInput => FlowInputKind.Drawable;

    public FlowInputKind ConsumedInputs => FlowInputKind.Drawable;

    public bool HasNestedInput => Children.Count > 0;

    public string MissingInputMessage => "Plugin flow operator needs a visual input ({0}).";

    public new partial class Resource : Drawable.Resource
    {
        protected override Size MeasureCore(Size availableSize) => Size.Empty;

        protected override void OnDraw(GraphicsContext2D context) { }
    }
}

public sealed partial class LegacyPluginFlowOperator : Drawable, IFlowOperator
{
    public new partial class Resource : Drawable.Resource
    {
        protected override Size MeasureCore(Size availableSize) => Size.Empty;

        protected override void OnDraw(GraphicsContext2D context) { }
    }
}
