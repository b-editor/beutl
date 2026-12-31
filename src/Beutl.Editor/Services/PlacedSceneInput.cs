using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Engine;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.Editor.Services;

// The value that a placement shows for an input of its scene, ready to be edited: the one the placement has, or a copy of the
// scene's, which the first edit makes the placement's. That goes into the history as one step with the edit.
internal sealed class PlacedSceneInput : IDisposable
{
    private readonly IScenePlacement _placement;
    private readonly Scene _scene;
    private readonly Func<MediaTime> _getTime;
    private bool _takesSceneValue;
    private bool _isKeeping;
    private bool _isDisposed;

    public PlacedSceneInput(IScenePlacement placement, Scene scene, SceneInput input, Func<MediaTime> getTime)
    {
        _placement = placement;
        _scene = scene;
        Input = input;
        _getTime = getTime;
        Value = Find() ?? CreateCopy();
        input.Edited += OnInputEdited;
        placement.TimeRange.Edited += OnTimeRangeEdited;
    }

    // Raised when Value starts or ends to be the placement's own.
    public event EventHandler? IsChangedChanged;

    // Raised when Value is another object.
    public event EventHandler? Replaced;

    public IScenePlacement Placement => _placement;

    public SceneInput Input { get; }

    public SceneInputValue Value { get; private set; }

    // Whether the placement has a value of its own.
    public bool IsChanged => Value.DraftFor is null;

    // Whether what the scene's value shows here depends on more than its own keyframes: on the time and on other inputs, or on a
    // place in the scene that moves, also against the timeline.
    private bool IsDerived
        => _placement.TimeMapping.Any(property => property is IExpressionProperty { HasExpression: true })
           || Input.GetValueProperties().Any(property => property is IExpressionProperty { HasExpression: true }
                                                         || !_placement.RunsWithTimeline && property.GetPropertyAnimation() is not null);

    // Makes the value the placement's, also without an edit, for a place that shows nothing but what is in the project.
    public void Keep() => Keep(Value);

    // Lets the placement show the scene's value again.
    public void Revert() => RemoveValues();

    // An edit that ends where it began, such as a picker's that is dismissed, leaves the scene's value to the placement.
    public void ReleaseUnchanged()
    {
        if (!IsChanged) return;

        SceneInputValue value = Value;
        if (!JsonNode.DeepEquals(Describe(value), Describe(CreateCopy()))) return;

        value.DraftFor = _placement;
        _placement.InputValues.Remove(value);
        CopyRoot.Hold(value, _placement);
        IsChangedChanged?.Invoke(this, EventArgs.Empty);
    }

    // Follows what the placement has now, as after an undo.
    public void Update()
    {
        SceneInputValue? own = Find();
        if (_isDisposed || _isKeeping || ReferenceEquals(own, IsChanged ? Value : null)) return;

        Value = own ?? CreateCopy();
        Replaced?.Invoke(this, EventArgs.Empty);
    }

    // Shows the scene's value again after something moved it in time.
    public void Refresh()
    {
        if (!IsChanged) TakeSceneValue(Value);
    }

    // Shows it again after the time or another value of the placement changed, where it depends on these.
    public void RefreshDerived()
    {
        if (!IsChanged && IsDerived) TakeSceneValue(Value);
    }

    public void Dispose()
    {
        _isDisposed = true;
        Input.Edited -= OnInputEdited;
        _placement.TimeRange.Edited -= OnTimeRangeEdited;
    }

    // The placement's value, unless it is one for what the input was before.
    private SceneInputValue? Find()
        => _placement.InputValues.FirstOrDefault(value => value.InputId.Value == Input.Id.Value) is { } own && Fits(own) ? own : null;

    private bool Fits(SceneInputValue value)
        => value.GetValueProperties().Select(property => (property.Name, property.ValueType))
            .SequenceEqual(Input.GetValueProperties().Select(property => (property.Name, property.ValueType)));

