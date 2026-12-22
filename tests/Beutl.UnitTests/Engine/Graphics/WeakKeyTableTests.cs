using System.Runtime.CompilerServices;
using Beutl.Graphics;

namespace Beutl.UnitTests.Engine.Graphics;

[TestFixture]
public sealed class WeakKeyTableTests
{
    [Test]
    public void TableMatchesAReferenceIdentityDictionary()
    {
        var table = new WeakKeyTable<object, Marker>();
        try
        {
            var model = new Dictionary<object, Marker>(ReferenceEqualityComparer.Instance);
            var random = new Random(1729);
            var keys = Enumerable.Range(0, 200).Select(_ => new object()).ToArray();
            for (int operation = 0; operation < 5000; operation++)
            {
                object key = keys[random.Next(keys.Length)];
                switch (random.Next(4))
                {
                    case 0:
                        {
                            var marker = new Marker(operation);
                            bool added = table.TryAdd(key, marker);
                            Assert.That(added, Is.EqualTo(!model.ContainsKey(key)));
                            if (added)
                            {
                                model[key] = marker;
                            }

                            break;
                        }
                    case 1:
                        {
                            bool found = table.TryGetValue(key, out Marker? value);
                            Assert.That(found, Is.EqualTo(model.TryGetValue(key, out Marker? expected)));
                            if (found)
                            {
                                Assert.That(value, Is.SameAs(model[key]));
                            }

                            break;
                        }
                    case 2:
                        {
                            bool removed = table.Remove(key);
                            Assert.That(removed, Is.EqualTo(model.Remove(key)));
                            break;
                        }
                    default:
                        if (random.Next(100) == 0)
                        {
                            table.Clear();
                            model.Clear();
                        }

                        break;
                }
            }

            foreach ((object key, Marker marker) in model)
            {
                Assert.That(table.TryGetValue(key, out Marker? value), Is.True);
                Assert.That(value, Is.SameAs(marker));
            }
        }
        finally
        {
            table.Clear();
        }
    }

    [Test]
    public void TableUsesReferenceIdentityInsteadOfEquals()
    {
        var table = new WeakKeyTable<string, Marker>();
        try
        {
            var first = new string('a', 4);
            var second = new string('a', 4);
            var firstMarker = new Marker(1);
            var secondMarker = new Marker(2);

            Assert.That(table.TryAdd(first, firstMarker), Is.True);
            Assert.That(table.TryGetValue(second, out _), Is.False);
            Assert.That(table.TryAdd(second, secondMarker), Is.True);
            Assert.That(table.TryGetValue(first, out Marker? foundFirst), Is.True);
            Assert.That(table.TryGetValue(second, out Marker? foundSecond), Is.True);

            Assert.Multiple(() =>
            {
                Assert.That(foundFirst, Is.SameAs(firstMarker));
                Assert.That(foundSecond, Is.SameAs(secondMarker));
            });
        }
        finally
        {
            table.Clear();
        }
    }

    [Test]
    public void ValuesDoNotKeepTheirKeyAlive()
    {
        var table = new WeakKeyTable<object, ReferencingValue>();
        try
        {
            var references = AddAndDropKey(table);

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            Assert.Multiple(() =>
            {
                Assert.That(references.Key.IsAlive, Is.False);
                Assert.That(references.Value.IsAlive, Is.False);
            });

            var liveKey = new object();
            var replacement = new ReferencingValue(liveKey);
            Assert.That(table.TryAdd(liveKey, replacement), Is.True);
            Assert.That(table.TryGetValue(liveKey, out ReferencingValue? found), Is.True);
            Assert.That(found, Is.SameAs(replacement));
            GC.KeepAlive(table);
        }
        finally
        {
            table.Clear();
        }
    }

    [Test]
    public void ClearReleasesTheHandlesItHolds()
    {
        var table = new WeakKeyTable<object, Marker>();
        try
        {
            for (int index = 0; index < 64; index++)
            {
                table.Add(new object(), new Marker(index));
            }

            table.Clear();

            for (int index = 0; index < 64; index++)
            {
                var key = new object();
                Assert.That(table.TryAdd(key, new Marker(index)), Is.True);
                Assert.That(table.TryGetValue(key, out _), Is.True);
            }
        }
        finally
        {
            table.Clear();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Key, WeakReference Value) AddAndDropKey(
        WeakKeyTable<object, ReferencingValue> table)
    {
        var key = new object();
        var value = new ReferencingValue(key);
        table.Add(key, value);
        return (new WeakReference(key), new WeakReference(value));
    }

    private sealed class Marker(int value)
    {
        public int Value { get; } = value;
    }

    private sealed class ReferencingValue(object key)
    {
        public object Key { get; } = key;
    }
}
