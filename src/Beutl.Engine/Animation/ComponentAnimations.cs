using System.ComponentModel.DataAnnotations;
using System.Numerics;
using System.Reflection;
using Beutl.Engine.Expressions;
using Beutl.Language;

namespace Beutl.Animation;

public static class ComponentAnimations
{
    private static readonly Dictionary<Type, (Func<IProperty, IComponentAnimation> Separate, Action<IProperty, MediaTime> Unseparate)> s_operations = [];
    private static readonly Dictionary<Type, object> s_definitions = [];
    private static readonly Dictionary<Type, object> s_offsets = [];
    private static readonly Dictionary<Type, object> s_wiggles = [];
    private static readonly Dictionary<Type, object> s_replacements = [];
    private static readonly Dictionary<Type, object> s_maskedReplacements = [];
    private static readonly Dictionary<Type, Func<object, int, object?>> s_componentValues = [];
    private static readonly Dictionary<Type, Func<object, object, int>> s_differences = [];
    private static readonly Dictionary<Type, Func<object, object, double[]?>> s_rises = [];
    private static readonly Dictionary<Type, Func<object, int, double>> s_blended = [];

    static ComponentAnimations()
    {
        // Vector2 (int)
        Register<Media.PixelPoint, int>(
            new("X", v => v.X, (v, n) => new Media.PixelPoint(n, v.Y)),
            new("Y", v => v.Y, (v, n) => new Media.PixelPoint(v.X, n)));
        Register<Media.PixelSize, int>(
            new("Width", v => v.Width, (v, n) => new Media.PixelSize(n, v.Height)),
            new("Height", v => v.Height, (v, n) => new Media.PixelSize(v.Width, n)));

        // Vector2 (float)
        Register<Graphics.Point, float>(
            new("X", v => v.X, (v, n) => new Graphics.Point(n, v.Y)),
            new("Y", v => v.Y, (v, n) => new Graphics.Point(v.X, n)));
        Register<Graphics.Size, float>(
            new("Width", v => v.Width, (v, n) => new Graphics.Size(n, v.Height)),
            new("Height", v => v.Height, (v, n) => new Graphics.Size(v.Width, n)));
        Register<Graphics.Vector, float>(
            new("X", v => v.X, (v, n) => new Graphics.Vector(n, v.Y)),
            new("Y", v => v.Y, (v, n) => new Graphics.Vector(v.X, n)));
        Register<Vector2, float>(
            new("X", v => v.X, (v, n) => new Vector2(n, v.Y)),
            new("Y", v => v.Y, (v, n) => new Vector2(v.X, n)));

        // Vector3 (float)
        Register<Vector3, float>(
            new("X", v => v.X, (v, n) => new Vector3(n, v.Y, v.Z)),
            new("Y", v => v.Y, (v, n) => new Vector3(v.X, n, v.Z)),
            new("Z", v => v.Z, (v, n) => new Vector3(v.X, v.Y, n)));

        // Vector4 (int)
        Register<Media.PixelRect, int>(
            new("X", v => v.X, (v, n) => new Media.PixelRect(n, v.Y, v.Width, v.Height)),
            new("Y", v => v.Y, (v, n) => new Media.PixelRect(v.X, n, v.Width, v.Height)),
            new("Width", v => v.Width, (v, n) => new Media.PixelRect(v.X, v.Y, n, v.Height)),
            new("Height", v => v.Height, (v, n) => new Media.PixelRect(v.X, v.Y, v.Width, n)));

        // Vector4 (float)
        Register<Graphics.Rect, float>(
            new("X", v => v.X, (v, n) => new Graphics.Rect(n, v.Y, v.Width, v.Height)),
            new("Y", v => v.Y, (v, n) => new Graphics.Rect(v.X, n, v.Width, v.Height)),
            new("Width", v => v.Width, (v, n) => new Graphics.Rect(v.X, v.Y, n, v.Height)),
            new("Height", v => v.Height, (v, n) => new Graphics.Rect(v.X, v.Y, v.Width, n)));
        Register<Media.CornerRadius, float>(
            new("TopLeft", v => v.TopLeft, (v, n) => new Media.CornerRadius(n, v.TopRight, v.BottomRight, v.BottomLeft)),
            new("TopRight", v => v.TopRight, (v, n) => new Media.CornerRadius(v.TopLeft, n, v.BottomRight, v.BottomLeft)),
            new("BottomRight", v => v.BottomRight, (v, n) => new Media.CornerRadius(v.TopLeft, v.TopRight, n, v.BottomLeft)),
            new("BottomLeft", v => v.BottomLeft, (v, n) => new Media.CornerRadius(v.TopLeft, v.TopRight, v.BottomRight, n)));
        Register<Graphics.Thickness, float>(
            new("Left", v => v.Left, (v, n) => new Graphics.Thickness(n, v.Top, v.Right, v.Bottom)),
            new("Top", v => v.Top, (v, n) => new Graphics.Thickness(v.Left, n, v.Right, v.Bottom)),
            new("Right", v => v.Right, (v, n) => new Graphics.Thickness(v.Left, v.Top, n, v.Bottom)),
            new("Bottom", v => v.Bottom, (v, n) => new Graphics.Thickness(v.Left, v.Top, v.Right, n)));
        Register<Vector4, float>(
            new("X", v => v.X, (v, n) => new Vector4(n, v.Y, v.Z, v.W)),
            new("Y", v => v.Y, (v, n) => new Vector4(v.X, n, v.Z, v.W)),
            new("Z", v => v.Z, (v, n) => new Vector4(v.X, v.Y, n, v.W)),
            new("W", v => v.W, (v, n) => new Vector4(v.X, v.Y, v.Z, n)));

        // Its animator blends red, green and blue in linear light, and the alpha as it is.
        Register<Media.Color, byte>(
            new("R", v => v.R, (v, n) => Media.Color.FromArgb(v.A, n, v.G, v.B), Blended: InLinearLight),
            new("G", v => v.G, (v, n) => Media.Color.FromArgb(v.A, v.R, n, v.B), Blended: InLinearLight),
            new("B", v => v.B, (v, n) => Media.Color.FromArgb(v.A, v.R, v.G, n), Blended: InLinearLight),
            new("A", v => v.A, (v, n) => Media.Color.FromArgb(n, v.R, v.G, v.B), Wiggles: false, Blended: n => n / 255.0));
        Register<Media.GradingColor, float>(
            new("R", v => v.R, (v, n) => new(n, v.G, v.B)),
            new("G", v => v.G, (v, n) => new(v.R, n, v.B)),
            new("B", v => v.B, (v, n) => new(v.R, v.G, n)));
        RegisterWithUnit<Graphics.RelativePoint, float>((a, b) => a.Unit != b.Unit,
            (v, input) => new(v.Point, input.Unit),
            new("X", v => v.Point.X, (v, n) => new(n, v.Point.Y, v.Unit)),
            new("Y", v => v.Point.Y, (v, n) => new(v.Point.X, n, v.Unit)));
        RegisterWithUnit<Graphics.RelativeRect, float>((a, b) => a.Unit != b.Unit,
            (v, input) => new(v.Rect, input.Unit),
            new("X", v => v.Rect.X, (v, n) => new(new Graphics.Rect(n, v.Rect.Y, v.Rect.Width, v.Rect.Height), v.Unit)),
            new("Y", v => v.Rect.Y, (v, n) => new(new Graphics.Rect(v.Rect.X, n, v.Rect.Width, v.Rect.Height), v.Unit)),
            new("Width", v => v.Rect.Width, (v, n) => new(new Graphics.Rect(v.Rect.X, v.Rect.Y, n, v.Rect.Height), v.Unit)),
            new("Height", v => v.Rect.Height, (v, n) => new(new Graphics.Rect(v.Rect.X, v.Rect.Y, v.Rect.Width, n), v.Unit)));

        // A mesh has no components to separate, so it has a rise alone.
        s_rises[typeof(Graphics.MeshWarpGrid)] = (from, to)
            => Animators.MeshWarpGridAnimator.FindRise((Graphics.MeshWarpGrid)from, (Graphics.MeshWarpGrid)to);
    }

