using Beutl.Composition;
using Beutl.Editor.PropertyEditors;
using Beutl.Engine;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

// Which inputs of a scene its pictures use and which its sounds, directly or through another input. One that only the code of an
// expression names is not known to be used.
internal sealed class SceneInputUses
{
    private readonly Dictionary<Guid, SceneInput> _inputs = [];
    private readonly Dictionary<IProperty, SceneInput> _links = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<SceneInput> _pictures = [];
    private readonly HashSet<SceneInput> _sounds = [];

    public SceneInputUses(Scene scene)
    {
        foreach (SceneInput input in scene.Inputs)
        {
            if (input.Holder.Value is { } holder) _inputs.TryAdd(holder.Id.Value, input);
        }

        if (_inputs.Count == 0) return;

        foreach (EngineObject content in scene.Children.SelectMany(element => element.Objects))
        {
            CompositionTarget target = content.GetCompositionTarget();
            if (target != CompositionTarget.Audio) Add(content, _pictures);
            if (target != CompositionTarget.Graphics) Add(content, _sounds);
        }
    }

    public bool IsUsedByPictures(SceneInput input) => _pictures.Contains(input);

    public bool IsUsedBySounds(SceneInput input) => _sounds.Contains(input);

    // Whether an edit of the scene can have changed the uses. The links are expressions, and they come and go with the objects that
    // hold them. A value or a time that changes, as all the while something is dragged, says nothing about them.
    public bool CanChangeWith(object? sender, EventArgs e) => sender switch
    {
        Scene => true,
        Element => e is not ElementEditedEventArgs,
        IListProperty => true,
        IProperty property => property.ValueType.IsAssignableTo(typeof(CoreObject))
                              || !ReferenceEquals(FindInput(property), _links.GetValueOrDefault(property)),
        _ => false,
    };

    private SceneInput? FindInput(IProperty property)
        => PropertyLinks.FindLinkedObjectId(property) is { } id ? _inputs.GetValueOrDefault(id) : null;

    private void Add(CoreObject content, HashSet<SceneInput> used)
    {
        foreach (IProperty property in ChildObjects.Walk(content, static obj => obj is ProjectItem)
                     .OfType<CoreObject>().SelectMany(obj => obj.Properties))
        {
            if (FindInput(property) is not { } input) continue;

            _links[property] = input;
            if (used.Add(input)) Add(input.Holder.Value!, used);
        }
    }
}
