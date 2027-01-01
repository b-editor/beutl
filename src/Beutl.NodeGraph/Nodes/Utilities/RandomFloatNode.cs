using Beutl.NodeGraph.Composition;

namespace Beutl.NodeGraph.Nodes.Utilities;

public partial class RandomSingleNode : GraphNode
{
    public RandomSingleNode()
    {
        Value = AddOutput<float>("Value", NodePortDisplays.Value);
        Maximum = AddInput<float>("Maximum", NodePortDisplays.Maximum);
        Minimum = AddInput<float>("Minimum", NodePortDisplays.Minimum);
        Maximum.Property?.SetValue(1);
    }

    public OutputPort<float> Value { get; }

    public InputPort<float> Maximum { get; }

    public InputPort<float> Minimum { get; }

    public partial class Resource
    {
        public override void Update(GraphCompositionContext context)
        {
            float value = Random.Shared.NextSingle();
            Value = value * Maximum + (1 - value) * Minimum;
        }
    }
}

// The one that the menus offer. What its value goes to takes it in a type of its own.
public partial class RandomDoubleNode : GraphNode
{
    public RandomDoubleNode()
    {
        Value = AddOutput<double>("Value", NodePortDisplays.Value);
        Maximum = AddInput<double>("Maximum", NodePortDisplays.Maximum);
        Minimum = AddInput<double>("Minimum", NodePortDisplays.Minimum);
        WholeNumbers = AddInput<bool>("WholeNumbers", NodePortDisplays.WholeNumbers);
        Maximum.Property?.SetValue(1);
    }

    public OutputPort<double> Value { get; }

    public InputPort<double> Maximum { get; }

    public InputPort<double> Minimum { get; }

    public InputPort<bool> WholeNumbers { get; }

    public partial class Resource
    {
        public override void Update(GraphCompositionContext context)
        {
            double value = Random.Shared.NextDouble();
            Value = WholeNumbers ? PickWhole(value, Minimum, Maximum) : value * Maximum + (1 - value) * Minimum;
        }
    }

    // One of the whole numbers between the two, which can both come up, for a value from 0 to below 1.
    internal static double PickWhole(double value, double one, double other)
    {
        double low = Math.Ceiling(Math.Min(one, other));
        double high = Math.Max(Math.Floor(Math.Max(one, other)), low);
        return Math.Min(Math.Floor(low + value * (high - low + 1)), high);
    }
}

public partial class RandomInt32Node : GraphNode
{
    public RandomInt32Node()
    {
        Value = AddOutput<int>("Value", NodePortDisplays.Value);
        Maximum = AddInput<int>("Maximum", NodePortDisplays.Maximum);
        Minimum = AddInput<int>("Minimum", NodePortDisplays.Minimum);
        Maximum.Property?.SetValue(100);
    }

    public OutputPort<int> Value { get; }

    public InputPort<int> Maximum { get; }

    public InputPort<int> Minimum { get; }

    public partial class Resource
    {
        public override void Update(GraphCompositionContext context)
        {
            Value = Maximum <= Minimum ? Random.Shared.Next(Maximum, Minimum) : Random.Shared.Next(Minimum, Maximum);
        }
    }
}

public partial class RandomInt64Node : GraphNode
{
    public RandomInt64Node()
    {
        Value = AddOutput<long>("Value", NodePortDisplays.Value);
        Maximum = AddInput<long>("Maximum", NodePortDisplays.Maximum);
        Minimum = AddInput<long>("Minimum", NodePortDisplays.Minimum);
        Maximum.Property?.SetValue(100);
    }

    public OutputPort<long> Value { get; }

    public InputPort<long> Maximum { get; }

    public InputPort<long> Minimum { get; }

    public partial class Resource
    {
        public override void Update(GraphCompositionContext context)
        {
            Value = Maximum <= Minimum ? Random.Shared.NextInt64(Maximum, Minimum) : Random.Shared.NextInt64(Minimum, Maximum);
        }
    }
}