    private static double InLinearLight(byte channel) => Media.Color.SrgbToLinear(channel / 255f);

    private static void Register<T, TComponent>(params ComponentDefinition<T, TComponent>[] components)
        where TComponent : INumber<TComponent>
        => RegisterWithUnit<T, TComponent>(null, null, components);

    // unitChanged compares a unit that applies to the whole value. Separating such a type keeps the original
    // animation's unit schedule, which an edit that changes the unit replaces.
    private static void RegisterWithUnit<T, TComponent>(Func<T, T, bool>? unitChanged, Func<T, T, T>? copyUnit,
        params ComponentDefinition<T, TComponent>[] components)
        where TComponent : INumber<TComponent>
    {
        s_definitions[typeof(T)] = new ComponentSet<T, TComponent>(components, unitChanged);
        static double Blend(ComponentDefinition<T, TComponent> component, TComponent number)
            => component.Blended?.Invoke(number) ?? double.CreateChecked(number);
        s_rises[typeof(T)] = (from, to) => unitChanged?.Invoke((T)from, (T)to) == true
            ? null
            : [.. components.Select(component => Blend(component, component.Get((T)to)) - Blend(component, component.Get((T)from)))];
        s_blended[typeof(T)] = (number, index) => Blend(components[index], (TComponent)number);
        s_differences[typeof(T)] = (x, y) =>
        {
            if (unitChanged?.Invoke((T)x, (T)y) == true) return AllComponents;

            int differing = 0;
            for (int i = 0; i < components.Length; i++)
            {
                if (components[i].Get((T)x) != components[i].Get((T)y)) differing |= 1 << i;
            }

            return differing;
        };
        s_offsets[typeof(T)] = (Func<T, T, T, double, T>)((value, from, to, scale) =>
        {
            if (unitChanged?.Invoke(from, to) == true || unitChanged?.Invoke(value, from) == true)
                return to;

            foreach (var component in components)
                value = component.Set(value, NumericOffset.AddScaled(component.Get(value), component.Get(from), component.Get(to), scale));
            return value;
        });
        s_wiggles[typeof(T)] = (Func<T, double, double, int, ulong, T>)((value, x, amplitude, octaves, seed) =>
        {
            for (int i = 0; i < components.Length; i++)
            {
                var component = components[i];
                if (!component.Wiggles)
                    continue;

                double offset = WiggleNoise.SampleComponent(x, octaves, seed, i) * amplitude;
                TComponent adjusted = NumericOffset.AddFractional(component.Get(value), ExpressionEvaluationState<double>.RequireFinite(offset));
                value = component.Set(value, ExpressionEvaluationState<TComponent>.RequireFinite(adjusted));
            }
            return value;
        });
        s_replacements[typeof(T)] = (Func<T, T, T, T>)((value, shown, input) =>
        {
            if (unitChanged?.Invoke(shown, input) == true || unitChanged?.Invoke(value, shown) == true)
                return input;

            foreach (var component in components)
            {
                TComponent edited = component.Get(input);
                if (edited != component.Get(shown))
                    value = component.Set(value, edited);
            }
            return value;
        });
        s_maskedReplacements[typeof(T)] = (Func<T, T, int, T>)((value, input, editedComponents) =>
        {
            if (unitChanged?.Invoke(value, input) == true)
                value = copyUnit!(value, input);

            for (int i = 0; i < components.Length; i++)
            {
                if ((editedComponents & (1 << i)) != 0)
                    value = components[i].Set(value, components[i].Get(input));
            }
            return value;
        });
        s_componentValues[typeof(T)] = (value, index) => value is T whole ? components[index].Get(whole) : (object?)null;
        s_operations[typeof(T)] = (property => ComponentAnimation<T, TComponent>.Create((IProperty<T>)property), (property, time) =>
        {
            // Capture the component tracks' value, including component expressions and interpolation, without baking any
            // aggregate expression that stays on the property.
            var typed = (IExpressionProperty<T>)property;
            T value = typed.GetPropertyAnimation() is IComponentAnimation<T> components
                ? components.EvaluateAt(time)
                : typed.Evaluate(new EvaluationContext(time));
            typed.SetPropertyAnimation(null);
            typed.Value = value;
        }
        );
    }

