using Beutl.Graphics.Rendering.Requests;

namespace Beutl.UnitTests.Engine.Graphics.Rendering.Recording;

// Each test pools its own element type: the pools are per thread and per type, so nothing another test
// left on this thread can change what these see.
[TestFixture]
public sealed class RecordingCollectionPoolTests
{
    [Test]
    public void AReturnedListComesBackEmpty()
    {
        List<ListItem> list = RecordingCollectionPool<ListItem>.RentList();
        list.Add(new ListItem());
        RecordingCollectionPool<ListItem>.Return(list, sizeLimit: 8, poolLimit: 4);

        List<ListItem> rented = RecordingCollectionPool<ListItem>.RentList();

        Assert.Multiple(() =>
        {
            Assert.That(rented, Is.SameAs(list), "The pool hands a returned list out again.");
            Assert.That(rented, Is.Empty, "Nothing the last tenant added may reach the next.");
        });
    }

    [Test]
    public void AListThatHeldMoreThanTheSizeLimitIsDropped()
    {
        List<OversizedListItem> list = RecordingCollectionPool<OversizedListItem>.RentList();
        for (int index = 0; index < 9; index++)
            list.Add(new OversizedListItem());
        RecordingCollectionPool<OversizedListItem>.Return(list, sizeLimit: 8, poolLimit: 4);

        Assert.That(
            RecordingCollectionPool<OversizedListItem>.RentList(),
            Is.Not.SameAs(list),
            "An outsized list must not pin its capacity in the pool."
        );
    }

    [Test]
    public void TheListPoolKeepsNoMoreThanItsLimit()
    {
        List<PooledListItem>[] returned = RentLists(6);
        foreach (List<PooledListItem> list in returned)
            RecordingCollectionPool<PooledListItem>.Return(list, sizeLimit: 8, poolLimit: 4);

        List<PooledListItem>[] rented = RentLists(6);

        Assert.That(rented.Count(list => returned.Contains(list)), Is.EqualTo(4));

        static List<PooledListItem>[] RentLists(int count) =>
            [.. Enumerable.Range(0, count).Select(_ => RecordingCollectionPool<PooledListItem>.RentList())];
    }

    [Test]
    public void AReturnedSetComesBackEmpty()
    {
        HashSet<SetItem> set = RecordingCollectionPool<SetItem>.RentSet();
        set.Add(new SetItem());
        RecordingCollectionPool<SetItem>.Return(set, sizeLimit: 8, poolLimit: 4);

        HashSet<SetItem> rented = RecordingCollectionPool<SetItem>.RentSet();

        Assert.Multiple(() =>
        {
            Assert.That(rented, Is.SameAs(set), "The pool hands a returned set out again.");
            Assert.That(rented, Is.Empty, "Nothing the last tenant added may reach the next.");
        });
    }

    [Test]
    public void ASetThatHeldMoreThanTheSizeLimitIsDropped()
    {
        HashSet<OversizedSetItem> set = RecordingCollectionPool<OversizedSetItem>.RentSet();
        for (int index = 0; index < 9; index++)
            set.Add(new OversizedSetItem());
        RecordingCollectionPool<OversizedSetItem>.Return(set, sizeLimit: 8, poolLimit: 4);

        Assert.That(
            RecordingCollectionPool<OversizedSetItem>.RentSet(),
            Is.Not.SameAs(set),
            "An outsized set must not pin its buckets in the pool."
        );
    }

    [Test]
    public void TheSetPoolKeepsNoMoreThanItsLimit()
    {
        HashSet<PooledSetItem>[] returned = RentSets(6);
        foreach (HashSet<PooledSetItem> set in returned)
            RecordingCollectionPool<PooledSetItem>.Return(set, sizeLimit: 8, poolLimit: 4);

        HashSet<PooledSetItem>[] rented = RentSets(6);

        Assert.That(rented.Count(set => returned.Contains(set)), Is.EqualTo(4));

        static HashSet<PooledSetItem>[] RentSets(int count) =>
            [.. Enumerable.Range(0, count).Select(_ => RecordingCollectionPool<PooledSetItem>.RentSet())];
    }

    // Equal by value, so a set that compared them by value instead of by reference would hold only one.
    [Test]
    public void ARentedSetComparesByReference()
    {
        HashSet<EqualItem> set = RecordingCollectionPool<EqualItem>.RentSet();

        set.Add(new EqualItem());
        set.Add(new EqualItem());

        Assert.That(set, Has.Count.EqualTo(2));
    }

    private sealed class ListItem;

    private sealed class OversizedListItem;

    private sealed class PooledListItem;

    private sealed class SetItem;

    private sealed class OversizedSetItem;

    private sealed class PooledSetItem;

    private sealed record EqualItem;
}
