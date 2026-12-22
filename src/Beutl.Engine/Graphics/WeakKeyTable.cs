using System.Diagnostics.CodeAnalysis;
using System.Runtime;
using System.Runtime.CompilerServices;

namespace Beutl.Graphics;

/// <summary>
/// A reference-identity hash table that holds its keys weakly and keeps each value alive only while its key is alive.
/// </summary>
/// <remarks>
/// Built on <see cref="DependentHandle"/> instead of <see cref="ConditionalWeakTable{TKey,TValue}"/>. A
/// <see cref="ConditionalWeakTable{TKey,TValue}"/> creates a finalizable container whenever its capacity grows, so a
/// short-lived table that fills up leaves every container it replaced to the finalizer. This table stores the handles
/// in one array instead: the garbage collector clears the entries whose key has gone without running a finalizer, and
/// the owner frees the remaining handles through <see cref="Clear"/> or <see cref="Remove"/>. The table is not
/// thread-safe: the render request registry is request-scoped, and <see cref="SurfaceSnapshot"/> guards its static
/// table with its existing lock.
/// </remarks>
internal sealed class WeakKeyTable<TKey, TValue>
    where TKey : class
    where TValue : class
{
    private const int MinimumCapacity = 8;
    private struct Entry
    {
        internal int HashCode;
        internal DependentHandle Handle;
    }

    private Entry[] _entries;
    private int _occupied;

    public WeakKeyTable(int minimumCapacity = MinimumCapacity)
    {
        int capacity = MinimumCapacity;
        while (capacity < minimumCapacity)
        {
            capacity <<= 1;
        }

        _entries = new Entry[capacity];
    }

    public bool TryGetValue(TKey key, [NotNullWhen(true)] out TValue? value)
    {
        ArgumentNullException.ThrowIfNull(key);

        Entry[] entries = _entries;
        int mask = entries.Length - 1;
        int hash = RuntimeHelpers.GetHashCode(key);
        for (int index = hash & mask; ; index = (index + 1) & mask)
        {
            ref Entry entry = ref entries[index];
            if (!entry.Handle.IsAllocated)
            {
                value = null;
                return false;
            }

            if (entry.HashCode == hash)
            {
                (object? target, object? dependent) = entry.Handle.TargetAndDependent;
                if (ReferenceEquals(target, key))
                {
                    value = (TValue)dependent!;
                    return true;
                }
            }
        }
    }

    public bool TryAdd(TKey key, TValue value)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);

        EnsureCapacity();
        Entry[] entries = _entries;
        int mask = entries.Length - 1;
        int hash = RuntimeHelpers.GetHashCode(key);
        int firstDead = -1;
        for (int index = hash & mask; ; index = (index + 1) & mask)
        {
            ref Entry entry = ref entries[index];
            if (!entry.Handle.IsAllocated)
            {
                SetEntry(firstDead >= 0 ? firstDead : index, hash, key, value);
                return true;
            }

            (object? target, _) = entry.Handle.TargetAndDependent;
            if (target is null)
            {
                if (firstDead < 0)
                {
                    firstDead = index;
                }

                continue;
            }

            if (entry.HashCode == hash && ReferenceEquals(target, key))
            {
                return false;
            }
        }
    }

    public void Add(TKey key, TValue value)
    {
        if (!TryAdd(key, value))
        {
            throw new ArgumentException("The key is already present in the table.", nameof(key));
        }
    }

    public bool Remove(TKey key)
    {
        ArgumentNullException.ThrowIfNull(key);

        Entry[] entries = _entries;
        int mask = entries.Length - 1;
        int hash = RuntimeHelpers.GetHashCode(key);
        for (int index = hash & mask; entries[index].Handle.IsAllocated; index = (index + 1) & mask)
        {
            ref Entry entry = ref entries[index];
            if (entry.HashCode != hash)
            {
                continue;
            }

            (object? target, _) = entry.Handle.TargetAndDependent;
            if (!ReferenceEquals(target, key))
            {
                continue;
            }

            entry.Handle.Dispose();
            entries[index] = default;
            _occupied--;
            ShiftDeletion(index);
            return true;
        }

        return false;
    }

    public void Clear()
    {
        Entry[] entries = _entries;
        for (int index = 0; index < entries.Length; index++)
        {
            ref Entry entry = ref entries[index];
            if (entry.Handle.IsAllocated)
            {
                entry.Handle.Dispose();
                entry = default;
            }
        }

        _occupied = 0;
        if (entries.Length > MinimumCapacity)
        {
            _entries = new Entry[MinimumCapacity];
        }
    }

    private void EnsureCapacity()
    {
        if ((_occupied + 1) * 4 > _entries.Length * 3)
        {
            Rehash();
        }
    }

    private void SetEntry(int index, int hash, TKey key, TValue value)
    {
        ref Entry entry = ref _entries[index];
        if (entry.Handle.IsAllocated)
        {
            entry.Handle.Dispose();
        }
        else
        {
            _occupied++;
        }

        entry.HashCode = hash;
        entry.Handle = new DependentHandle(key, value);
    }

    private void Rehash()
    {
        Entry[] oldEntries = _entries;
        int live = 0;
        for (int index = 0; index < oldEntries.Length; index++)
        {
            if (oldEntries[index].Handle.IsAllocated && oldEntries[index].Handle.Target is not null)
            {
                live++;
            }
        }

        int capacity = MinimumCapacity;
        while ((live + 1) * 4 > capacity * 3)
        {
            capacity <<= 1;
        }

        var entries = new Entry[capacity];
        int mask = capacity - 1;
        int occupied = 0;
        for (int index = 0; index < oldEntries.Length; index++)
        {
            ref Entry oldEntry = ref oldEntries[index];
            if (!oldEntry.Handle.IsAllocated)
            {
                continue;
            }

            int hash = oldEntry.HashCode;
            (object? target, object? dependent) = oldEntry.Handle.TargetAndDependent;
            oldEntry.Handle.Dispose();
            oldEntry = default;
            if (target is null || dependent is null)
            {
                continue;
            }

            int slot = hash & mask;
            while (entries[slot].Handle.IsAllocated)
            {
                slot = (slot + 1) & mask;
            }

            entries[slot].HashCode = hash;
            entries[slot].Handle = new DependentHandle(target, dependent);
            occupied++;
        }

        _entries = entries;
        _occupied = occupied;
    }

    private void ShiftDeletion(int hole)
    {
        Entry[] entries = _entries;
        int mask = entries.Length - 1;
        for (int next = (hole + 1) & mask; entries[next].Handle.IsAllocated; next = (next + 1) & mask)
        {
            int home = entries[next].HashCode & mask;
            if (((next - home) & mask) >= ((next - hole) & mask))
            {
                entries[hole] = entries[next];
                entries[next] = default;
                hole = next;
            }
        }
    }
}