    internal static ComponentSet<T, TComponent> GetComponentSet<T, TComponent>()
        => (ComponentSet<T, TComponent>)s_definitions[typeof(T)];

    internal static DisplayAttribute GetDisplayAttribute(string name)
        => name switch
        {
            "R" => new() { Name = nameof(Strings.Red), ResourceType = typeof(Strings) },
            "G" => new() { Name = nameof(Strings.Green), ResourceType = typeof(Strings) },
            "B" => new() { Name = nameof(Strings.Blue), ResourceType = typeof(Strings) },
            "A" => new() { Name = nameof(GraphicsStrings.Opacity), ResourceType = typeof(GraphicsStrings) },
            "X" or "Y" or "Z" or "W" => new() { Name = name },
            _ => new() { Name = name, ResourceType = typeof(Strings) }
        };

    public static bool IsSupported(Type type) => s_operations.ContainsKey(type);

    public static T OffsetValue<T>(T value, T from, T to)
        => s_offsets.TryGetValue(typeof(T), out object? offset) ? ((Func<T, T, T, double, T>)offset)(value, from, to, 1) : to;

    internal static T AddScaledDelta<T>(T value, T from, T to, double scale)
    {
        EnsureScaledDeltaSupported<T>();
        return s_offsets.TryGetValue(typeof(T), out object? offset)
            ? ((Func<T, T, T, double, T>)offset)(value, from, to, scale)
            : ScalarOffset<T>.Add!(value, from, to, scale);
    }

