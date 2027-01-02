using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Beutl.Animation;
using Beutl.Editor;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.NodeGraph.Composition;
using Beutl.PropertyAdapters;

namespace Beutl.NodeGraph;

public interface IEnginePropertyBackedInputPort
{
    void CopyFrom(IItemValue itemValue);
}

internal interface IConnectionExpressionController
{
    bool NeedsExpressionUpdate(bool enabled);

    void SyncExpression();
}

internal interface IDocumentPortValueSynchronizer
{
    bool QueueDocumentValue(IItemValue itemValue);

    void ApplyPendingDocumentValue();

    void CancelPendingDocumentValue();
}

public class EnginePropertyBackedInputPort<T> : InputPort<T>, IEnginePropertyBackedInputPort, IConnectionExpressionController, IDocumentPortValueSynchronizer
{
    private readonly Lock _pendingValueLock = new();
    private IProperty<T>? _property;
    private bool _hasPendingValue;
    private T? _pendingValue;

    protected EnginePropertyBackedInputPort()
    {
    }

    public EnginePropertyBackedInputPort(EngineObject obj, IProperty<T> property)
    {
        BindProperty(obj, property);
    }

    protected void BindProperty(EngineObject obj, IProperty<T> property)
    {
        if (ReferenceEquals(_property, property)) return;
        UnbindProperty();
        Name.Value = property.Name;
        Display.Value = property.GetAttributes()?.OfType<DisplayAttribute>().FirstOrDefault();
        _property = property;
        property.Edited += OnTargetEdited;
        IPropertyAdapter<T> adapter;
        if (property is AnimatableProperty<T> animatableProperty)
        {
            adapter = new AnimatablePropertyAdapter<T>(animatableProperty, obj);
        }
        else if (property is SimpleProperty<T> simpleProperty)
        {
            adapter = new SimplePropertyAdapter<T>(simpleProperty, obj);
        }
        else
        {
            adapter = new EnginePropertyAdapter<T>(property, obj);
        }

        Property = adapter;
        if (!Connection.Value.IsNull) UpdateExpression();
    }

    protected void UnbindProperty()
    {
        if (_property != null)
        {
            _property.Edited -= OnTargetEdited;
            if (!Connection.Value.IsNull
                && _property is IExpressionProperty<T> { Expression: NodePortExpression<T> expression } property
                && !HasOtherConnectedInput())
            {
                using var suppression = HistoryReplay.Enter();
                property.Expression = expression.Replaced;
            }
        }

        ClearPendingDocumentValue();
        _property = null;
        Property = null;
    }

    private void OnTargetEdited(object? sender, EventArgs e) => RaiseEdited();

    private bool HasOtherConnectedInput(bool acceptedOnly = false)
    {
        GraphNode? node = this.FindHierarchicalParent<GraphNode>();
        IEnumerable<IInputPort>? inputs = node?.FindHierarchicalParent<GraphModel>() is { } graph
            ? graph.EnumerateConnectedInputs() : node?.GetConnectedInputs();
        // Rebinding can be in progress, so compare live targets rather than the topology cache.
        return inputs?.Any(input => input != this
            && ReferenceEquals(input.Property?.GetEngineProperty(), _property)
            && (!acceptedOnly || input.FindHierarchicalParent<GraphNode>()?.CanConnectInput(input) == true)) == true;
    }

    private void UpdateExpression()
    {
        if (_property is not IExpressionProperty<T> property) return;
        // Observers must update their previous-expression state, but this derived change must not
        // be recorded separately from the connection (or replayed on a replaced object). The user's
        // expression rides along in the port expression, so undoing the connection gives it back.
        using var suppression = HistoryReplay.Enter();
        if (!Connection.Value.IsNull)
        {
            if (property.Expression is not NodePortExpression<T> exp)
            {
                exp = new NodePortExpression<T> { Replaced = property.Expression };
                ApplyPendingValueTo(exp);
                property.Expression = exp;
            }
            else
            {
                ApplyPendingValueTo(exp);
            }
        }
        else if (property.Expression is NodePortExpression<T> expression && !HasOtherConnectedInput())
        {
            property.Expression = expression.Replaced;
        }
    }

    private void ApplyPendingValueTo(NodePortExpression<T> exp)
    {
        lock (_pendingValueLock)
        {
            if (!_hasPendingValue) return;
            T? value = _pendingValue;
            _pendingValue = default;
            _hasPendingValue = false;
            exp.Value = value;
        }
    }

    bool IConnectionExpressionController.NeedsExpressionUpdate(bool enabled)
    {
        if (_property is not IExpressionProperty<T> property) return false;
        if (enabled)
        {
            if (!Connection.Value.IsNull) return property.Expression is not NodePortExpression<T>;
            return property.Expression is NodePortExpression<T> && !HasOtherConnectedInput();
        }

        return property.Expression is NodePortExpression<T> && !HasOtherConnectedInput(acceptedOnly: true);
    }

    void IConnectionExpressionController.SyncExpression()
    {
        // Re-check acceptance live on the document thread so a stale callback queued before recovery
        // never tears down an expression that is now valid again.
        bool enabled = this.FindHierarchicalParent<GraphNode>() is { } node && node.CanConnectInput(this);
        if (enabled)
        {
            UpdateExpression();
        }
        else
        {
            ClearPendingDocumentValue();
            if (_property is IExpressionProperty<T> { Expression: NodePortExpression<T> expression } property
                && !HasOtherConnectedInput(acceptedOnly: true))
            {
                using var suppression = HistoryReplay.Enter();
                property.Expression = expression.Replaced;
            }
        }
    }

