using System.Collections.Specialized;
using System.Text.Json.Nodes;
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
    private readonly List<(
        SceneInputValue Value,
        NotifyCollectionChangedEventHandler PropertyNamesHandler,
        EventHandler<PropertyValueChangedEventArgs<EngineObject?>> HolderHandler)> _watchedValues = [];
    private SceneInputValue? _covered;
    private (SceneInputValue Value, int Index)[]? _replaced;
    private SceneInputValue? _replacedCovered;
    private bool _takesSceneValue;
    private bool _isKeeping;
    private bool _isDisposed;

    public PlacedSceneInput(IScenePlacement placement, Scene scene, SceneInput input, Func<MediaTime> getTime)
    {
        _placement = placement;
        _scene = scene;
        Input = input;
        _getTime = getTime;
        Value = null!;
        SceneInputValue? own = FindOwnValue();
        if (own is not null && IsExactFit(own, Input))
        {
            Value = own;
        }
        else if (own is not null && Covers(own, Input))
        {
            Value = CreateCopy(own);
            SetCovered(own);
        }
        else
        {
            Value = CreateCopy(null);
        }

        input.Edited += OnInputEdited;
        input.PropertyNames.CollectionChanged += OnInputPropertyNamesChanged;
        placement.TimeRange.Edited += OnTimeRangeEdited;
        UpdateWatchedValues();
    }

    // Raised when Value starts or ends to be the placement's own.
    public event EventHandler? IsChangedChanged;

    // Raised when Value is another object, or the holder of it is.
    public event EventHandler? Replaced;

    public SceneInput Input { get; }

    public SceneInputValue Value { get; private set; }

    // Whether the placement has a value of its own that the field shows.
    public bool IsChanged => _covered is not null || Value.DraftFor is null;

    // Whether what the scene's value shows here depends on more than its own keyframes: on the time and on other inputs, or on a
    // place in the scene that moves.
    private bool IsDerived
        => _placement.TimeMapping.Any(property => property is IExpressionProperty { HasExpression: true })
           || Input.GetValueProperties().Any(property => property is IExpressionProperty { HasExpression: true });

    // Makes the value the placement's, also without an edit, for a place that shows nothing but what is in the project.
    public void Keep() => Keep(Value);

    // Lets the placement show the scene's value again.
    public void Revert()
    {
        ClearRestore();
        RemoveValues();
        Update();
    }

    // An edit that ends where it began, such as a picker's that is dismissed, leaves the scene's value to the placement.
    public void ReleaseUnchanged()
    {
        if (!IsChanged) return;

        SceneInputValue value = Value;
        SceneInputValue? covered = _replacedCovered;
        SceneInputValue expected = CreateContents(covered);
        if (!JsonNode.DeepEquals(Describe(value), Describe(expected)))
        {
            ClearRestore();
            return;
        }

        (SceneInputValue Value, int Index)[] replaced = _replaced ?? [];
        _isKeeping = true;
        try
        {
            value.DraftFor = _placement;
            _placement.InputValues.Remove(value);
            if (covered is not null)
            {
                foreach ((SceneInputValue item, int index) in replaced.OrderBy(entry => entry.Index))
                    _placement.InputValues.Insert(Math.Min(index, _placement.InputValues.Count), item);
            }

            // The dismissed copy stays detached: a root again would keep an expression that read it alive.
            SetCovered(covered);
            ClearRestore();
        }
        finally
        {
            _isKeeping = false;
        }

        UpdateWatchedValues();
        IsChangedChanged?.Invoke(this, EventArgs.Empty);
    }

    // Follows what the placement has now, as after an undo.
    public void Update() => Synchronize(inputEdited: false);

    // Shows the scene's value again after something moved it in time.
    public void Refresh()
    {
        if (_isDisposed) return;

        if (!IsChanged)
            TakeValue(Value, null, copyPlacement: false);
        else if (_covered is not null)
            TakeValue(Value, _covered, copyPlacement: false);
    }

    // Shows it again after the time or another value of the placement changed, where it depends on these.
    public void RefreshDerived()
    {
        if (_isDisposed || _isKeeping) return;

        if (!IsChanged)
        {
            if (IsDerived)
                TakeValue(Value, null, copyPlacement: false);
        }
        else if (_covered is not null && IsDerived)
        {
            TakeValue(Value, _covered, copyPlacement: false);
        }
    }

    public void Dispose()
    {
        _isDisposed = true;
        Input.Edited -= OnInputEdited;
        Input.PropertyNames.CollectionChanged -= OnInputPropertyNamesChanged;
        _placement.TimeRange.Edited -= OnTimeRangeEdited;
        foreach ((
                     SceneInputValue value,
                     NotifyCollectionChangedEventHandler propertyNamesHandler,
                     EventHandler<PropertyValueChangedEventArgs<EngineObject?>> holderHandler) in _watchedValues)
        {
            value.PropertyNames.CollectionChanged -= propertyNamesHandler;
            value.Holder.ValueChanged -= holderHandler;
        }
        _watchedValues.Clear();
        SetCovered(null);
    }

    // The placement's value for this input, whether or not what it shows already covers it, chosen as the frame chooses:
    // the first value with a value property and an input whose holder is there.
    private SceneInputValue? FindOwnValue()
        => _placement.InputValues.FirstOrDefault(value => value.InputId.Value == Input.Id.Value
            && value.HasValueForSubstitution(_scene));

    private void UpdateWatchedValues()
    {
        if (_isDisposed) return;

        for (int i = _watchedValues.Count - 1; i >= 0; i--)
        {
            (
                SceneInputValue value,
                NotifyCollectionChangedEventHandler propertyNamesHandler,
                EventHandler<PropertyValueChangedEventArgs<EngineObject?>> holderHandler) = _watchedValues[i];
            if (value.InputId.Value != Input.Id.Value
                || !_placement.InputValues.Any(own => ReferenceEquals(own, value)))
            {
                value.PropertyNames.CollectionChanged -= propertyNamesHandler;
                value.Holder.ValueChanged -= holderHandler;
                _watchedValues.RemoveAt(i);
            }
        }

        foreach (SceneInputValue value in _placement.InputValues)
        {
            if (value.InputId.Value == Input.Id.Value
                && !_watchedValues.Any(watched => ReferenceEquals(watched.Value, value)))
            {
                NotifyCollectionChangedEventHandler propertyNamesHandler = (_, _) => OnPlacementValuePropertyNamesChanged(value);
                EventHandler<PropertyValueChangedEventArgs<EngineObject?>> holderHandler = (_, _) => OnPlacementValueHolderChanged(value);
                value.PropertyNames.CollectionChanged += propertyNamesHandler;
                value.Holder.ValueChanged += holderHandler;
                _watchedValues.Add((value, propertyNamesHandler, holderHandler));
            }
        }
    }

    private static bool IsExactFit(SceneInputValue value, SceneInput input)
        => value.GetValueProperties().Select(property => (property.Name, property.ValueType))
            .SequenceEqual(input.GetValueProperties().Select(property => (property.Name, property.ValueType)));

    // Whether value gives at least one property of input, each with its name and its type.
    private static bool Covers(SceneInputValue value, SceneInput input)
    {
        IReadOnlyList<IProperty> valueProperties = value.GetValueProperties();
        if (valueProperties.Count == 0) return false;

        IReadOnlyList<IProperty> inputProperties = input.GetValueProperties();
        return valueProperties.Any(property => MatchesInput(property, inputProperties));
    }

    private static bool MatchesInput(IProperty property, IReadOnlyList<IProperty> inputProperties)
        => inputProperties.Any(candidate => candidate.Name == property.Name && candidate.ValueType == property.ValueType);

    private bool FitsInput(SceneInputValue value) => IsExactFit(value, Input);

    // Decides again which value the field shows, after the placement or the input changed.
    private void Synchronize(bool inputEdited, bool rebuildCovered = false)
    {
        if (_isDisposed) return;
        UpdateWatchedValues();
        if (_isKeeping) return;

        SceneInputValue? own = FindOwnValue();
        if (own is not null && IsExactFit(own, Input))
        {
            if (Value.DraftFor is null && ReferenceEquals(Value, own))
            {
                if (_covered is not null) SetCovered(null);
                return;
            }

            ClearRestore();
            SetCovered(null);
            Value = own;
            Replaced?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (own is not null && Covers(own, Input))
        {
            if (!rebuildCovered && _covered is not null && ReferenceEquals(_covered, own)
                && Value.DraftFor is not null && FitsInput(Value))
            {
                if (inputEdited)
                    TakeValue(Value, own, copyPlacement: false);
                return;
            }

            SceneInputValue draft = CreateCopy(own);
            ClearRestore();
            SetCovered(own);
            Value = draft;
            Replaced?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (_covered is null && Value.DraftFor is not null && FitsInput(Value))
        {
            if (inputEdited)
                TakeValue(Value, null, copyPlacement: false);
            return;
        }

        SceneInputValue copy = CreateCopy(null);
        ClearRestore();
        SetCovered(null);
        Value = copy;
        Replaced?.Invoke(this, EventArgs.Empty);
    }

    private SceneInputValue CreateCopy(SceneInputValue? covered)
    {
        SceneInputValue copy = CreateContents(covered);
        CopyRoot.Hold(copy, _placement);
        // An edit can still come after the row is gone, as when a property to link to is picked elsewhere.
        // Writes replayed by history target a dismissed copy too: reset it to what it shows rather than keeping it.
        copy.Edited += (_, _) =>
        {
            if (_takesSceneValue) return;

            if (HistoryReplay.IsReplaying)
            {
                if (copy.DraftFor is not null && ReferenceEquals(copy, Value))
                    TakeValue(copy, _covered, copyPlacement: _covered is not null);
                return;
            }

            Keep(copy);
        };
        return copy;
    }

    private SceneInputValue CreateContents(SceneInputValue? covered)
    {
        var copy = new SceneInputValue { InputId = { Value = Input.Id.Value }, DraftFor = _placement };
        copy.PropertyNames.AddRange(Input.PropertyNames);
        if (Input.GetValueProperties() is [var first, ..])
        {
            var holder = (EngineObject)Activator.CreateInstance(first.GetOwnerObject()!.GetType())!;
            // The copy takes the place of the value it covers, so expressions that read its holder keep its Id.
            if (covered?.Holder.Value is { } coveredHolder)
                holder.Id.Value = coveredHolder.Id.Value;
            copy.Holder.Value = holder;
        }

        TakeValue(copy, covered, copyPlacement: covered is not null);
        return copy;
    }

    private void Keep(SceneInputValue copy)
    {
        if (copy.DraftFor is null) return;

        SceneInputValue? covered = ReferenceEquals(copy, Value) ? _covered : null;
        (SceneInputValue Value, int Index)[]? removed = null;
        if (covered is not null)
        {
            removed = [.. _placement.InputValues
                .Select((value, index) => (value, index))
                .Where(item => item.value.InputId.Value == Input.Id.Value)];
        }

        copy.DraftFor = null;
        _isKeeping = true;
        try
        {
            if (covered is not null)
            {
                _replaced = removed;
                _replacedCovered = covered;
            }
            else
            {
                ClearRestore();
            }

            SetCovered(null);
            RemoveValues();
            CopyRoot.Release(copy);
            _placement.InputValues.Add(copy);
        }
        finally
        {
            _isKeeping = false;
        }

        UpdateWatchedValues();
        IsChangedChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RemoveValues()
    {
        foreach (SceneInputValue value in _placement.InputValues.Where(value => value.InputId.Value == Input.Id.Value).ToArray())
            _placement.InputValues.Remove(value);
    }

    private void TakeValue(SceneInputValue copy, SceneInputValue? covered, bool copyPlacement)
    {
        if (copy.Holder.Value is not { } holder) return;

        _takesSceneValue = true;
        try
        {
            // The clock that the copy's keyframes go by, which it gets from the placement once it is there.
            holder.TimeRange.Value = _placement.TimeRange.Value;
            IReadOnlySet<string>? coveredNames = null;
            if (covered is not null)
            {
                IReadOnlyList<IProperty> inputProperties = Input.GetValueProperties();
                coveredNames = covered.GetValueProperties()
                    .Where(property => MatchesInput(property, inputProperties))
                    .Select(property => property.Name)
                    .ToHashSet();
            }
            SceneInputOperations.TakeSceneValue(_placement, _scene, Input, copy, _getTime(), coveredNames);
            if (covered is not null && copyPlacement)
                SceneInputOperations.TakePlacementValue(covered, copy);
        }
        finally
        {
            _takesSceneValue = false;
        }
    }

    private void SyncCovered(SceneInputValue copy, SceneInputValue covered)
    {
        if (copy.Holder.Value is not { } holder) return;

        _takesSceneValue = true;
        try
        {
            holder.TimeRange.Value = _placement.TimeRange.Value;
            SceneInputOperations.TakePlacementValue(covered, copy);
        }
        finally
        {
            _takesSceneValue = false;
        }
    }

    private void OnCoveredEdited(object? sender, EventArgs e)
    {
        if (_isDisposed || _isKeeping || _covered is not { } covered) return;

        SceneInputValue? own = FindOwnValue();
        if (!ReferenceEquals(own, covered) || IsExactFit(covered, Input) || !Covers(covered, Input)
            || Value.DraftFor is null || !FitsInput(Value))
        {
            Synchronize(inputEdited: false);
            return;
        }

        SyncCovered(Value, covered);
    }

    private void OnInputEdited(object? sender, EventArgs e) => Synchronize(inputEdited: true);

    private void OnInputPropertyNamesChanged(object? sender, NotifyCollectionChangedEventArgs e)
        => Synchronize(inputEdited: true);

    private void OnPlacementValuePropertyNamesChanged(SceneInputValue value)
    {
        if (_isDisposed || _isKeeping || value.InputId.Value != Input.Id.Value)
            return;

        Synchronize(inputEdited: false, rebuildCovered: ReferenceEquals(_covered, value));
    }

    private void OnPlacementValueHolderChanged(SceneInputValue value)
    {
        if (_isDisposed || _isKeeping || value.InputId.Value != Input.Id.Value)
            return;

        SceneInputValue shown = Value;
        bool rebuildCovered = ReferenceEquals(_covered, value);
        Synchronize(inputEdited: false, rebuildCovered);
        if (ReferenceEquals(Value, shown) && ReferenceEquals(shown, value)
            && !rebuildCovered && shown.DraftFor is null)
        {
            Replaced?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnTimeRangeEdited(object? sender, EventArgs e) => Refresh();

    private void SetCovered(SceneInputValue? covered)
    {
        if (ReferenceEquals(_covered, covered)) return;
        if (_covered is not null)
            _covered.Edited -= OnCoveredEdited;
        _covered = covered;
        if (covered is not null && !_isDisposed)
            covered.Edited += OnCoveredEdited;
    }

    private void ClearRestore()
    {
        _replaced = null;
        _replacedCovered = null;
    }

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
