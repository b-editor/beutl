using System.Numerics;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shaders;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.NodeGraph.Composition;
using Beutl.NodeGraph.Nodes;
using Beutl.NodeGraph.Nodes.Shaders;
using Vector = Beutl.Graphics.Vector;

namespace Beutl.NodeGraph;

public static class ItemValueHelper
{
    public static void RegisterDefaultReceiver<T>(ItemValue<T> itemValue, IModifiableHierarchical hierarchical)
    {
        switch (itemValue)
        {
            case ItemValue<Drawable?> ds:
                ds.AcceptNode(hierarchical);
                break;
            case ItemValue<Transform?> ts:
                ts.AcceptMatrix(hierarchical);
                break;
            case ItemValue<ShaderGraphValue<ShaderImage>?> images:
                images.AcceptPicture();
                break;
            case ItemValue<Thickness> thicknessNodePort:
                thicknessNodePort.AcceptNumber();
                break;
            case ItemValue<Vector> vectorNodePort:
                vectorNodePort.AcceptNumber();
                break;
            case ItemValue<Point> pointNodePort:
                pointNodePort.AcceptNumber();
                break;
            case ItemValue<Size> sizeNodePort:
                sizeNodePort.AcceptNumber();
                break;
            case ItemValue<Rect> rectNodePort:
                rectNodePort.AcceptNumber();
                break;
            case ItemValue<PixelPoint> pixelPointNodePort:
                pixelPointNodePort.AcceptNumber();
                break;
            case ItemValue<PixelSize> pixelSizeNodePort:
                pixelSizeNodePort.AcceptNumber();
                break;
            case ItemValue<PixelRect> pixelRectNodePort:
                pixelRectNodePort.AcceptNumber();
                break;
            case ItemValue<float> floatNodePort:
                floatNodePort.AcceptNumber();
                break;
            case ItemValue<double> doubleNodePort:
                doubleNodePort.AcceptNumber();
                break;
            case ItemValue<int> intNodePort:
                intNodePort.AcceptNumber();
                break;
            case ItemValue<long> longNodePort:
                longNodePort.AcceptNumber();
                break;
            case ItemValue<short> shortNodePort:
                shortNodePort.AcceptNumber();
                break;
            case ItemValue<byte> byteNodePort:
                byteNodePort.AcceptNumber();
                break;
            case ItemValue<sbyte> sbyteNodePort:
                sbyteNodePort.AcceptNumber();
                break;
            case ItemValue<uint> uintNodePort:
                uintNodePort.AcceptNumber();
                break;
            case ItemValue<ulong> ulongNodePort:
                ulongNodePort.AcceptNumber();
                break;
            case ItemValue<ushort> ushortNodePort:
                ushortNodePort.AcceptNumber();
                break;
            case ItemValue<nint> nintNodePort:
                nintNodePort.AcceptNumber();
                break;
            case ItemValue<nuint> nuintNodePort:
                nuintNodePort.AcceptNumber();
                break;
            case ItemValue<Half> halfNodePort:
                halfNodePort.AcceptNumber();
                break;
            case ItemValue<decimal> decimalNodePort:
                decimalNodePort.AcceptNumber();
                break;
            case ItemValue<Int128> int128NodePort:
                int128NodePort.AcceptNumber();
                break;
            case ItemValue<UInt128> uint128NodePort:
                uint128NodePort.AcceptNumber();
                break;
            case ItemValue<MediaTime> mediaTimeNodePort:
                mediaTimeNodePort.AcceptNumber();
                break;
        }
    }

    // The item types that ToNumber reads.
    private static readonly HashSet<Type> s_numberSources =
    [
        typeof(byte),
        typeof(sbyte),
        typeof(short),
        typeof(ushort),
        typeof(int),
        typeof(uint),
        typeof(long),
        typeof(ulong),
        typeof(nint),
        typeof(nuint),
        typeof(Int128),
        typeof(UInt128),
        typeof(Half),
        typeof(float),
        typeof(double),
        typeof(decimal),
        typeof(char),
    ];

