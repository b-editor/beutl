using System.Collections;
using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Beutl.Engine.SourceGenerators.Models;

/// <summary>
/// Wraps an <see cref="ImmutableArray{T}"/> with value-based structural equality so incremental
/// source generator pipelines cache outputs across unchanged compilations.
/// </summary>
public readonly struct EquatableArray<T>(ImmutableArray<T> array)
    : IEquatable<EquatableArray<T>>, IReadOnlyList<T>
    where T : IEquatable<T>
{
    public static readonly EquatableArray<T> Empty = new(ImmutableArray<T>.Empty);

    private readonly ImmutableArray<T> _array = array;

    public ImmutableArray<T> Array => _array.IsDefault ? ImmutableArray<T>.Empty : _array;

    public int Length => Array.Length;

    public int Count => Array.Length;

    public bool IsEmpty => Array.IsEmpty;

    public T this[int index] => Array[index];

    public bool Equals(EquatableArray<T> other)
    {
        ImmutableArray<T> left = Array;
        ImmutableArray<T> right = other.Array;
        if (left.Length != right.Length)
        {
            return false;
        }

        for (int i = 0; i < left.Length; i++)
        {
            if (!EqualityComparer<T>.Default.Equals(left[i], right[i]))
            {
                return false;
            }
        }

        return true;
    }

    public override bool Equals(object? obj)
        => obj is EquatableArray<T> other && Equals(other);

    public override int GetHashCode()
    {
        ImmutableArray<T> items = Array;
        unchecked
        {
            int hash = 17;
            for (int i = 0; i < items.Length; i++)
            {
                hash = (hash * 31) + EqualityComparer<T>.Default.GetHashCode(items[i]);
            }

            return hash;
        }
    }

    public ImmutableArray<T>.Enumerator GetEnumerator() => Array.GetEnumerator();

    IEnumerator<T> IEnumerable<T>.GetEnumerator() => ((IEnumerable<T>)Array).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => ((IEnumerable)Array).GetEnumerator();

    public static bool operator ==(EquatableArray<T> left, EquatableArray<T> right) => left.Equals(right);

    public static bool operator !=(EquatableArray<T> left, EquatableArray<T> right) => !left.Equals(right);
}

public readonly record struct DiagnosticLocationInfo(
    string FilePath,
    TextSpan TextSpan,
    LinePositionSpan LineSpan)
{
    public Location ToLocation() => Location.Create(FilePath, TextSpan, LineSpan);

    public static DiagnosticLocationInfo? From(Location? location)
    {
        if (location is null || location == Location.None || !location.IsInSource)
        {
            return null;
        }

        FileLinePositionSpan lineSpan = location.GetLineSpan();
        return new DiagnosticLocationInfo(lineSpan.Path, location.SourceSpan, lineSpan.Span);
    }
}

public readonly record struct ContainingTypeInfo(
    string TypeKeyword,
    string Name,
    string TypeParameterList,
    string DisplayName,
    bool IsPartial,
    DiagnosticLocationInfo? NonPartialLocation);
