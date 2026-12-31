using System.Collections.Specialized;
using System.ComponentModel.DataAnnotations;
using Beutl.Editor;
using Beutl.Engine;
using Beutl.ProjectSystem;

namespace Beutl.NodeGraph;

// A port for one property of the value of an input of a scene.
internal interface ISceneInputPort : INodePort
{
    bool IsConnected { get; }

    bool StandsFor(SceneInput input, IProperty property);

    // name goes into the file, and label is what the editor shows.
    void Rename(string name, string label);
}

// Keeps a port in a node for each property of the inputs of a scene, in the order of the scene. The ports follow from the scene, so
// the history does not record them. Those that went are held here: an undo that brings an input back finds the port its wires were at.
internal sealed class SceneInputPorts(GraphNode node, Func<int> getStart, Func<SceneInput, IProperty, ISceneInputPort> create)
{
    private readonly List<ISceneInputPort> _gone = [];
    private readonly List<SceneInput> _watched = [];
    private bool _isUpdating;

    public Scene? Scene { get; private set; }

    // Without a scene, only the ports with a wire stay.
    public void Follow(Scene? scene)
    {
        if (!ReferenceEquals(Scene, scene))
        {
            Leave();
            Scene = scene;
            if (scene is not null) scene.Inputs.CollectionChanged += OnInputsChanged;
        }

        Update();
    }

    public void Leave()
    {
        if (Scene is not null) Scene.Inputs.CollectionChanged -= OnInputsChanged;
        Scene = null;
        Watch([]);
    }

    public static string GetLabel(SceneInput input, IProperty property)
        => input.PropertyNames.Count > 1 ? $"{input.Name.Value} {Property.GetLocalizedName(property)}" : input.Name.Value;

    private void OnInputsChanged(object? sender, NotifyCollectionChangedEventArgs e) => Update();

    private void OnInputChanged(object? sender, EventArgs e) => Update();

    private void Update()
    {
        if (_isUpdating) return;

        _isUpdating = true;
        try
        {
            SceneInput[] inputs = Scene is null ? [] : [.. Scene.Inputs];
            Watch(inputs);
            using IDisposable unrecorded = HistoryReplay.Enter();
            Arrange(inputs);
        }
        finally
        {
            _isUpdating = false;
        }
    }

    private void Arrange(SceneInput[] inputs)
    {
        ISceneInputPort[] current = [.. node.Items.OfType<ISceneInputPort>()];
        var ports = new List<ISceneInputPort>();
        foreach (SceneInput input in inputs)
        {
            foreach (IProperty property in input.GetValueProperties())
            {
                ISceneInputPort port = current.FirstOrDefault(item => item.StandsFor(input, property)) ?? TakeGone(input, property);
                string name = input.PropertyNames.Count > 1 ? $"{input.Name.Value} {property.Name}" : input.Name.Value;
                port.Rename(name, GetLabel(input, property));
                ports.Add(port);
            }
        }

        // A wire keeps its port, also one to an input that is not there, such as in a graph that came from another scene.
        ports.AddRange(current.Where(port => port.IsConnected).Except(ports));

        foreach (ISceneInputPort port in current.Except(ports))
        {
            node.Items.Remove(port);
            _gone.Add(port);
        }

        int start = getStart();
        for (int i = 0; i < ports.Count; i++)
        {
            int index = node.Items.IndexOf(ports[i]);
            if (index < 0)
                node.Items.Insert(start + i, ports[i]);
            else if (index != start + i)
                node.Items.Move(index, start + i);
        }
    }

    private ISceneInputPort TakeGone(SceneInput input, IProperty property)
    {
        if (_gone.Find(item => item.StandsFor(input, property)) is not { } port) return create(input, property);

        _gone.Remove(port);
        return port;
    }

    private void Watch(IReadOnlyList<SceneInput> inputs)
    {
        foreach (SceneInput input in _watched)
        {
            input.Name.ValueChanged -= OnInputChanged;
            input.Holder.ValueChanged -= OnInputChanged;
            input.PropertyNames.CollectionChanged -= OnInputChanged;
        }

        _watched.Clear();
        _watched.AddRange(inputs);
        foreach (SceneInput input in _watched)
        {
            input.Name.ValueChanged += OnInputChanged;
            input.Holder.ValueChanged += OnInputChanged;
            input.PropertyNames.CollectionChanged += OnInputChanged;
        }
    }

    public static DisplayAttribute CreateDisplay(string label) => new() { Name = label };
}
