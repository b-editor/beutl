using Beutl.Services;

namespace Beutl.UnitTests.Core;

[TestFixture]
public class LibraryServiceTests
{
    private const string Format = "Beutl.UnitTests.SnapshotItem";

    [Test]
    public void GetTypesFromFormat_returns_a_copy_that_later_registrations_leave_unchanged()
    {
        using var library = new LibraryService();
        using var other = new LibraryService();
        IReadOnlySet<Type> before = library.GetTypesFromFormat(Format);
        library.Register<SnapshotItem>(Format, "Snapshot item");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(before, Is.Empty);
            Assert.That(library.GetTypesFromFormat(Format), Is.EquivalentTo(new[] { typeof(SnapshotItem) }));
            Assert.That(other.GetTypesFromFormat(Format), Is.Empty);
        }
    }

    [Test]
    public void A_group_registered_by_name_keeps_the_id_of_a_later_registration()
    {
        using var library = new LibraryService();
        const string id = "Beutl.UnitTests.Group";
        library.RegisterGroup("Group", group => group.Add<SnapshotItem>(Format, "First"));
        var first = (GroupLibraryItem)library.Items.Single();

        library.RegisterGroup("Group", null, id, group => group.Add<SnapshotItem>(Format, "Second"));
        library.RegisterGroup("Translated title", null, id, group => group.Add<SnapshotItem>(Format, "Third"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(library.Items.Single(), Is.SameAs(first));
            Assert.That(first.Id, Is.EqualTo(id));
            Assert.That(first.Items.Select(item => item.DisplayName), Is.EqualTo(new[] { "First", "Second", "Third" }));
        }
    }

    [Test]
    public void A_type_based_item_creates_a_default_instance_and_keeps_its_old_constructor()
    {
        using var library = new LibraryService();
        library.Register<SnapshotItem>(Format, "Type based");

        using (Assert.EnterMultipleScope())
        {
            SingleTypeLibraryItem item = library.GetItemsFromFormat(Format).OfType<SingleTypeLibraryItem>().Single();
            Assert.That(item.Id, Is.Null);
            Assert.That((object?)item.InstanceFactory, Is.Null);
            Assert.That(item.IsConfigured, Is.False);
            Assert.That(item.CreateInstance(), Is.TypeOf<SnapshotItem>());
            Assert.That(library.CreateInstance(null, typeof(SnapshotItem)), Is.TypeOf<SnapshotItem>());
            Assert.That(library.FindItem(typeof(SnapshotItem)), Is.SameAs(item));
            Assert.That(library.GetTypesFromFormat(Format), Is.EquivalentTo(new[] { typeof(SnapshotItem) }));
        }
    }

    [Test]
    public void A_configured_item_creates_the_configured_instance_by_id_and_preserves_its_settings()
    {
        using var library = new LibraryService();
        const string id = "Beutl.UnitTests.Configured";
        var item = new SingleTypeLibraryItem(
            Format,
            typeof(SnapshotItem),
            "Configured",
            "Created with settings",
            id,
            () => new SnapshotItem { Value = 42 }
        );
        LibraryItemRegistration registration = library.RegisterItems([item]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.IsConfigured, Is.True);
            Assert.That(item.Id, Is.EqualTo(id));
            Assert.That(library.FindItem(id), Is.SameAs(item));
            Assert.That(library.GetItemsFromFormat(Format), Is.EqualTo(new[] { item }));
            Assert.That(library.GetTypesFromFormat(Format), Is.EquivalentTo(new[] { typeof(SnapshotItem) }));

            var fromLibrary = (SnapshotItem)library.CreateInstance(id, typeof(SnapshotItem));
            var fromFactory = (SnapshotItem)LibraryItemFactory.CreateInstance(library, id, typeof(SnapshotItem));
            var fromItem = (SnapshotItem)item.CreateInstance();
            Assert.That(fromLibrary.Value, Is.EqualTo(42));
            Assert.That(fromFactory.Value, Is.EqualTo(42));
            Assert.That(fromItem.Value, Is.EqualTo(42));
            Assert.That(fromLibrary, Is.Not.SameAs(fromFactory));
        }

        registration.Dispose();
    }

    [Test]
    public void A_configured_item_falls_back_to_the_type_when_the_id_is_missing_or_unknown()
    {
        using var library = new LibraryService();
        library.RegisterItems([
            new SingleTypeLibraryItem(Format, typeof(SnapshotItem), "Configured", null, "Beutl.UnitTests.Known", () =>
                new SnapshotItem { Value = 7 }
            ),
        ]);

        var noId = (SnapshotItem)library.CreateInstance(null, typeof(SnapshotItem));
        var unknownId = (SnapshotItem)library.CreateInstance("Beutl.UnitTests.Unknown", typeof(SnapshotItem));

        Assert.Multiple(() =>
        {
            Assert.That(noId.Value, Is.Zero);
            Assert.That(unknownId.Value, Is.Zero);
        });
    }

    [Test]
    public void A_factory_returning_another_type_is_rejected()
    {
        var item = new SingleTypeLibraryItem(Format, typeof(SnapshotItem), "Wrong", null, "Beutl.UnitTests.Wrong", () =>
            new object()
        );

        Assert.That(() => item.CreateInstance(), Throws.InvalidOperationException);
    }

    [Test]
    public void Replacing_and_removing_a_registration_raise_ItemsChanged_and_leave_other_items_alone()
    {
        using var library = new LibraryService();
        const string builtInName = "Built in";
        const string otherName = "Other extension";
        const string ownId = "Beutl.UnitTests.Own";
        const string ownName = "Own first";
        const string replacedName = "Own second";
        const string otherId = "Beutl.UnitTests.Other";
        library.Register<SnapshotItem>(Format, builtInName);
        LibraryItemRegistration other = library.RegisterItems([
            new SingleTypeLibraryItem(Format, typeof(SnapshotItem), otherName, null, otherId, () =>
                new SnapshotItem { Value = 2 }
            ),
        ]);
        LibraryItemRegistration own = library.RegisterItems([
            new SingleTypeLibraryItem(Format, typeof(SnapshotItem), ownName, null, ownId, () =>
                new SnapshotItem { Value = 1 }
            ),
        ]);
        int changes = 0;
        library.ItemsChanged += (_, _) => changes++;

        own.Replace([
            new SingleTypeLibraryItem(Format, typeof(SnapshotItem), replacedName, null, ownId, () =>
                new SnapshotItem { Value = 3 }
            ),
        ]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(changes, Is.EqualTo(1));
            Assert.That(library.FindItem(ownId), Is.TypeOf<SingleTypeLibraryItem>());
            Assert.That(library.FindItem(ownId)!.DisplayName, Is.EqualTo(replacedName));
            Assert.That(((SnapshotItem)library.CreateInstance(ownId, typeof(SnapshotItem))).Value, Is.EqualTo(3));
            Assert.That(library.FindItem(otherId)!.DisplayName, Is.EqualTo(otherName));
            Assert.That(
                library.Items.OfType<SingleTypeLibraryItem>().Select(item => item.DisplayName),
                Is.EquivalentTo(new[] { builtInName, otherName, replacedName })
            );

            Assert.That(
                () =>
                    own.Replace([
                        new SingleTypeLibraryItem(Format, typeof(SnapshotItem), "Conflicting", null, otherId, () =>
                            new SnapshotItem()
                        ),
                    ]),
                Throws.InvalidOperationException
            );
            Assert.That(
                library.FindItem(ownId)!.DisplayName,
                Is.EqualTo(replacedName),
                "A rejected replacement leaves the registration as it was."
            );
            Assert.That(
                library.FindItem(otherId)!.DisplayName,
                Is.EqualTo(otherName),
                "One registration cannot replace another registration's item."
            );
        }

        own.Remove();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(changes, Is.EqualTo(2));
            Assert.That(library.FindItem(ownId), Is.Null);
            Assert.That(library.FindItem(otherId)!.DisplayName, Is.EqualTo(otherName));
            Assert.That(
                library.Items.OfType<SingleTypeLibraryItem>().Select(item => item.DisplayName),
                Is.EquivalentTo(new[] { builtInName, otherName })
            );
            Assert.That(library.GetTypesFromFormat(Format), Is.EquivalentTo(new[] { typeof(SnapshotItem) }));
        }

        other.Remove();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(changes, Is.EqualTo(3));
            Assert.That(
                library.Items.OfType<SingleTypeLibraryItem>().Select(item => item.DisplayName),
                Is.EqualTo(new[] { builtInName })
            );
            Assert.That(library.FindItem(otherId), Is.Null);
        }
    }

    [Test]
    public void Stable_ids_must_be_unique_inside_and_across_registrations()
    {
        using var library = new LibraryService();
        const string id = "Beutl.UnitTests.Unique";
        library.RegisterItems([
            new SingleTypeLibraryItem(Format, typeof(SnapshotItem), "First", null, id, () => new SnapshotItem()),
        ]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                () =>
                    library.RegisterItems([
                        new SingleTypeLibraryItem(Format, typeof(SnapshotItem), "Second", null, id, () =>
                            new SnapshotItem()
                        ),
                    ]),
                Throws.InvalidOperationException
            );
            Assert.That(
                () =>
                    library.RegisterItems([
                        new SingleTypeLibraryItem(
                            Format,
                            typeof(SnapshotItem),
                            "A",
                            null,
                            "Beutl.UnitTests.DuplicateInBatch",
                            () => new SnapshotItem()
                        ),
                        new SingleTypeLibraryItem(
                            Format,
                            typeof(SnapshotItem),
                            "B",
                            null,
                            "Beutl.UnitTests.DuplicateInBatch",
                            () => new SnapshotItem()
                        ),
                    ]),
                Throws.InvalidOperationException
            );
            Assert.That(library.GetItemsFromFormat(Format), Has.Count.EqualTo(1));
        }
    }

    [Test]
    public void A_configured_group_merges_into_an_existing_group_and_is_pruned_when_removed()
    {
        using var library = new LibraryService();
        library.RegisterGroup("Effects", null, "Beutl.UnitTests.Root", root =>
            root.AddGroup("Category", null, "Beutl.UnitTests.Category", category =>
                category.Add<SnapshotItem>(Format, "Built in")
            )
        );

        const string id = "Beutl.UnitTests.ConfiguredInGroup";
        LibraryItemRegistration registration = library.RegisterItems([
            new GroupLibraryItem("Translated effects", null, "Beutl.UnitTests.Root")
                .AddGroup("Translated category", null, "Beutl.UnitTests.Category", category =>
                    category.AddConfigured(id, Format, typeof(SnapshotItem), "Configured", () =>
                        new SnapshotItem { Value = 9 }
                    )
                )
                .AddGroup("Extension category", null, "Beutl.UnitTests.ExtensionCategory", category =>
                    category.AddConfigured(
                        "Beutl.UnitTests.ConfiguredInNewCategory",
                        Format,
                        typeof(SnapshotItem),
                        "New category item",
                        () => new SnapshotItem()
                    )
                ),
        ]);

        GroupLibraryItem root = (GroupLibraryItem)library.Items.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(library.Items, Has.Count.EqualTo(1));
            Assert.That(
                root.Items.OfType<GroupLibraryItem>().Select(group => group.Id),
                Does.Contain("Beutl.UnitTests.Category").And.Contain("Beutl.UnitTests.ExtensionCategory")
            );
            Assert.That(
                root.Items.OfType<GroupLibraryItem>()
                    .Single(group => group.Id == "Beutl.UnitTests.Category")
                    .Items.OfType<SingleTypeLibraryItem>()
                    .Select(item => item.DisplayName),
                Is.EquivalentTo(new[] { "Built in", "Configured" })
            );
            Assert.That(library.FindItem(id), Is.InstanceOf<SingleTypeLibraryItem>());
        }

        registration.Remove();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(library.Items, Has.Count.EqualTo(1));
            Assert.That(
                root.Items.OfType<GroupLibraryItem>().Select(group => group.Id),
                Is.EqualTo(new[] { "Beutl.UnitTests.Category" }),
                "The shared built-in category stays, while the empty extension category goes."
            );
            Assert.That(
                root.Items.OfType<GroupLibraryItem>()
                    .Single()
                    .Items.OfType<SingleTypeLibraryItem>()
                    .Select(item => item.DisplayName),
                Is.EqualTo(new[] { "Built in" })
            );
            Assert.That(library.FindItem(id), Is.Null);
        }
    }

    [Test]
    public void Extensions_sharing_a_group_remove_only_their_own_items()
    {
        using var library = new LibraryService();
        const string groupId = "Beutl.UnitTests.SharedGroup";
        const string firstId = "Beutl.UnitTests.Shared.First";
        const string secondId = "Beutl.UnitTests.Shared.Second";
        LibraryItemRegistration first = library.RegisterItems([
            new GroupLibraryItem("Shared", null, groupId).AddConfigured(
                firstId,
                Format,
                typeof(SnapshotItem),
                "First",
                () => new SnapshotItem { Value = 1 }
            ),
        ]);
        LibraryItemRegistration second = library.RegisterItems([
            new GroupLibraryItem("Shared", null, groupId).AddConfigured(
                secondId,
                Format,
                typeof(SnapshotItem),
                "Second",
                () => new SnapshotItem { Value = 2 }
            ),
        ]);

        first.Remove();

        GroupLibraryItem shared = (GroupLibraryItem)library.Items.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(shared.Id, Is.EqualTo(groupId));
            Assert.That(library.FindItem(firstId), Is.Null);
            Assert.That(library.FindItem(secondId), Is.Not.Null);
            Assert.That(
                shared.Items.OfType<SingleTypeLibraryItem>().Select(item => item.DisplayName),
                Is.EqualTo(new[] { "Second" })
            );
        }

        second.Remove();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(library.Items, Is.Empty);
            Assert.That(library.FindItem(secondId), Is.Null);
        }
    }

    [Test]
    public void Unloading_a_type_removes_its_configured_items_and_their_ids()
    {
        using var library = new LibraryService();
        const string id = "Beutl.UnitTests.Unloadable";
        var configured = new SingleTypeLibraryItem(Format, typeof(UnloadableItem), "Unloadable", null, id, () =>
            new UnloadableItem()
        );
        LibraryItemRegistration registration = library.RegisterItems([configured]);

        TypeUnloadNotifier.NotifyUnloading([typeof(UnloadableItem)]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(library.Items, Is.Empty);
            Assert.That(library.FindItem(id), Is.Null);
            Assert.That(library.GetTypesFromFormat(Format), Is.Empty);
        }

        registration.Remove();
    }

    [Test]
    public void Replacing_with_reused_items_and_groups_preserves_their_types_and_children()
    {
        using var library = new LibraryService();
        const string itemId = "Beutl.UnitTests.Reused.Item";
        const string groupId = "Beutl.UnitTests.Reused.Group";
        const string childId = "Beutl.UnitTests.Reused.Child";
        var item = new SingleTypeLibraryItem(Format, typeof(SnapshotItem), "Reused item", null, itemId, () =>
            new SnapshotItem { Value = 4 }
        );
        var group = new GroupLibraryItem("Reused group", null, groupId).AddConfigured(
            childId,
            Format,
            typeof(SnapshotItem),
            "Reused child",
            () => new SnapshotItem { Value = 9 }
        );
        var registration = library.RegisterItems([item, group]);

        registration.Replace([item, group]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(library.FindItem(itemId), Is.SameAs(item));
            Assert.That(library.FindItem(childId), Is.Not.Null);
            Assert.That(item.CreateInstance(), Is.TypeOf<SnapshotItem>());
            Assert.That(library.GetTypesFromFormat(Format), Is.EquivalentTo(new[] { typeof(SnapshotItem) }));
            Assert.That(
                library.GetItemsFromFormat(Format).OfType<SingleTypeLibraryItem>().Select(single => single.Id),
                Is.EquivalentTo(new[] { itemId, childId })
            );
        }

        registration.Remove();
        registration.Remove();
        Assert.Multiple(() =>
        {
            Assert.That(library.FindItem(itemId), Is.Null);
            Assert.That(library.FindItem(childId), Is.Null);
            Assert.That(library.GetTypesFromFormat(Format), Is.Empty);
            Assert.That(library.Items, Is.Empty);
        });
    }

    [Test]
    public void A_stale_configured_id_for_another_type_falls_back_to_the_requested_type()
    {
        using var library = new LibraryService();
        const string id = "Beutl.UnitTests.StaleType";
        LibraryItemRegistration registration = library.RegisterItems([
            new SingleTypeLibraryItem(Format, typeof(SnapshotItem), "Configured", null, id, () =>
                new SnapshotItem { Value = 3 }
            ),
        ]);

        object created = LibraryItemFactory.CreateInstance(library, id, typeof(OtherSnapshotItem));

        Assert.Multiple(() =>
        {
            Assert.That(created, Is.TypeOf<OtherSnapshotItem>());
            Assert.That(((SnapshotItem)library.CreateInstance(id, typeof(SnapshotItem))).Value, Is.EqualTo(3));
        });
        registration.Remove();
    }

    private sealed class SnapshotItem
    {
        public int Value { get; set; }
    }

    private sealed class OtherSnapshotItem;

    private sealed class UnloadableItem;
}
