using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Beutl.Language;

namespace Beutl.Animation.Easings;

[Display(Name = nameof(GraphicsStrings.SplineEasing), ResourceType = typeof(GraphicsStrings))]
public class SplineEasing : Easing
{
    public SplineEasing(float x1 = 0, float y1 = 0, float x2 = 1, float y2 = 1)
    {
        _internalKeySpline = new KeySpline();

        X1 = x1;
        Y1 = y1;
        X2 = x2;
        Y2 = y2;
    }

    public SplineEasing(KeySpline keySpline)
    {
        _internalKeySpline = keySpline;
    }

    public SplineEasing()
    {
        _internalKeySpline = new KeySpline();
    }

    public float X1
    {
        get => _internalKeySpline.ControlPointX1;
        set
        {
            _internalKeySpline.ControlPointX1 = value;
            OnChanged();
        }
    }

    public float Y1
    {
        get => _internalKeySpline.ControlPointY1;
        set
        {
            _internalKeySpline.ControlPointY1 = value;
            OnChanged();
        }
    }

    public float X2
    {
        get => _internalKeySpline.ControlPointX2;
        set
        {
            _internalKeySpline.ControlPointX2 = value;
            OnChanged();
        }
    }

    public float Y2
    {
        get => _internalKeySpline.ControlPointY2;
        set
        {
            _internalKeySpline.ControlPointY2 = value;
            OnChanged();
        }
    }

    private readonly KeySpline _internalKeySpline;

    private static readonly string[] s_parameterNames = [nameof(X1), nameof(Y1), nameof(X2), nameof(Y2)];

    [JsonIgnore]
    public override IReadOnlyList<string> ParameterNames => s_parameterNames;

    public override bool TryGetParameter(string name, out float value)
    {
        switch (name)
        {
            case nameof(X1):
                value = X1;
                return true;
            case nameof(Y1):
                value = Y1;
                return true;
            case nameof(X2):
                value = X2;
                return true;
            case nameof(Y2):
                value = Y2;
                return true;
            default:
                value = default;
                return false;
        }
    }

    public override bool TrySetParameter(string name, float value)
    {
        switch (name)
        {
            case nameof(X1):
                X1 = value;
                return true;
            case nameof(Y1):
                Y1 = value;
                return true;
            case nameof(X2):
                X2 = value;
                return true;
            case nameof(Y2):
                Y2 = value;
                return true;
            default:
                return false;
        }
    }

    // A new easing with the same control points. Subclasses that override Ease without overriding
    // Copy get an independent instance of their own type when they can be constructed without
    // arguments, so snapshots never downgrade or alias them.
    public override Easing Copy()
    {
        if (GetType() == typeof(SplineEasing))
            return new SplineEasing(X1, Y1, X2, Y2);
        if (
            GetType().GetConstructor(Type.EmptyTypes) is not null
            && Activator.CreateInstance(GetType()) is SplineEasing copy
        )
        {
            copy.X1 = X1;
            copy.Y1 = Y1;
            copy.X2 = X2;
            copy.Y2 = Y2;
            return copy;
        }

        return this;
    }

    public override bool ValuesEqual(Easing? other) =>
        other is SplineEasing spline
        && other.GetType() == GetType()
        && X1.Equals(spline.X1)
        && Y1.Equals(spline.Y1)
        && X2.Equals(spline.X2)
        && Y2.Equals(spline.Y2);

    internal override bool TrySerializeParameters(JsonObject target)
    {
        target[nameof(X1)] = X1;
        target[nameof(Y1)] = Y1;
        target[nameof(X2)] = X2;
        target[nameof(Y2)] = Y2;
        return true;
    }

    internal override bool TryReadParameters(JsonObject source)
    {
        if (
            !TryReadPoint(source, nameof(X1), 0, out float x1)
            || !TryReadPoint(source, nameof(Y1), 0, out float y1)
            || !TryReadPoint(source, nameof(X2), 1, out float x2)
            || !TryReadPoint(source, nameof(Y2), 1, out float y2)
            || !float.IsFinite(y1)
            || !float.IsFinite(y2)
            || x1 is < 0 or > 1
            || x2 is < 0 or > 1
        )
        {
            return false;
        }

        X1 = x1;
        Y1 = y1;
        X2 = x2;
        Y2 = y2;
        return true;
    }

    private static bool TryReadPoint(JsonObject source, string name, float fallback, out float result)
    {
        result = fallback;
        if (!source.TryGetPropertyValue(name, out JsonNode? node))
            return true;
        return node is JsonValue number && number.TryGetValue(out result);
    }

    public override bool TryGetOutputRange(out float minimum, out float maximum)
    {
        // KeySpline caches 3*Y1 and 3*Y2. Finite control points can still overflow those
        // coefficients, in which case Ease may produce a non-finite value despite a finite hull.
        float by = 3f * Y1;
        float cy = 3f * Y2;
        if (
            X1 < 0f
            || X1 > 1f
            || X2 < 0f
            || X2 > 1f
            || !float.IsFinite(X1)
            || !float.IsFinite(X2)
            || !float.IsFinite(Y1)
            || !float.IsFinite(Y2)
            || !float.IsFinite(by)
            || !float.IsFinite(cy)
        )
        {
            minimum = default;
            maximum = default;
            return false;
        }

        // A cubic Bézier curve stays inside the convex hull of its control points.
        minimum = Math.Min(0, Math.Min(Y1, Math.Min(Y2, 1)));
        maximum = Math.Max(0, Math.Max(Y1, Math.Max(Y2, 1)));
        return true;
    }

    public override float Ease(float progress)
    {
        return _internalKeySpline.GetSplineProgress(progress);
    }
}
