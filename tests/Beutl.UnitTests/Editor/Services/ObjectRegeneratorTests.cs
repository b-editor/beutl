using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor.Services;

[TestFixture]
public class ObjectRegeneratorTests
{
    [Test]
    public void ACopyKnowsWhatItWasMadeFromUntilAsked()
    {
        var a = new Element();
        var b = new Element();
        ObjectRegenerator.Regenerate(a, out Element one);
        ObjectRegenerator.Regenerate([a, b], out Element[] both);

        Assert.That(
            new[] { one, both[0], both[1] }.Select(ObjectRegenerator.TakeSourceId),
            Is.EqualTo(new Guid?[] { a.Id.Value, a.Id.Value, b.Id.Value })
        );
        Assert.That(ObjectRegenerator.TakeSourceId(one), Is.Null);
        Assert.That(ObjectRegenerator.TakeSourceId(a), Is.Null);
    }

    [Test]
    public void Regenerate_AssignsNewIdsToEmbeddedChildren()
    {
        // Element has a Uri, so the default ReadWrite mode would emit only a file
        // reference and hide child Ids. Embed mode expands them so Ids get rewritten.
        var src = new Element
        {
            Start = { Value = MediaTime.FromSeconds(0) },
            Length = { Value = MediaTime.FromSeconds(1) },
            ZIndex = { Value = 0 },
            Uri = new Uri(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.belm")),
        };
        var child = new PortalObject();
        src.AddObject(child);
        Guid srcId = src.Id.Value;
        Guid childId = child.Id.Value;

        ObjectRegenerator.Regenerate(src, out Element regenerated);

        Assert.That(regenerated.Id.Value, Is.Not.EqualTo(srcId));
        Assert.That(regenerated.Objects.Count, Is.EqualTo(1), "Embed mode should re-materialize child objects.");
        Guid regeneratedChildId = regenerated.Objects[0].Id.Value;
        Assert.That(regeneratedChildId, Is.Not.EqualTo(Guid.Empty));
        Assert.That(regeneratedChildId, Is.Not.EqualTo(childId));
    }

    [Test]
    public void Regenerate_Array_PreservesOrderAndAssignsNewIds()
    {
        // PlaceDuplicates relies on positional zip (sourceElements[i] -> newElements[i]).
        // If Regenerate reorders the array, group remap silently corrupts.
        var a = new Element
        {
            Start = { Value = MediaTime.FromSeconds(0) },
            Length = { Value = MediaTime.FromSeconds(1) },
            Uri = new Uri(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.belm")),
        };
        var b = new Element
        {
            Start = { Value = MediaTime.FromSeconds(5) },
            Length = { Value = MediaTime.FromSeconds(2) },
            Uri = new Uri(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.belm")),
        };
        var c = new Element
        {
            Start = { Value = MediaTime.FromSeconds(10) },
            Length = { Value = MediaTime.FromSeconds(3) },
            Uri = new Uri(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.belm")),
        };
        Guid[] originalIds = [a.Id.Value, b.Id.Value, c.Id.Value];

        ObjectRegenerator.Regenerate([a, b, c], out Element[] regenerated);

        Assert.That(regenerated.Length, Is.EqualTo(3));

        Assert.That(regenerated[0].Start.Value, Is.EqualTo(a.Start.Value));
        Assert.That(regenerated[1].Start.Value, Is.EqualTo(b.Start.Value));
        Assert.That(regenerated[2].Start.Value, Is.EqualTo(c.Start.Value));

        for (int i = 0; i < regenerated.Length; i++)
        {
            Assert.That(regenerated[i].Id.Value, Is.Not.EqualTo(originalIds[i]));
        }
        var idSet = new HashSet<Guid>(regenerated.Select(r => r.Id.Value));
        Assert.That(idSet.Count, Is.EqualTo(3));
    }

    // A script finds another object by the Id in its text, so the copy's script reads the copy's object.
    [Test]
    public void Regenerate_GivesAnIdInAScriptTheIdOfTheCopiedObject()
    {
        var element = new Element { Length = { Value = MediaTime.FromSeconds(1) } };
        var source = new RectShape();
        var follower = new RectShape();
        follower.Width.Expression = new StringExpression<float>($"GetProperty<float>(\"{source.Id.Value}.Width\") * 2");
        element.AddObject(source);
        element.AddObject(follower);

        ObjectRegenerator.Regenerate(element, out Element copy);

        Guid copiedSource = copy.Objects[0].Id.Value;
        string copiedScript = ((RectShape)copy.Objects[1]).Width.Expression!.ExpressionString;
        Assert.Multiple(() =>
        {
            Assert.That(copiedSource, Is.Not.EqualTo(source.Id.Value));
            Assert.That(copiedScript, Is.EqualTo($"GetProperty<float>(\"{copiedSource}.Width\") * 2"));
        });
    }

    [Test]
    public void Regenerate_KeepsTheIdOfAReferenceToAnObjectOutsideTheCopy()
    {
        var outside = new RectShape();
        var element = new Element { Length = { Value = MediaTime.FromSeconds(1) } };
        element.AddObject(
            new DrawablePresenter { Target = { Expression = new ReferenceExpression<Drawable?>(outside.Id.Value) } }
        );

        ObjectRegenerator.Regenerate(element, out Element copy);

        var copied = (DrawablePresenter)copy.Objects[0];
        Assert.That(((IReferenceExpression)copied.Target.Expression!).ObjectId, Is.EqualTo(outside.Id.Value));
    }

    // One walk of the built copy runs the hook of every object in it, nested ones included, and of none in the original.
    [Test]
    public void Regenerate_RunsTheCopyHookOfEachObjectOfTheCopy()
    {
        var outer = new CopyRenewalProbe();
        var inner = new CopyRenewalProbe();
        outer.Inner.Value = inner;
        var element = new Element { Length = { Value = MediaTime.FromSeconds(1) } };
        element.AddObject(outer);

        ObjectRegenerator.Regenerate(element, out Element copy);

        var copiedOuter = (CopyRenewalProbe)copy.Objects[0];
        Assert.Multiple(() =>
        {
            Assert.That(copiedOuter.Renewals, Is.EqualTo(1));
            Assert.That(copiedOuter.Inner.Value!.Renewals, Is.EqualTo(1));
            Assert.That(outer.Renewals + inner.Renewals, Is.Zero);
        });
    }

    // Duplicating and pasting several clips at once
    [Test]
    public void Regenerate_Array_RunsTheCopyHookOfEveryCopy()
    {
        Element first = CreateElementWithProbe();
        Element second = CreateElementWithProbe();

        ObjectRegenerator.Regenerate([first, second], out Element[] copies);

        Assert.Multiple(() =>
        {
            Assert.That(copies.Select(copy => FindProbe(copy).Renewals), Is.EqualTo(new[] { 1, 1 }));
            Assert.That(FindProbe(first).Renewals + FindProbe(second).Renewals, Is.Zero);
        });
    }

    // Pasting a value in the property editor goes through the overload that takes a type
    [Test]
    public void Regenerate_ByType_RunsTheCopyHookOfTheCopy()
    {
        var probe = new CopyRenewalProbe();

        ObjectRegenerator.Regenerate(probe, typeof(CopyRenewalProbe), out ICoreSerializable copy);

        Assert.Multiple(() =>
        {
            Assert.That(((CopyRenewalProbe)copy).Renewals, Is.EqualTo(1));
            Assert.That(probe.Renewals, Is.Zero);
        });
    }

    [Test]
    public void Split_RunsTheCopyHookOfTheBackHalf()
    {
        using var harness = new SceneHistoryHarness("beutl_regenerate_split", duration: MediaTime.FromSeconds(60));
        Element front = harness.AddElement(MediaTime.Zero, MediaTime.FromSeconds(10));
        var probe = new CopyRenewalProbe();
        front.AddObject(probe);
        harness.History.Commit("Setup");
        Element[] childrenBefore = [.. harness.Scene.Children];

        new ElementStructureService(
            harness.History,
            new Beutl.Configuration.EditorConfig(),
            new DecoderRegistry(new())
        ).Split(harness.Scene, [front], MediaTime.FromSeconds(4));

        CopyRenewalProbe back = FindProbe(harness.Scene.Children.Except(childrenBefore).Single());
        Assert.Multiple(() =>
        {
            Assert.That(back.Renewals, Is.EqualTo(1));
            Assert.That(probe.Renewals, Is.Zero);
        });
    }

    // The property editors apply what CreateInstance returns without regenerating it
    [Test]
    public void ElementTemplate_RunsTheCopyHookOfEveryInstance()
    {
        Element element = CreateElementWithProbe();
        (Type baseType, string format) = ObjectTemplateCategoryResolver.Resolve(typeof(Element));
        var template = new ObjectTemplateItem(
            Guid.NewGuid(),
            baseType,
            typeof(Element),
            CoreSerializer.SerializeToJsonObject(element),
            "clip",
            format,
            null
        );

        int[] renewals = Enumerable
            .Range(0, 2)
            .Select(_ => ElementTemplateResolver.CreateDescription(template, MediaTime.Zero, 0).Source)
            .Cast<ElementSource.ElementTemplate>()
            .Select(source => FindProbe(source.Factory()).Renewals)
            .ToArray();

        Assert.That(renewals, Is.EqualTo(new[] { 1, 1 }));
    }

    private static Element CreateElementWithProbe()
    {
        var element = new Element
        {
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(5) },
            Uri = new Uri(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.belm")),
        };
        element.AddObject(new CopyRenewalProbe());
        return element;
    }

    private static CopyRenewalProbe FindProbe(Element element) => element.Objects.OfType<CopyRenewalProbe>().Single();
}

// Counts how often a copy runs its hook.
[SuppressResourceClassGeneration]
public sealed class CopyRenewalProbe : EngineObject, ICopyRenewable
{
    public CopyRenewalProbe()
    {
        ScanProperties<CopyRenewalProbe>();
    }

    public IProperty<CopyRenewalProbe?> Inner { get; } = new ValueOnlyProperty<CopyRenewalProbe?>(null);

    public int Renewals { get; private set; }

    void ICopyRenewable.RenewForCopy() => Renewals++;
}