    private SceneInputValue CreateCopy()
    {
        var copy = new SceneInputValue { InputId = { Value = Input.Id.Value }, DraftFor = _placement };
        copy.PropertyNames.AddRange(Input.PropertyNames);
        if (Input.GetValueProperties() is [var first, ..])
            copy.Holder.Value = (EngineObject)Activator.CreateInstance(first.GetOwnerObject()!.GetType())!;
        CopyRoot.Hold(copy, _placement);
        TakeSceneValue(copy);
        // An edit can still come after the row is gone, as when a property to link to is picked elsewhere.
        copy.Edited += (_, _) =>
        {
            if (!_takesSceneValue) Keep(copy);
        };
        return copy;
    }

    private void Keep(SceneInputValue copy)
    {
        if (copy.DraftFor is null) return;

        copy.DraftFor = null;
        _isKeeping = true;
        try
        {
            RemoveValues();
            CopyRoot.Release(copy);
            _placement.InputValues.Add(copy);
        }
        finally
        {
            _isKeeping = false;
        }

        IsChangedChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RemoveValues()
    {
        foreach (SceneInputValue value in _placement.InputValues.Where(value => value.InputId.Value == Input.Id.Value).ToArray())
            _placement.InputValues.Remove(value);
    }

    private void TakeSceneValue(SceneInputValue copy)
    {
        if (copy.Holder.Value is not { } holder) return;

        _takesSceneValue = true;
        try
        {
            // The clock that the copy's keyframes go by, which it gets from the placement once it is there.
            holder.TimeRange.Value = _placement.TimeRange.Value;
            SceneInputOperations.TakeSceneValue(_placement, _scene, Input, copy, _getTime());
        }
        finally
        {
            _takesSceneValue = false;
        }
    }

    private void OnInputEdited(object? sender, EventArgs e)
    {
        if (IsChanged) return;

        if (Fits(Value))
        {
            TakeSceneValue(Value);
            return;
        }

        // The input holds another kind of value now.
        Value = CreateCopy();
        Replaced?.Invoke(this, EventArgs.Empty);
    }

    private void OnTimeRangeEdited(object? sender, EventArgs e) => Refresh();

    // The root of a copy, without which its keyframes would not go by the clock of the object that holds them. What an expression
    // of the copy refers to is in the hierarchy of the placement.
    private sealed class CopyRoot(IHierarchicalRoot? project) : Hierarchical, IHierarchicalRoot, IChildObjectSource
    {
        public event EventHandler<IHierarchical>? DescendantAttached;

        public event EventHandler<IHierarchical>? DescendantDetached;

        public static void Hold(SceneInputValue copy, IScenePlacement placement)
            => ((IModifiableHierarchical)new CopyRoot(placement.FindHierarchicalRoot())).AddChild(copy);

        public static void Release(SceneInputValue copy)
            => (copy.HierarchicalParent as CopyRoot)?.HierarchicalChildren.Remove(copy);

        public void OnDescendantAttached(IHierarchical descendant) => DescendantAttached?.Invoke(this, descendant);

        public void OnDescendantDetached(IHierarchical descendant) => DescendantDetached?.Invoke(this, descendant);

        IEnumerable<object?> IChildObjectSource.GetChildObjects() => [.. HierarchicalChildren, project];
    }

    // What a value holds, without the Ids that each copy has of its own.
    private static JsonNode? Describe(SceneInputValue value)
    {
        JsonNode? json = value.Holder.Value is { } holder ? CoreSerializer.SerializeToJsonObject(holder) : null;
        RemoveIds(json);
        return json;
    }

    private static void RemoveIds(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                obj.Remove(nameof(CoreObject.Id));
                foreach ((_, JsonNode? member) in obj)
                    RemoveIds(member);
                break;
            case JsonArray array:
                foreach (JsonNode? item in array)
                    RemoveIds(item);
                break;
        }
    }
}