    private void ClearPendingDocumentValue()
    {
        lock (_pendingValueLock)
        {
            _pendingValue = default;
            _hasPendingValue = false;
        }
    }

    bool IDocumentPortValueSynchronizer.QueueDocumentValue(IItemValue itemValue)
    {
        if (itemValue is not ItemValue<T> typed) return false;

        lock (_pendingValueLock)
        {
            if (Connection.Value.IsNull || _property is not IExpressionProperty<T> property)
                return false;

            if (_hasPendingValue)
            {
                // A document-thread callback is already queued for this port; overwrite the pending slot
                // so that the callback applies the latest evaluation (e.g. 10 -> 20 -> 10 leaves 10).
                _pendingValue = typed.Value;
                return false;
            }

            if (property.Expression is NodePortExpression<T> exp
                && EqualityComparer<T>.Default.Equals(exp.Value, typed.Value))
            {
                return false;
            }

            _pendingValue = typed.Value;
            _hasPendingValue = true;
            return true;
        }
    }

    void IDocumentPortValueSynchronizer.ApplyPendingDocumentValue()
    {
        lock (_pendingValueLock)
        {
            if (!_hasPendingValue) return;
            T? value = _pendingValue;
            _pendingValue = default;
            _hasPendingValue = false;

            if (!Connection.Value.IsNull && _property is IExpressionProperty<T> { Expression: NodePortExpression<T> exp })
            {
                exp.Value = value;
            }
        }
    }

    void IDocumentPortValueSynchronizer.CancelPendingDocumentValue() => ClearPendingDocumentValue();

    public void CopyFrom(IItemValue itemValue)
    {
        if (itemValue is not ItemValue<T> typed) return;
        lock (_pendingValueLock)
        {
            _pendingValue = default;
            _hasPendingValue = false;
            if (!Connection.Value.IsNull && _property is IExpressionProperty<T> { Expression: NodePortExpression<T> exp })
            {
                exp.Value = typed.Value;
            }
        }
    }

    private protected override void OnConnectionChanged()
    {
        base.OnConnectionChanged();
        ClearPendingDocumentValue();
        UpdateExpression();
    }
}

/// <summary>Identifies an expression supplied by a node connection rather than a user formula.</summary>
public interface INodePortExpression : IExpression;

// Lets the non-generic converter read and write the replaced expression.
internal interface IReplacedExpressionHolder
{
    JsonNode? ReplacedToNode();

    void ReplacedFromNode(JsonNode node);
}

[JsonConverter(typeof(NodePortExpressionJsonConverter))]
public class NodePortExpression<T> : IReplacingExpression<T>, INodePortExpression, IReplacedExpressionHolder
{
    public T? Value { get; set; }

    /// <summary>
    /// Gets the expression the connection replaced, which the property gets back once nothing is connected to it.
    /// </summary>
    public IExpression<T>? Replaced { get; internal set; }

    IExpression<T> IReplacingExpression<T>.WithReplaced(IExpression<T>? replaced)
        => new NodePortExpression<T> { Value = Value, Replaced = replaced };

    public string ExpressionString => "[NodePort Connected]";

    public bool Validate(out string? error)
    {
        error = null;
        return true;
    }

    public T Evaluate(ExpressionContext context)
    {
        if (context.PropertyOverrides is { } overrides)
        {
            if (context.CurrentProperty is IProperty<T> currentProperty
                && overrides.TryGetValue(currentProperty, out T overrideValue))
            {
                return overrideValue;
            }

            if (overrides.IsNodePortSuppressed(context.CurrentProperty))
            {
                if (Replaced is { } replaced)
                {
                    return replaced.Evaluate(context);
                }

                if (context.CurrentProperty is IProperty<T> fallbackProperty)
                {
                    return fallbackProperty.Value;
                }
            }
        }

        return Value!;
    }

    // Keyframes below the connection are written under "Animations".
    JsonNode? IReplacedExpressionHolder.ReplacedToNode()
    {
        return Replaced is null or IPropertyAnimation<T> ? null : Expression.ToNode(Replaced);
    }

    void IReplacedExpressionHolder.ReplacedFromNode(JsonNode node)
    {
        Replaced = Expression.CreateFromNode<T>(node);
    }
}

// The connection supplies the value, so only the expression it replaced is written.
internal class NodePortExpressionJsonConverter : JsonConverter<IExpression>
{
    private const string ReplacedKey = "Replaced";

    public override bool CanConvert(Type typeToConvert)
    {
        return typeToConvert.GetGenericTypeDefinition() == typeof(NodePortExpression<>);
    }

    public override IExpression? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var node = JsonNode.Parse(ref reader);
        if (node is not JsonObject obj) throw new JsonException();

        // typeToConvertはNodePortExpression
        var expression = Activator.CreateInstance(typeToConvert) as IExpression;
        if (expression is IReplacedExpressionHolder holder && obj[ReplacedKey] is { } replaced)
        {
            holder.ReplacedFromNode(replaced);
        }

        return expression;
    }

    public override void Write(Utf8JsonWriter writer, IExpression value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        if (value is IReplacedExpressionHolder holder && holder.ReplacedToNode() is { } replaced)
        {
            writer.WritePropertyName(ReplacedKey);
            replaced.WriteTo(writer, options);
        }

        writer.WriteEndObject();
    }
}