    // Whether the type's animator interpolates each component linearly, so adding a scaled delta extends it exactly.
    // Color's animator blends in linear light instead. A unit change makes the offset hold the target, as the
    // animator's step does.
    internal static bool InterpolatesLinearly<T>()
        => typeof(T) != typeof(Media.Color) && (s_offsets.ContainsKey(typeof(T)) || ScalarOffset<T>.Add is not null);

    // Whether an expression can use the loop modes Offset and Continue on values of the type.
    internal static bool IsScaledDeltaSupported(Type type) => s_offsets.ContainsKey(type) || IsNumber(type);

    private static bool IsNumber(Type type)
        => type.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(INumber<>)
            && i.GenericTypeArguments[0] == type);

    internal static void EnsureScaledDeltaSupported<T>()
    {
        if (!s_offsets.ContainsKey(typeof(T)) && ScalarOffset<T>.Add is null)
            throw new ExpressionException($"Loop modes Offset and Continue are not supported for {typeof(T).Name}.");
    }

    internal static Func<T, double, double, int, ulong, T> GetWiggle<T>()
        => s_wiggles.TryGetValue(typeof(T), out object? wiggle)
            ? (Func<T, double, double, int, ulong, T>)wiggle
            : ScalarOffset<T>.Wiggle ?? throw new ExpressionException($"WiggleValue is not supported for {typeof(T).Name}.");

    private static T WiggleScalar<T>(T value, double x, double amplitude, int octaves, ulong seed) where T : INumber<T>
    {
        // Check here as the component path does: conversion can swallow NaN, and the property's own check misses an
        // offset the expression only compares or discards.
        double offset = ExpressionEvaluationState<double>.RequireFinite(WiggleNoise.Sample(x, octaves, seed) * amplitude);
        return NumericOffset.AddFractional(value, offset);
    }

    private static class ScalarOffset<T>
    {
        public static readonly Func<T, T, T, double, T>? Add;
        public static readonly Func<T, double, double, int, ulong, T>? Wiggle;

        static ScalarOffset()
        {
            Type type = typeof(T);
            if (!IsNumber(type)) return;

            Add = typeof(NumericOffset).GetMethod(nameof(NumericOffset.AddScaled), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(type)
                .CreateDelegate<Func<T, T, T, double, T>>();
            Wiggle = typeof(ComponentAnimations).GetMethod(nameof(WiggleScalar), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(type)
                .CreateDelegate<Func<T, double, double, int, ulong, T>>();
        }
    }

    // Takes the components of input that differ from shown, and keeps value's other components.
    public static T ReplaceEditedComponents<T>(T value, T shown, T input)
        => s_replacements.TryGetValue(typeof(T), out object? replace) ? ((Func<T, T, T, T>)replace)(value, shown, input) : input;

    // Takes the marked components and shared unit of input, and keeps value's other components.
    public static T ReplaceEditedComponents<T>(T value, T input, int editedComponents)
        => s_maskedReplacements.TryGetValue(typeof(T), out object? replace)
            ? ((Func<T, T, int, T>)replace)(value, input, editedComponents)
            : editedComponents == 0 ? value : input;

    public static IComponentAnimation Separate(IProperty property)
    {
        if (property.GetPropertyAnimation() is IComponentAnimation existing) return existing;
        var animation = s_operations[property.ValueType].Separate(property);
        property.SetPropertyAnimation(animation);
        return animation;
    }

    public static void Unseparate(IProperty property, MediaTime time)
    {
        if (property.GetPropertyAnimation() is IComponentAnimation)
            s_operations[property.ValueType].Unseparate(property, time);
    }

    // The property that component is one of the separated components of, or null when it is no such component.
    internal static IProperty? GetSeparatedProperty(IProperty component)
        => component.GetOwnerObject() is IComponentAnimation { HierarchicalParent: CoreObject holder } animation
            ? holder.Properties.FirstOrDefault(property => ReferenceEquals(property.GetPropertyAnimation(), animation))
            : null;

    private const int AllComponents = ~0;

    // The components in which two values differ, by their bits. All of them do in values that are not of the same type or
    // unit, or have no components.
    internal static int FindDifferingComponents(object? x, object? y)
        => x is not null && y is not null && x.GetType() == y.GetType() && s_differences.TryGetValue(x.GetType(), out var find)
            ? find(x, y)
            : Equals(x, y) ? 0 : AllComponents;

    // How far the second value lies from the first, number by number, in the space that the type is interpolated in: a
    // number itself, each component of a value that has them, or each point of a mesh. Null between two units, and for any
    // other type.
    internal static double[]? FindRise(object from, object to)
    {
        Type type = from.GetType();
        if (to.GetType() != type) return null;
        if (s_rises.TryGetValue(type, out Func<object, object, double[]?>? rise)) return rise(from, to);

        return from is IConvertible number && IsNumber(type)
            ? [((IConvertible)to).ToDouble(null) - number.ToDouble(null)]
            : null;
    }

    // As FindRise, for the values of two keyframes of animation, as its interpolation takes them at time. A track of a
    // separated component holds numbers alone, which are blended as that component of the whole value is.
    internal static double[]? FindRise(IKeyFrameAnimation animation, object from, object to, MediaTime time)
    {
        if (animation.HierarchicalParent is IComponentAnimation separated
            && s_blended.TryGetValue(separated.ValueType, out Func<object, int, double>? blend))
        {
            for (int i = 0; i < separated.Components.Count; i++)
            {
                if (ReferenceEquals(separated.Components[i].GetKeyFrameAnimation(), animation))
                    return [blend(to, i) - blend(from, i)];
            }
        }

        if (animation.HierarchicalParent is IInterpolationForm form)
            (from, to) = (form.ToInterpolationForm(animation, from, time), form.ToInterpolationForm(animation, to, time));

        return FindRise(from, to);
    }

    // As FindRise, for the values that keyframes of property would have. A separated component holds numbers alone, which are
    // blended as that component of the whole value is.
    internal static double[]? FindRise(IProperty property, object from, object to)
    {
        if (property.GetOwnerObject() is IComponentAnimation separated
            && s_blended.TryGetValue(separated.ValueType, out Func<object, int, double>? blend))
        {
            for (int i = 0; i < separated.Components.Count; i++)
            {
                if (ReferenceEquals(separated.Components[i], property))
                    return [blend(to, i) - blend(from, i)];
            }
        }

        return FindRise(from, to);
    }

    // The value component takes from a whole value of the property it is a separated component of, as separating the
    // property splits its value; null when it is no such component.
    internal static object? GetComponentValue(IProperty component, object? value)
    {
        if (value is null || component.GetOwnerObject() is not IComponentAnimation animation
            || !s_componentValues.TryGetValue(animation.ValueType, out Func<object, int, object?>? get))
        {
            return null;
        }

        for (int i = 0; i < animation.Components.Count; i++)
        {
            if (ReferenceEquals(animation.Components[i], component))
                return get(value, i);
        }

        return null;
    }
}

// Blended gives where a number of the component lies in the space that the whole value is interpolated in, when that is
// not the number itself.
internal sealed record ComponentDefinition<T, TComponent>(
    string Name, Func<T, TComponent> Get, Func<T, TComponent, T> Set, bool Wiggles = true,
    Func<TComponent, double>? Blended = null);

internal sealed record ComponentSet<T, TComponent>(
    ComponentDefinition<T, TComponent>[] Components, Func<T, T, bool>? UnitChanged);
