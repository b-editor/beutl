using System.ComponentModel.DataAnnotations;
using System.Reactive.Linq;
using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.Reactive;
using Beutl.Serialization;
using Reactive.Bindings;

namespace Beutl.NodeGraph;

public sealed class NodePropertyAdapter<T> : IAnimatablePropertyAdapter<T>, IChildObjectSource
{
    private readonly ReactivePropertySlim<T?> _rxProperty = new();
    private KeyFrameAnimation<T>? _animation;
    private CoreObject? _owner;
    private readonly DisplayAttribute? _display;

    // For tests, which start an adapter with a value or an animation.
    internal NodePropertyAdapter(string name, T? value, KeyFrameAnimation<T>? animation)
    {
        Name = name;
        Animation = animation;
        ObserveAnimation = new AnimationObservable(this);
        _rxProperty.Value = value;
    }

    public NodePropertyAdapter(string name) : this(name, null)
    {
    }

    public NodePropertyAdapter(string name, DisplayAttribute? display)
    {
        Name = name;
        _display = display;
        ObserveAnimation = new AnimationObservable(this);
    }

    IEnumerable<object?> IChildObjectSource.GetChildObjects()
        => ChildObjects.MayHoldObjects(typeof(T)) ? [_rxProperty.Value, _animation] : [_animation];

    // The port the value and the animation belong to, as what an engine property holds belongs to its owner.
    // An edit inside them finds its element through that.
    internal CoreObject? Owner
    {
        get => _owner;
        set
        {
            if (ReferenceEquals(_owner, value)) return;

            PropertyValueOwnership.Reparent(_owner, _rxProperty.Value, default(T));
            PropertyValueOwnership.Reparent(_owner, _animation, default(KeyFrameAnimation<T>));
            _owner = value;
            PropertyValueOwnership.Reparent(_owner, default(T), _rxProperty.Value);
            PropertyValueOwnership.Reparent(_owner, default(KeyFrameAnimation<T>), _animation);
        }
    }

    private sealed class AnimationObservable(NodePropertyAdapter<T> adapter) : LightweightObservableBase<KeyFrameAnimation<T>?>
    {
        private KeyFrameAnimation<T>? _prevAnimation = adapter.Animation;

        protected override void Subscribed(IObserver<KeyFrameAnimation<T>?> observer, bool first)
        {
            base.Subscribed(observer, first);
            observer.OnNext(adapter.Animation);
        }

        protected override void Deinitialize()
        {
            adapter.Edited -= Setter_Edited;
        }

        protected override void Initialize()
        {
            // The animation can have changed while nobody observed it, as when a file was loaded.
            _prevAnimation = adapter.Animation;
            adapter.Edited += Setter_Edited;
        }

        private void Setter_Edited(object? sender, EventArgs e)
        {
            if (_prevAnimation != adapter.Animation)
            {
                PublishNext(adapter.Animation);
                _prevAnimation = adapter.Animation;
            }
        }
    }

    public KeyFrameAnimation<T>? Animation
    {
        get => _animation;
        set
        {
            if (_animation != value)
            {
                if (_animation != null)
                {
                    _animation.Edited -= OnAnimationEdited;
                }

                PropertyValueOwnership.Reparent(_owner, _animation, value);
                _animation = value;

                if (value != null)
                {
                    value.Edited += OnAnimationEdited;
                }

                Edited?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public IObservable<KeyFrameAnimation<T>?> ObserveAnimation { get; }

    public bool SupportsExpression => false;

    public IExpression<T>? Expression
    {
        get => null;
        set
        {
            if (value != null)
                throw new NotSupportedException("Expressions are not supported in NodeGraph.");
        }
    }

    public bool HasExpression => false;

    public IObservable<IExpression<T>?> ObserveExpression { get; } = Observable.ReturnThenNever<IExpression<T>?>(null);

    public Type ImplementedType => typeof(NodePropertyAdapter<T>);

    public Type PropertyType => typeof(T);

    public string Name { get; }

    public string DisplayName
    {
        get => field ?? _display?.GetName() ?? Name;
        set => field = value;
    }

    public string? Description { get; set; }

    /// <summary>Editor hints, such as a multi-line text field, for a node input with no engine property.</summary>
    public Attribute[] Attributes { get; set; } = [];

    public Attribute[] GetAttributes() => Attributes;

    public bool IsReadOnly => false;

    public event EventHandler? Edited;

    private void OnAnimationEdited(object? sender, EventArgs e)
    {
        Edited?.Invoke(this, EventArgs.Empty);
    }

    private void OnValueEdited(object? sender, EventArgs e)
    {
        Edited?.Invoke(this, EventArgs.Empty);
    }

    public IObservable<T?> GetObservable()
    {
        return _rxProperty;
    }

    public T? GetValue()
    {
        return _rxProperty.Value;
    }

    public void SetValue(T? value)
    {
        if (!EqualityComparer<T>.Default.Equals(_rxProperty.Value, value))
        {
            if (_rxProperty.Value is INotifyEdited oldValue)
            {
                oldValue.Edited -= OnValueEdited;
            }

            PropertyValueOwnership.Reparent(_owner, _rxProperty.Value, value);
            _rxProperty.Value = value;

            Edited?.Invoke(this, EventArgs.Empty);
            if (value is INotifyEdited newValue)
            {
                newValue.Edited += OnValueEdited;
            }
        }
    }

    public object? GetDefaultValue()
    {
        return null;
    }

    public void Serialize(ICoreSerializationContext context)
    {
        context.SetValue("Property", Name);
        SerializeValue(context);
    }

    // Writes the value alone, for a port that finds its property by its own Name.
    internal void SerializeValue(ICoreSerializationContext context)
    {
        PropertyEntrySerializer.Write(context, "Setter", _rxProperty.Value, Animation);
    }

    public void Deserialize(ICoreSerializationContext context)
    {
        JsonNode? setterNode = context.GetValue<JsonNode>("Setter");
        if (WholePortRead.IsActive)
        {
            Replace(setterNode);
            return;
        }

        if (setterNode is null)
            return;

        (Optional<object?> value, IKeyFrameAnimation? animation) =
            PropertyEntrySerializer.ToTuple(setterNode, PropertyType);

        if (animation != null)
        {
            Animation = animation as KeyFrameAnimation<T>;
        }

        if (value is { HasValue: true, Value: T typedValue })
        {
            SetValue(typedValue);
        }
    }

    private void Replace(JsonNode? setterNode)
    {
        bool hasValue = setterNode is JsonObject entry ? entry["Value"] is not null : setterNode is not null;
        (Optional<object?> value, IKeyFrameAnimation? animation) = PropertyEntrySerializer.ToTuple(setterNode, PropertyType);

        Animation = animation as KeyFrameAnimation<T>;
        if (value is { HasValue: true, Value: T typedValue })
            SetValue(typedValue);
        else if (!hasValue)
            SetValue(default);
    }
}