    // The item types whose default receiver takes a number.
    private static readonly HashSet<Type> s_numberTargets =
    [
        typeof(byte),
        typeof(sbyte),
        typeof(short),
        typeof(ushort),
        typeof(int),
        typeof(uint),
        typeof(long),
        typeof(ulong),
        typeof(nint),
        typeof(nuint),
        typeof(Int128),
        typeof(UInt128),
        typeof(Half),
        typeof(float),
        typeof(double),
        typeof(decimal),
        typeof(MediaTime),
        typeof(Thickness),
        typeof(Vector),
        typeof(Point),
        typeof(Size),
        typeof(Rect),
        typeof(PixelPoint),
        typeof(PixelSize),
        typeof(PixelRect),
    ];

    // The item types whose default receiver parses a string.
    private static readonly HashSet<Type> s_stringTargets =
    [
        typeof(Thickness),
        typeof(Vector),
        typeof(Point),
        typeof(Size),
        typeof(Rect),
        typeof(PixelPoint),
        typeof(PixelSize),
        typeof(PixelRect),
    ];

    // (source, target) pairs that a default receiver converts besides numbers and strings.
    private static readonly HashSet<(Type Source, Type Target)> s_structConversions =
    [
        (typeof(Size), typeof(Vector)),
        (typeof(Point), typeof(Vector)),
        (typeof(Size), typeof(Point)),
        (typeof(Vector), typeof(Point)),
        (typeof(Point), typeof(Size)),
        (typeof(Vector), typeof(Size)),
        (typeof(Size), typeof(Rect)),
        (typeof(PixelSize), typeof(PixelPoint)),
        (typeof(PixelPoint), typeof(PixelSize)),
        (typeof(PixelSize), typeof(PixelRect)),
    ];

    /// <summary>
    /// Whether an item value of <paramref name="valueType"/> made by <see cref="NodeMember{T}.CreateItemValue"/>
    /// can take a value from an output of <paramref name="sourceType"/>, through <see cref="ItemValue{T}.PropagateFrom"/>,
    /// the receivers that <see cref="RegisterDefaultReceiver{T}"/> registers, or the picture that
    /// <see cref="GraphSnapshot"/> makes for an input that takes one. Keep it in step with them.
    /// A conversion that succeeds for some values only, such as parsing a string, counts as possible.
    /// </summary>
    internal static bool CanReceive(Type valueType, Type sourceType)
    {
        if (MayHoldSameValue(sourceType, valueType))
            return true;

        // GraphSnapshot.TakesPictures: an input of a render node takes the picture an image wire makes.
        if (typeof(RenderNode).IsAssignableFrom(valueType) && MayMakePicture(sourceType))
            return true;

        // These receivers read the boxed value.
        if (valueType == typeof(Drawable) || valueType == typeof(ShaderGraphValue<ShaderImage>))
            return MayHoldSameValue(sourceType, typeof(RenderNode));
        if (valueType == typeof(Transform))
            return MayHoldSameValue(sourceType, typeof(Matrix));

        // The others match the source's item type exactly.
        if (s_numberSources.Contains(sourceType))
            return s_numberTargets.Contains(valueType);
        if (sourceType == typeof(string))
            return s_stringTargets.Contains(valueType);
        return s_structConversions.Contains((sourceType, valueType));
    }

    /// <summary>
    /// Whether a list input of <paramref name="itemType"/> can collect a value from an output of
    /// <paramref name="sourceType"/>, as <see cref="GraphSnapshot"/> collects them: as they are, or as the picture an image wire makes.
    /// </summary>
    internal static bool CanReceiveInList(Type itemType, Type sourceType) =>
        MayHoldSameValue(sourceType, itemType)
        || itemType.IsAssignableFrom(typeof(RenderNode)) && MayMakePicture(sourceType);

