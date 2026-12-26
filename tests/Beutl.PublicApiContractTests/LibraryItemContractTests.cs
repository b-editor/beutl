using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Media;
using Beutl.Services;

namespace Beutl.PublicApiContractTests;

[TestFixture]
public sealed class LibraryItemContractTests
{
    [Test]
    public void An_extension_can_register_configured_items_and_create_them_by_stable_id()
    {
        using var library = new LibraryService();
        const string id = "Example.Package:Glow";
        var item = new SingleTypeLibraryItem(
            KnownLibraryItemFormats.FilterEffect,
            typeof(Blur),
            "Glow",
            "Configured blur",
            id,
            () => new Blur { Sigma = { Value = new Size(8, 8) } }
        );
        var changes = 0;
        library.ItemsChanged += (_, _) => changes++;

        LibraryItemRegistration registration = library.RegisterItems([item]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(library.FindItem(id), Is.SameAs(item));
            Assert.That(changes, Is.EqualTo(1));
            Assert.That(((Blur)library.CreateInstance(id, typeof(Blur))).Sigma.Value, Is.EqualTo(new Size(8, 8)));
            Assert.That(
                ((Blur)LibraryItemFactory.CreateInstance(library, id, typeof(Blur))).Sigma.Value,
                Is.EqualTo(new Size(8, 8))
            );
        }

        var replacement = new SingleTypeLibraryItem(
            KnownLibraryItemFormats.FilterEffect,
            typeof(Blur),
            "Glow wide",
            description: null,
            id,
            () => new Blur { Sigma = { Value = new Size(16, 16) } }
        );
        registration.Replace([replacement]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(library.FindItem(id), Is.SameAs(replacement));
            Assert.That(((Blur)library.CreateInstance(id, typeof(Blur))).Sigma.Value, Is.EqualTo(new Size(16, 16)));
            Assert.That(changes, Is.EqualTo(2));
        }

        registration.Remove();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(library.Items, Is.Empty);
            Assert.That(library.FindItem(id), Is.Null);
            Assert.That(changes, Is.EqualTo(3));
        }
    }

    [Test]
    public void A_configured_item_inside_a_group_merges_and_unloads_with_its_group()
    {
        using var library = new LibraryService();
        const string id = "Example.Package:Grouped";
        LibraryItemRegistration registration = library.RegisterItems([
            new GroupLibraryItem("Glow collection", null, "Example.Package.Effects").AddGroup(
                "Glow category",
                null,
                "Example.Package.Glow",
                group =>
                    group.AddConfigured(id, KnownLibraryItemFormats.FilterEffect, typeof(Blur), "Grouped glow", () =>
                        new Blur { Sigma = { Value = new Size(12, 9) } }
                    )
            ),
        ]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(library.Items.OfType<GroupLibraryItem>().Single().Id, Is.EqualTo("Example.Package.Effects"));
            Assert.That(library.FindItem(id), Is.InstanceOf<SingleTypeLibraryItem>());
            Assert.That(library.GetItemsFromFormat(KnownLibraryItemFormats.FilterEffect), Has.Count.EqualTo(1));
        }

        registration.Dispose();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(library.Items, Is.Empty);
            Assert.That(library.FindItem(id), Is.Null);
        }
    }

    [Test]
    public void The_type_based_constructor_and_default_creation_still_work()
    {
        var item = new SingleTypeLibraryItem(KnownLibraryItemFormats.FilterEffect, typeof(Blur), "Blur");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                typeof(SingleTypeLibraryItem).GetConstructor([
                    typeof(string),
                    typeof(Type),
                    typeof(string),
                    typeof(string),
                ]),
                Is.Not.Null
            );
            Assert.That(item.Id, Is.Null);
            Assert.That(item.IsConfigured, Is.False);
            Assert.That(item.CreateInstance(), Is.TypeOf<Blur>());
        }
    }
}
