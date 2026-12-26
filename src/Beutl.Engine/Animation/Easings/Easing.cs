using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Beutl.Converters;

namespace Beutl.Animation.Easings;

[JsonConverter(typeof(EasingJsonConverter))]
public abstract class Easing
{
    public abstract float Ease(float progress);

    /// <summary>
    /// Raised when a parameter of a parameterized easing changes.
    /// Stateless easings never change their curve, so they never raise it.
    /// </summary>
    public event EventHandler? Changed;

    /// <summary>Raises <see cref="Changed"/> for a parameter change.</summary>
    protected void OnChanged() => Changed?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// A new easing with the same parameters, or this instance for a stateless easing.
    /// Parameterized easings override this so that joined properties, replicated elements and
    /// snapshots never share one mutable instance.
    /// </summary>
    public virtual Easing Copy() => this;

    /// <summary>
    /// Whether <paramref name="other"/> is an easing of the same type with the same parameters.
    /// </summary>
    public virtual bool ValuesEqual(Easing? other) => other is not null && other.GetType() == GetType();

    /// <summary>The names of the easing's editable float parameters, in editor order.</summary>
    [JsonIgnore]
    public virtual IReadOnlyList<string> ParameterNames => [];

    /// <summary>Reads one named parameter, or false when the easing has no such parameter.</summary>
    public virtual bool TryGetParameter(string name, out float value)
    {
        value = default;
        return false;
    }

    /// <summary>Sets one named parameter, or false when the easing has no such parameter.</summary>
    public virtual bool TrySetParameter(string name, float value) => false;

    /// <summary>
    /// Writes the easing's parameters as JSON properties into <paramref name="target"/>, or returns
    /// false for a stateless easing, which is identified by its type name alone.
    /// </summary>
    internal virtual bool TrySerializeParameters(JsonObject target)
    {
        IReadOnlyList<string> names = ParameterNames;
        foreach (string name in names)
        {
            if (!TryGetParameter(name, out float value) || !float.IsFinite(value) || name == "$type")
                throw new System.Text.Json.JsonException($"Cannot save easing parameter '{name}' of {GetType()}.");

            target.Add(name, value);
        }

        return names.Count > 0;
    }

    /// <summary>
    /// Reads the easing's parameters from <paramref name="source"/>. Missing properties keep the
    /// defaults of a new instance; a present property that is not a finite, in-range number makes
    /// the read fail without changing this instance.
    /// </summary>
    internal virtual bool TryReadParameters(JsonObject source)
    {
        var values = new List<(string Name, float Value)>();
        foreach (string name in ParameterNames)
        {
            if (!source.TryGetPropertyValue(name, out JsonNode? node))
                continue;
            if (!TryReadNumber(node, out float value) || !float.IsFinite(value))
                return false;
            values.Add((name, value));
        }

        foreach ((string name, float value) in values)
        {
            if (!TrySetParameter(name, value))
                return false;
        }

        return true;
    }

    // A JSON node keeps the CLR type it was constructed with, so every numeric backing type is tried.
    internal static bool TryReadNumber(JsonNode? node, out float result)
    {
        result = default;
        if (node is not System.Text.Json.Nodes.JsonValue value)
            return false;
        if (value.TryGetValue(out float asFloat))
        {
            result = asFloat;
            return true;
        }
        if (value.TryGetValue(out double asDouble))
        {
            result = (float)asDouble;
            return true;
        }
        if (value.TryGetValue(out decimal asDecimal))
        {
            result = (float)asDecimal;
            return true;
        }
        if (value.TryGetValue(out int asInt))
        {
            result = asInt;
            return true;
        }
        if (value.TryGetValue(out long asLong))
        {
            result = asLong;
            return true;
        }
        return false;
    }

    /// <summary>
    /// How many panels an adaptive integrator should start from for this easing's curve.
    /// A rapidly oscillating easing needs more than the single panel a smooth curve does.
    /// </summary>
    [JsonIgnore]
    public virtual int IntegrationPanels => 1;

    /// <summary>
    /// Tries to provide conservative bounds for every value <see cref="Ease"/> can return when
    /// <c>progress</c> is in the inclusive range [0, 1].
    /// </summary>
    /// <remarks>
    /// Custom easings should override this when they can prove finite bounds. Consumers must treat
    /// <see langword="false"/> as unbounded rather than estimating the range by sampling.
    /// </remarks>
    public virtual bool TryGetOutputRange(out float minimum, out float maximum)
    {
        minimum = default;
        maximum = default;
        return false;
    }
}