    // Whether an output of `sourceType` may carry a wire whose IPictureWire.UpdatePicture makes a picture.
    // Of the shader wires, only an image wire does; a buffer or a pass result makes none.
    private static bool MayMakePicture(Type sourceType) =>
        MayHoldSameValue(sourceType, typeof(ShaderGraphValue<ShaderImage>));

    // Whether a value held as `held` can be a `wanted` at run time, so that `GetBoxed() is wanted` may succeed.
    private static bool MayHoldSameValue(Type held, Type wanted)
    {
        held = Nullable.GetUnderlyingType(held) ?? held;
        wanted = Nullable.GetUnderlyingType(wanted) ?? wanted;
        if (wanted.IsAssignableFrom(held) || held.IsAssignableFrom(wanted))
            return true;

        // A class that is not sealed can have a subclass that implements the interface.
        return held.IsInterface && !wanted.IsSealed || wanted.IsInterface && !held.IsSealed;
    }

    public static void AcceptNode(this ItemValue<Drawable?> itemValue, IModifiableHierarchical hierarchical)
    {
        RenderNodeDrawable? ownedDrawable = null;

        void DetachOwnedDrawable()
        {
            if (ownedDrawable != null)
            {
                hierarchical.RemoveChild(ownedDrawable);
                ownedDrawable = null;
            }
        }

        // RenderNodeを受け取った時RenderNodeDrawableに変換する
        itemValue.RegisterReceiver(
            (source, out value) =>
            {
                value = null;
                var obj = source.GetBoxed();
                if (obj == null)
                {
                    DetachOwnedDrawable();

                    return true;
                }

                if (obj is Drawable drawable)
                {
                    if (!ReferenceEquals(drawable, ownedDrawable))
                        DetachOwnedDrawable();

                    value = drawable;
                    return true;
                }

                if (obj is RenderNode node)
                {
                    if (ownedDrawable == null)
                    {
                        ownedDrawable = new RenderNodeDrawable();
                        hierarchical.AddChild(ownedDrawable);
                    }

                    ownedDrawable.GraphNode = node;
                    value = ownedDrawable;
                    return true;
                }

                return false;
            }
        );
        itemValue.RegisterDisposer(DetachOwnedDrawable);
    }

    public static void AcceptMatrix(this ItemValue<Transform?> itemValue, IModifiableHierarchical hierarchical)
    {
        MatrixTransform? ownedTransform = null;

        void DetachOwnedTransform()
        {
            if (ownedTransform != null)
            {
                hierarchical.RemoveChild(ownedTransform);
                ownedTransform = null;
            }
        }

        // Matrixを受け取った時MatrixTransformに変換する
        itemValue.RegisterReceiver(
            (source, out value) =>
            {
                value = null;
                var obj = source.GetBoxed();
                if (obj == null)
                {
                    DetachOwnedTransform();

                    return true;
                }

                if (obj is Transform transform)
                {
                    if (!ReferenceEquals(transform, ownedTransform))
                        DetachOwnedTransform();

                    value = transform;
                    return true;
                }

                if (obj is Matrix matrix)
                {
                    if (ownedTransform == null)
                    {
                        ownedTransform = new MatrixTransform();
                        hierarchical.AddChild(ownedTransform);
                    }

                    ownedTransform.Matrix.Value = matrix;
                    value = ownedTransform;
                    return true;
                }

                return false;
            }
        );
        itemValue.RegisterDisposer(DetachOwnedTransform);
    }

    public static void AcceptNumber<T>(this ItemValue<T> itemValue)
        where T : INumber<T>
    {
        itemValue.RegisterReceiver(
            (source, out value) =>
            {
                value = default;

                if (ToNumber<T>(source, out T? numValue))
                {
                    value = numValue;
                    return true;
                }

                return false;
            }
        );
    }

