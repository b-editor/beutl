using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Engine;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.Editor.Services;

// The value that a placement shows for an input of its scene, ready to be edited: the one the placement has, or a copy of the
// scene's, which the first edit makes the placement's. That goes into the history as one step with the edit. Where the
// placement has only some of the properties, as an agent can give it, the copy has these from there.
internal sealed class PlacedSceneInput : IDisposable
{
    private readonly IScenePlacement _placement;
    private readonly Scene _scene;
    private readonly Func<MediaTime> _getTime;
    // The placement's own value while it has only some of the properties.
    private SceneInputValue? _partial;
    // The one that Value took the place of.
    private SceneInputValue? _replacedPartial;
    private bool _takesSceneValue;
    private bool _isKeeping;
    private bool _isDisposed;

    public PlacedSceneInput(IScenePlacement placement, Scene scene, SceneInput input, Func<MediaTime> getTime)
    {
        _placement = placement;
        _scene = scene;
        Input = input;
        _getTime = getTime;
        Show(Find());
        input.Edited += OnInputEdited;
        placement.TimeRange.Edited += OnTimeRangeEdited;
    }

    // Raised when Value starts or ends to be the placement's own, also where IsChanged stays.
    public event EventHandler? IsChangedChanged;

    // Raised when Value is another object.
    public event EventHandler? Replaced;

    public IScenePlacement Placement => _placement;

    public SceneInput Input { get; }

    public SceneInputValue Value { get; private set; }

    // Whether the placement has a value of its own.
    public bool IsChanged => IsKept || _partial is not null;

    // Whether Value is that one, and not a copy that an edit has yet to make it.
    public bool IsKept => Value.DraftFor is null;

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

    // An edit that ends where it began, such as a picker's that is dismissed, leaves the placement what it had before: the scene's
    // value, or its own for some of the properties.
    public void ReleaseUnchanged()
    {
        if (!IsKept) return;

        SceneInputValue value = Value;
        FollowPartial(_replacedPartial);
        if (!JsonNode.DeepEquals(Describe(value), Describe(CreateCopy())))
        {
            FollowPartial(null);
            return;
        }

        value.DraftFor = _placement;
        _isKeeping = true;
        try
        {
            _placement.InputValues.Remove(value);
            if (_partial is not null) _placement.InputValues.Add(_partial);
        }
        finally
        {
            _isKeeping = false;
        }

        CopyRoot.Hold(value, _placement);
        IsChangedChanged?.Invoke(this, EventArgs.Empty);
    }

    // Follows what the placement has now, as after an undo.
    public void Update()
    {
        SceneInputValue? own = Find();
        if (_isDisposed || _isKeeping || ReferenceEquals(own, IsKept ? Value : _partial)) return;

        Show(own);
        Replaced?.Invoke(this, EventArgs.Empty);
    }

    // Shows the scene's value again after something moved it in time.
    public void Refresh()
    {
        if (!IsKept) TakeSceneValue(Value);
    }

    // Shows it again after the time or another value of the placement changed, where it depends on these.
    public void RefreshDerived()
    {
        if (!IsKept && IsDerived) TakeSceneValue(Value);
    }

    public void Dispose()
    {
        _isDisposed = true;
        Input.Edited -= OnInputEdited;
        _placement.TimeRange.Edited -= OnTimeRangeEdited;
        FollowPartial(null);
    }

    // The placement's value, unless it is one for what the input was before, which has none of its properties.
    private SceneInputValue? Find()
        => _placement.InputValues.FirstOrDefault(value => value.InputId.Value == Input.Id.Value) is { } own
           && (Fits(own) || Match(own, Input).Any()) ? own : null;

    // The properties that both have, which the frame goes by as well.
    private static IEnumerable<(IProperty From, IProperty To)> Match(SceneInputContent from, SceneInputContent to)
        => from.GetValueProperties().Join(to.GetValueProperties(), static property => (property.Name, property.ValueType),
            static property => (property.Name, property.ValueType), static (own, other) => (own, other));

    [MemberNotNull(nameof(Value))]
    private void Show(SceneInputValue? own)
    {
        FollowPartial(own is not null && !Fits(own) ? own : null);
        Value = own is not null && _partial is null ? own : CreateCopy();
    }

    private void FollowPartial(SceneInputValue? partial)
    {
        if (_partial is not null) _partial.Edited -= OnPartialEdited;
        _partial = partial;
        if (_partial is not null) _partial.Edited += OnPartialEdited;
    }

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
        _replacedPartial = _partial;
        FollowPartial(null);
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
            if (_partial is null) return;

            foreach ((IProperty from, IProperty to) in Match(_partial, copy))
                ElementSettings.Copy(from, to);
        }
        finally
        {
            _takesSceneValue = false;
        }
    }

    private void OnInputEdited(object? sender, EventArgs e)
    {
        if (IsKept) return;

        if (Fits(Value))
        {
            TakeSceneValue(Value);
            return;
        }

        // The input holds another kind of value now.
        Show(Find());
        Replaced?.Invoke(this, EventArgs.Empty);
    }

    private void OnPartialEdited(object? sender, EventArgs e)
    {
        if (!Fits(_partial!))
        {
            TakeSceneValue(Value);
            return;
        }

        Show(_partial);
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