    public static void AcceptNumber(this ItemValue<Thickness> itemValue)
    {
        itemValue.RegisterReceiver(
            (source, out value) =>
            {
                value = default;

                if (ToNumber(source, out float numValue))
                {
                    value = new Thickness(numValue, numValue);
                    return true;
                }

                if (source is ItemValue<string> str && Thickness.TryParse(str.Value, out Thickness parsed))
                {
                    value = parsed;
                    return true;
                }

                return false;
            }
        );
    }

    public static void AcceptNumber(this ItemValue<Vector> itemValue)
    {
        itemValue.RegisterReceiver(
            (source, out value) =>
            {
                value = default;

                if (ToNumber(source, out float numValue))
                {
                    value = new Vector(numValue, numValue);
                    return true;
                }

                if (source is ItemValue<Size> size)
                {
                    value = new Vector(size.Value.Width, size.Value.Height);
                    return true;
                }

                if (source is ItemValue<Point> point)
                {
                    value = new Vector(point.Value.X, point.Value.Y);
                    return true;
                }

                if (source is ItemValue<string> str && Vector.TryParse(str.Value, out Vector parsed))
                {
                    value = parsed;
                    return true;
                }

                return false;
            }
        );
    }

    public static void AcceptNumber(this ItemValue<Point> itemValue)
    {
        itemValue.RegisterReceiver(
            (source, out value) =>
            {
                value = default;

                if (ToNumber(source, out float numValue))
                {
                    value = new Point(numValue, numValue);
                    return true;
                }

                if (source is ItemValue<Size> size)
                {
                    value = new Point(size.Value.Width, size.Value.Height);
                    return true;
                }

                if (source is ItemValue<Vector> vec)
                {
                    value = new Point(vec.Value.X, vec.Value.Y);
                    return true;
                }

                if (source is ItemValue<string> str && Point.TryParse(str.Value, out Point parsed))
                {
                    value = parsed;
                    return true;
                }

                return false;
            }
        );
    }

    public static void AcceptNumber(this ItemValue<Size> itemValue)
    {
        itemValue.RegisterReceiver(
            (source, out value) =>
            {
                value = default;

                if (ToNumber(source, out float numValue))
                {
                    value = new Size(numValue, numValue);
                    return true;
                }

                if (source is ItemValue<Point> point)
                {
                    value = new Size(point.Value.X, point.Value.Y);
                    return true;
                }

                if (source is ItemValue<Vector> vec)
                {
                    value = new Size(vec.Value.X, vec.Value.Y);
                    return true;
                }

                if (source is ItemValue<string> str && Size.TryParse(str.Value, out Size parsed))
                {
                    value = parsed;
                    return true;
                }

                return false;
            }
        );
    }

    public static void AcceptNumber(this ItemValue<Rect> itemValue)
    {
        itemValue.RegisterReceiver(
            (source, out value) =>
            {
                value = default;

                if (ToNumber(source, out float numValue))
                {
                    value = new Rect(numValue, numValue, numValue, numValue);
                    return true;
                }

                if (source is ItemValue<Size> size)
                {
                    value = new Rect(size.Value);
                    return true;
                }

                if (source is ItemValue<string> str && Rect.TryParse(str.Value, out Rect parsed))
                {
                    value = parsed;
                    return true;
                }

                return false;
            }
        );
    }

    public static void AcceptNumber(this ItemValue<PixelPoint> itemValue)
    {
        itemValue.RegisterReceiver(
            (source, out value) =>
            {
                value = default;

                if (ToNumber(source, out int numValue))
                {
                    value = new PixelPoint(numValue, numValue);
                    return true;
                }

                if (source is ItemValue<PixelSize> size)
                {
                    value = new PixelPoint(size.Value.Width, size.Value.Height);
                    return true;
                }

                if (source is ItemValue<string> str && PixelPoint.TryParse(str.Value, out PixelPoint parsed))
                {
                    value = parsed;
                    return true;
                }

                return false;
            }
        );
    }

    public static void AcceptNumber(this ItemValue<PixelSize> itemValue)
    {
        itemValue.RegisterReceiver(
            (source, out value) =>
            {
                value = default;

                if (ToNumber(source, out int numValue))
                {
                    value = new PixelSize(numValue, numValue);
                    return true;
                }

                if (source is ItemValue<PixelPoint> point)
                {
                    value = new PixelSize(point.Value.X, point.Value.Y);
                    return true;
                }

                if (source is ItemValue<string> str && PixelSize.TryParse(str.Value, out PixelSize parsed))
                {
                    value = parsed;
                    return true;
                }

                return false;
            }
        );
    }

    public static void AcceptNumber(this ItemValue<PixelRect> itemValue)
    {
        itemValue.RegisterReceiver(
            (source, out value) =>
            {
                value = default;

                if (ToNumber(source, out int numValue))
                {
                    value = new PixelRect(numValue, numValue, numValue, numValue);
                    return true;
                }

                if (source is ItemValue<PixelSize> size)
                {
                    value = new PixelRect(size.Value);
                    return true;
                }

                if (source is ItemValue<string> str && PixelRect.TryParse(str.Value, out PixelRect parsed))
                {
                    value = parsed;
                    return true;
                }

                return false;
            }
        );
    }

    // A number is a time in seconds.
    public static void AcceptNumber(this ItemValue<MediaTime> itemValue)
    {
        itemValue.RegisterReceiver(
            (source, out value) =>
            {
                value = default;

                if (ToNumber(source, out double numValue))
                {
                    value = MediaTime.FromSeconds(numValue);
                    return true;
                }

                return false;
            }
        );
    }

    private static bool ToNumber<T>(IItemValue source, out T value)
        where T : INumber<T>
    {
        try
        {
            if (source is ItemValue<double> @double)
            {
                value = T.CreateTruncating(@double.Value);
            }
            else if (source is ItemValue<Half> half)
            {
                value = T.CreateTruncating(half.Value);
            }
            else if (source is ItemValue<short> @short)
            {
                value = T.CreateTruncating(@short.Value);
            }
            else if (source is ItemValue<long> @long)
            {
                value = T.CreateTruncating(@long.Value);
            }
            else if (source is ItemValue<Int128> int128)
            {
                value = T.CreateTruncating(int128.Value);
            }
            else if (source is ItemValue<nint> nint)
            {
                value = T.CreateTruncating(nint.Value);
            }
            else if (source is ItemValue<sbyte> @sbyte)
            {
                value = T.CreateTruncating(@sbyte.Value);
            }
            else if (source is ItemValue<float> @float)
            {
                value = T.CreateTruncating(@float.Value);
            }
            else if (source is ItemValue<char> @char)
            {
                value = T.CreateTruncating(@char.Value);
            }
            else if (source is ItemValue<decimal> @decimal)
            {
                value = T.CreateTruncating(@decimal.Value);
            }
            else if (source is ItemValue<ushort> @ushort)
            {
                value = T.CreateTruncating(@ushort.Value);
            }
            else if (source is ItemValue<uint> @uint)
            {
                value = T.CreateTruncating(@uint.Value);
            }
            else if (source is ItemValue<ulong> @ulong)
            {
                value = T.CreateTruncating(@ulong.Value);
            }
            else if (source is ItemValue<UInt128> uInt128)
            {
                value = T.CreateTruncating(uInt128.Value);
            }
            else if (source is ItemValue<nuint> nuint)
            {
                value = T.CreateTruncating(nuint.Value);
            }
            else if (source is ItemValue<byte> @byte)
            {
                value = T.CreateTruncating(@byte.Value);
            }
            else if (source is ItemValue<int> @int)
            {
                value = T.CreateTruncating(@int.Value);
            }
            else
            {
                value = default!;
                return false;
            }

            return true;
        }
        catch
        {
            value = default!;
            return false;
        }
    }
}
