using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Animation;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Tests.Reconciliation;

public sealed class DuplicateObjectTests
{
    [Test]
    public void Duplicate_object_puts_a_copy_with_fresh_ids_into_an_element_over_the_original()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = TestWorkspace.AddElement(scene, MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        var blur = new Blur();
        var group = new FilterEffectGroup { Children = { blur } };
        var rect = new RectShape
        {
            Name = { Value = "Original rect" },
            Width = { Value = 200 },
            Height = { Value = 100 },
            FilterEffect = { Value = group }
        };
        element.AddObject(rect);
        Guid originalRectId = rect.Id.Value;
        Guid originalGroupId = group.Id.Value;
        Guid originalBlurId = blur.Id.Value;

        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();

        ToolResult<DuplicateObjectResponse> result = tools.DuplicateObject(originalRectId.ToString());

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Element added = scene.Children.Single(item => item != element);
        var copy = (RectShape)added.Objects.Single();
        var copyGroup = (FilterEffectGroup)copy.FilterEffect.Value!;

        Assert.Multiple(() =>
        {
            Assert.That(result.Value!.Valid, Is.True);
            Assert.That(element.Objects, Is.EqualTo(new[] { rect }));
            Assert.That((added.Range, added.ZIndex.Value), Is.EqualTo((element.Range, element.ZIndex.Value + 1)));
            Assert.That(added.Uri, Is.Not.Null.And.Not.EqualTo(element.Uri));
            Assert.That(copy.Id.Value, Is.Not.EqualTo(originalRectId));
            Assert.That(result.Value.ObjectId, Is.EqualTo(copy.Id.Value.ToString()));
            Assert.That(result.Value.ElementId, Is.EqualTo(added.Id.Value.ToString()));
            Assert.That(copyGroup.Id.Value, Is.Not.EqualTo(originalGroupId));
            Assert.That(copyGroup.Children, Has.Count.EqualTo(1));
            Assert.That(copyGroup.Children[0], Is.InstanceOf<Blur>());
            Assert.That(copyGroup.Children[0].Id.Value, Is.Not.EqualTo(originalBlurId));
            Assert.That(result.Value.CreatedIds.Select(item => item.Id),
                Is.SupersetOf(new CoreObject[] { added, copyGroup, copyGroup.Children[0] }.Select(item => item.Id.Value.ToString())));
            Assert.That(result.Value.CreatedIds.Single(item => item.Id == result.Value.ObjectId).Path,
                Is.EqualTo($"$/Elements[Id={added.Id.Value}]/Objects[Id={copy.Id.Value}]"));
        });
    }

    [Test]
    public void Duplicate_object_is_undoable()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = TestWorkspace.AddElement(scene, MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        var rect = new RectShape { Name = { Value = "Original rect" }, Width = { Value = 120 } };
        element.AddObject(rect);

        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();

        ToolResult<DuplicateObjectResponse> result = tools.DuplicateObject(rect.Id.Value.ToString());
        int afterDuplicate = scene.Children.Count;

        bool undone = session.History.Undo();

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(afterDuplicate, Is.EqualTo(2));
            Assert.That(undone, Is.True);
            Assert.That(scene.Children, Is.EqualTo(new[] { element }));
            Assert.That(element.Objects, Is.EqualTo(new[] { rect }));
        });
    }

    [Test]
    public void Duplicate_object_keeps_what_is_over_the_original_over_the_copy_and_the_copy_in_the_group()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element group = AddRow(0, new DrawableGroup()), plate = AddRow(1, new RectShape()), title = AddRow(2, new TextBlock()),
            outside = AddRow(3, new RectShape());
        group.Objects.OfType<PortalObject>().Single().Count.Value = 2;
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();

        Element overPlate = Duplicate(plate);
        Assert.That(new[] { group, plate, overPlate, title, outside }.Select(item => item.ZIndex.Value), Is.EqualTo(new[] { 0, 1, 2, 3, 4 }));
        Element overTitle = Duplicate(title);
        Assert.That(new[] { title, overTitle, outside }.Select(item => item.ZIndex.Value), Is.EqualTo(new[] { 3, 4, 5 }));
        Assert.That(GroupElement.Of(group)!.Value.GetMembers(scene), Is.EquivalentTo(new[] { plate, overPlate, title, overTitle }));

        Element Duplicate(Element element)
        {
            ToolResult<DuplicateObjectResponse> result = tools.DuplicateObject(element.Objects.Single().Id.Value.ToString());
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            return scene.Children.Single(item => item.Id.Value.ToString() == result.Value!.ElementId);
        }

        Element AddRow(int row, EngineObject obj)
        {
            Element element = TestWorkspace.AddElement(scene, MediaTime.Zero, MediaTime.FromSeconds(2), $"{row}.belm");
            element.ZIndex.Value = row;
            element.AddObject(obj);
            return element;
        }
    }

    [Test]
    public void Duplicate_object_puts_the_copy_of_a_group_behind_the_rows_of_the_group()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element group = TestWorkspace.AddElement(scene, MediaTime.Zero, MediaTime.FromSeconds(2), "group.belm");
        group.AddObject(new DrawableGroup());
        group.Objects.OfType<PortalObject>().Single().Count.Value = 1;
        Element member = TestWorkspace.AddElement(scene, MediaTime.Zero, MediaTime.FromSeconds(2));
        member.ZIndex.Value = 1;
        member.AddObject(new RectShape());
        using var session = new AgentToolkitTestSession(scene);

        ToolResult<DuplicateObjectResponse> result = session.CreateEditTools()
            .DuplicateObject(group.Objects.OfType<DrawableGroup>().Single().Id.Value.ToString());

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Element copy = scene.Children.Single(item => item != group && item != member);
        Assert.Multiple(() =>
        {
            Assert.That(copy.ZIndex.Value, Is.EqualTo(2));
            Assert.That(copy.Objects.Select(obj => obj.GetType()), Is.EqualTo(new[] { typeof(PortalObject), typeof(DrawableGroup) }));
            Assert.That(GroupElement.Of(group)!.Value.GetMembers(scene), Is.EqualTo(new[] { member }));
        });
    }

    [Test]
    public void Duplicate_object_says_how_to_copy_an_object_inside_a_group()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = TestWorkspace.AddElement(scene, MediaTime.Zero, MediaTime.FromSeconds(2));
        var child = new RectShape();
        element.AddObject(new DrawableGroup { Children = { child } });
        using var session = new AgentToolkitTestSession(scene);

        ToolResult<DuplicateObjectResponse> result = session.CreateEditTools().DuplicateObject(child.Id.Value.ToString());

        Assert.That(result.Error?.Hint, Does.Contain("wrapInGroup=true"));
        Assert.That(scene.Children, Is.EqualTo(new[] { element }));
    }

    [Test]
    public void Duplicate_object_keeps_its_markers_and_a_reference_to_another_object_of_the_element()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = TestWorkspace.AddElement(scene, MediaTime.Zero, MediaTime.FromSeconds(2));
        var leader = new RectShape();
        var follower = new RectShape();
        element.AddObject(leader);
        element.AddObject(follower);
        follower.Width.Expression = Expression.CreateReference<float>(leader.Id.Value, nameof(RectShape.Width));
        foreach (RectShape shape in new[] { leader, follower })
        {
            var marker = new ElementMarker();
            marker.SetTarget(shape.Height);
            element.Markers.Add(marker);
        }

        using var session = new AgentToolkitTestSession(scene);

        ToolResult<DuplicateObjectResponse> result = session.CreateEditTools().DuplicateObject(follower.Id.Value.ToString());

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        var copy = (RectShape)FindCopy(scene, result.Value!);
        Assert.That(copy.Width.Expression!.ExpressionString, Is.EqualTo(follower.Width.Expression!.ExpressionString));
        Assert.That(copy.FindRequiredHierarchicalParent<Element>().Markers.Single().ObjectId.Value, Is.EqualTo(copy.Id.Value));
    }

    [TestCase(MatteSourceKind.Above)]
    [TestCase(MatteSourceKind.Below)]
    [TestCase(MatteSourceKind.Layer)]
    public void Duplicate_object_keeps_the_matte_of_the_original_on_both(MatteSourceKind kind)
    {
        Scene scene = TestWorkspace.CreateScene();
        Element matte = TestWorkspace.AddElement(scene, MediaTime.Zero, MediaTime.FromSeconds(2), "matte.belm");
        matte.AddObject(new TextBlock());
        Element element = TestWorkspace.AddElement(scene, MediaTime.Zero, MediaTime.FromSeconds(2));
        element.AddObject(new RectShape());
        (kind == MatteSourceKind.Above ? element : matte).ZIndex.Value = 1;
        element.MatteMode.Value = MatteMode.Alpha;
        element.MatteSourceKind.Value = kind;
        // The copy takes this row, and the matte goes to the next one.
        if (kind == MatteSourceKind.Layer) element.MatteSourceZIndex.Value = matte.ZIndex.Value;
        using var session = new AgentToolkitTestSession(scene);

        ToolResult<DuplicateObjectResponse> result = session.CreateEditTools().DuplicateObject(element.Objects.Single().Id.Value.ToString());

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Element copy = scene.Children.Single(item => item != element && item != matte);
        Assert.That(new[] { element, copy }.Select(item => item.GetMatteSourceZIndex(scene, MediaTime.Zero)), Is.All.EqualTo(matte.ZIndex.Value));
    }

    [TestCase(MatteSourceKind.Above, true)]
    [TestCase(MatteSourceKind.Below, false)]
    [TestCase(MatteSourceKind.Above, false)]
    public void Duplicate_object_keeps_a_matte_source_that_starts_later(MatteSourceKind kind, bool onOriginal)
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = AddMatteRow(scene, 2, 0, 1);
        Element consumer = onOriginal ? element : AddMatteRow(scene, kind == MatteSourceKind.Above ? 4 : 1, 0, 4);
        // The original is nearer than the source, so for another element the source counts only after it.
        Element source = AddMatteRow(scene, kind == MatteSourceKind.Above ? 0 : 6, onOriginal ? 0.25 : 1, onOriginal ? 0.75 : 3);
        consumer.MatteMode.Value = MatteMode.Alpha;
        consumer.MatteSourceKind.Value = kind;
        Element[] before = [.. scene.Children];
        using var session = new AgentToolkitTestSession(scene);

        ToolResult<DuplicateObjectResponse> result = session.CreateEditTools().DuplicateObject(element.Objects.Single().Id.Value.ToString());

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Element kept = onOriginal ? scene.Children.Except(before).Single() : consumer;
        Assert.That(kept.GetMatteSourceZIndex(scene, source.Start.Value), Is.EqualTo(source.ZIndex.Value));
    }

    [Test]
    public void Duplicate_object_keeps_the_matte_source_that_covers_most_of_the_time()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = AddMatteRow(scene, 4, 0, 4);
        AddMatteRow(scene, 2, 0, 1);
        Element longer = AddMatteRow(scene, 0, 1, 3);
        element.MatteMode.Value = MatteMode.Alpha;
        element.MatteSourceKind.Value = MatteSourceKind.Above;
        Element[] before = [.. scene.Children];
        using var session = new AgentToolkitTestSession(scene);

        ToolResult<DuplicateObjectResponse> result = session.CreateEditTools().DuplicateObject(element.Objects.Single().Id.Value.ToString());

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Element copy = scene.Children.Except(before).Single();
        Assert.That(copy.GetMatteSourceZIndex(scene, MediaTime.FromSeconds(2)), Is.EqualTo(longer.ZIndex.Value));
    }

    private static Element AddMatteRow(Scene scene, int row, double start, double length)
    {
        Element element = TestWorkspace.AddElement(
            scene, MediaTime.FromSeconds(start), MediaTime.FromSeconds(length), $"{Guid.NewGuid():N}.belm");
        element.ZIndex.Value = row;
        element.AddObject(new RectShape());
        return element;
    }

    [Test]
    public void Duplicate_object_wrap_in_group_rejects_a_direct_flow_operator()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = TestWorkspace.AddElement(scene, MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        var group = new DrawableGroup { Name = { Value = "Direct group" } };
        group.Children.Add(new RectShape { Name = { Value = "inner" } });
        element.AddObject(group);
        int objectCountBefore = element.Objects.Count;

        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();

        ToolResult<DuplicateObjectResponse> result = tools.DuplicateObject(group.Id.Value.ToString(), wrapInGroup: true);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(result.Error.Message, Does.Contain("flow operator"));
            // The rejected wrap must not have added a second group or orphaned the existing portal.
            Assert.That(element.Objects, Has.Count.EqualTo(objectCountBefore));
            Assert.That(element.Objects.OfType<DrawableGroup>().Single(), Is.SameAs(group));
        });
    }

    [Test]
    public void Duplicate_object_wrap_in_group_moves_original_and_copy_into_drawable_group()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = TestWorkspace.AddElement(scene, MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        var rect = new RectShape { Name = { Value = "Original rect" }, Width = { Value = 120 } };
        element.AddObject(rect);
        Guid originalId = rect.Id.Value;

        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();

        ToolResult<DuplicateObjectResponse> result = tools.DuplicateObject(rect.Id.Value.ToString(), wrapInGroup: true);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        var group = element.Objects.OfType<DrawableGroup>().Single();
        var copy = group.Children.Single(item => item.Id.Value.ToString() == result.Value!.ObjectId);

        Assert.Multiple(() =>
        {
            Assert.That(result.Value!.Valid, Is.True);
            Assert.That(result.Value.ElementId, Is.EqualTo(element.Id.Value.ToString()));
            Assert.That(result.Value.GroupId, Is.EqualTo(group.Id.Value.ToString()));
            Assert.That(element.Objects.OfType<PortalObject>(), Has.Exactly(1).Items);
            Assert.That(element.Objects.OfType<DrawableGroup>(), Has.Exactly(1).Items);
            Assert.That(element.Objects.OfType<RectShape>(), Is.Empty);
            Assert.That(group.Children, Has.Count.EqualTo(2));
            Assert.That(group.Children[0], Is.SameAs(rect));
            Assert.That(group.Children[0].Id.Value, Is.EqualTo(originalId));
            Assert.That(copy, Is.InstanceOf<RectShape>());
            Assert.That(copy.Id.Value, Is.Not.EqualTo(originalId));
            Assert.That(group.Children.Select(item => item.Id.Value), Is.Unique);
            Assert.That(result.Value.ObjectId, Is.EqualTo(copy.Id.Value.ToString()));
            Assert.That(result.Value.CreatedIds.Select(item => item.Id), Does.Contain(copy.Id.Value.ToString()));
            Assert.That(result.Value.CreatedIds.Select(item => item.Id), Does.Contain(group.Id.Value.ToString()));
        });
    }

    [Test]
    public void Duplicate_object_wrap_in_group_appends_copy_to_existing_group_child()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = TestWorkspace.AddElement(scene, MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        var rect = new RectShape { Name = { Value = "Original rect" }, Width = { Value = 120 } };
        var group = new DrawableGroup { Name = { Value = "Existing group" } };
        group.Children.Add(rect);
        element.AddObject(group);
        Guid originalId = rect.Id.Value;
        Guid originalGroupId = group.Id.Value;

        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();

        ToolResult<DuplicateObjectResponse> result = tools.DuplicateObject(rect.Id.Value.ToString(), wrapInGroup: true);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        var copy = group.Children.Single(item => item.Id.Value.ToString() == result.Value!.ObjectId);

        Assert.Multiple(() =>
        {
            Assert.That(result.Value!.Valid, Is.True);
            Assert.That(result.Value.GroupId, Is.EqualTo(originalGroupId.ToString()));
            Assert.That(element.Objects.OfType<DrawableGroup>(), Has.Exactly(1).Items);
            Assert.That(group.Children, Has.Count.EqualTo(2));
            Assert.That(group.Children[0], Is.SameAs(rect));
            Assert.That(group.Children[0].Id.Value, Is.EqualTo(originalId));
            Assert.That(copy.Id.Value, Is.Not.EqualTo(originalId));
            Assert.That(group.Children.Select(item => item.Id.Value), Is.Unique);
            Assert.That(result.Value.CreatedIds.Select(item => item.Id), Does.Contain(copy.Id.Value.ToString()));
            Assert.That(result.Value.CreatedIds.Select(item => item.Id), Does.Not.Contain(group.Id.Value.ToString()));
        });
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    public void Duplicate_object_wrap_in_group_reports_the_full_path_of_a_nested_copy(int ancestors)
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = TestWorkspace.AddElement(scene, MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        var rect = new RectShape();
        var parent = new DrawableGroup();
        parent.Children.Add(rect);
        DrawableGroup root = parent;
        string expected = $"Children[Id={parent.Id.Value}]";
        for (int i = 0; i < ancestors; i++)
        {
            var ancestor = new DrawableGroup();
            ancestor.Children.Add(root);
            root = ancestor;
            expected = $"Children[Id={root.Id.Value}]/{expected}";
        }

        element.AddObject(root);
        expected = $"$/Elements[Id={element.Id.Value}]/Objects{expected["Children".Length..]}";

        using var session = new AgentToolkitTestSession(scene);
        ToolResult<DuplicateObjectResponse> result =
            session.CreateEditTools().DuplicateObject(rect.Id.Value.ToString(), wrapInGroup: true);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(result.Value!.CreatedIds.Select(item => item.Path),
            Is.EqualTo(new[] { $"{expected}/Children[Id={result.Value.ObjectId}]" }));
    }

    [Test]
    public void Duplicate_object_wrap_in_group_is_undoable()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = TestWorkspace.AddElement(scene, MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        var rect = new RectShape { Name = { Value = "Original rect" }, Width = { Value = 120 } };
        element.AddObject(rect);
        Guid originalId = rect.Id.Value;

        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();

        ToolResult<DuplicateObjectResponse> result = tools.DuplicateObject(rect.Id.Value.ToString(), wrapInGroup: true);
        int objectCountAfterDuplicate = element.Objects.Count;

        bool undone = session.History.Undo();

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(objectCountAfterDuplicate, Is.EqualTo(2));
            Assert.That(undone, Is.True);
            Assert.That(element.Objects, Has.Count.EqualTo(1));
            Assert.That(element.Objects[0], Is.SameAs(rect));
            Assert.That(element.Objects[0].Id.Value, Is.EqualTo(originalId));
            Assert.That(rect.HierarchicalParent, Is.SameAs(element));
        });
    }

    [Test]
    public void Duplicate_object_wrap_in_group_mints_fresh_ids_on_nested_nodes()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = TestWorkspace.AddElement(scene, MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        var blur = new Blur();
        var effect = new FilterEffectGroup { Children = { blur } };
        var rect = new RectShape
        {
            Name = { Value = "Original rect" },
            Width = { Value = 120 },
            FilterEffect = { Value = effect }
        };
        element.AddObject(rect);
        Guid originalEffectId = effect.Id.Value;
        Guid originalBlurId = blur.Id.Value;

        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();

        ToolResult<DuplicateObjectResponse> result = tools.DuplicateObject(rect.Id.Value.ToString(), wrapInGroup: true);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        DrawableGroup wrapper = element.Objects.OfType<DrawableGroup>().Single();
        var copy = (RectShape)wrapper.Children.Single(item => item.Id.Value.ToString() == result.Value!.ObjectId);
        var copyEffect = (FilterEffectGroup)copy.FilterEffect.Value!;

        Assert.Multiple(() =>
        {
            Assert.That(copyEffect.Id.Value, Is.Not.EqualTo(Guid.Empty));
            Assert.That(copyEffect.Id.Value, Is.Not.EqualTo(originalEffectId));
            Assert.That(copyEffect.Children, Has.Count.EqualTo(1));
            Assert.That(copyEffect.Children[0], Is.InstanceOf<Blur>());
            Assert.That(copyEffect.Children[0].Id.Value, Is.Not.EqualTo(Guid.Empty));
            Assert.That(copyEffect.Children[0].Id.Value, Is.Not.EqualTo(originalBlurId));
        });
    }

    [Test]
    public void Duplicate_object_wrap_in_group_keeps_the_media_of_an_element_in_a_subfolder()
    {
        // The element's file sits in a subfolder, so a media path written relative to it would resolve to
        // another file against the scene.
        Scene scene = TestWorkspace.CreateScene();
        string subDir = Directory.CreateDirectory(
            Path.Combine(Path.GetDirectoryName(scene.Uri!.LocalPath)!, "sub")).FullName;
        Element element = TestWorkspace.AddElement(
            scene, MediaTime.FromSeconds(1), MediaTime.FromSeconds(2), Path.Combine("sub", "media.belm"));
        string imagePath = Path.Combine(subDir, "source.png");
        using (var bitmap = new Bitmap(8, 8))
        {
            Assert.That(bitmap.Save(imagePath, EncodedImageFormat.Png), Is.True);
        }

        var imageSource = new ImageSource();
        imageSource.ReadFrom(new Uri(imagePath));
        var image = new SourceImage { Source = { Value = imageSource } };
        element.AddObject(image);

        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();

        ToolResult<DuplicateObjectResponse> result = tools.DuplicateObject(image.Id.Value.ToString(), wrapInGroup: true);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        var copy = (SourceImage)element.Objects.OfType<DrawableGroup>().Single().Children
            .Single(item => item.Id.Value.ToString() == result.Value!.ObjectId);
        Assert.That(copy.Source.Value?.Uri?.LocalPath, Is.EqualTo(imagePath));
    }

    [Test]
    public void Duplicate_object_wrap_in_group_enters_the_session_dispatcher_once()
    {
        // The editor follows each dispatch that commits a transaction, so a second one would navigate twice.
        Scene scene = TestWorkspace.CreateScene();
        Element element = TestWorkspace.AddElement(scene, MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        var rect = new RectShape { Name = { Value = "Original rect" }, Width = { Value = 120 } };
        element.AddObject(rect);

        using var session = new DispatchingTestSession(scene);
        var tools = new EditTools(TestSessions.CreateManager(session));

        ToolResult<DuplicateObjectResponse> result = tools.DuplicateObject(rect.Id.Value.ToString(), wrapInGroup: true);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(session.InvokeCount, Is.EqualTo(1));
            Assert.That(session.History.UndoCount, Is.EqualTo(1));
        });
    }

    [Test]
    public void Duplicate_object_unknown_id_is_stale_handle()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = TestWorkspace.AddElement(scene, MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        element.AddObject(new RectShape { Name = { Value = "Original rect" } });

        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();

        ToolResult<DuplicateObjectResponse> result = tools.DuplicateObject(Guid.NewGuid().ToString());

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.StaleHandle));
        });
    }

    [Test]
    public void Duplicate_object_wrong_element_scope_is_stale_handle()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = TestWorkspace.AddElement(scene, MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        var rect = new RectShape { Name = { Value = "Original rect" } };
        element.AddObject(rect);

        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();

        ToolResult<DuplicateObjectResponse> result =
            tools.DuplicateObject(rect.Id.Value.ToString(), elementId: Guid.NewGuid().ToString());

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.StaleHandle));
        });
    }

    // Each object of the copy renews what it must not share with the original.
    [TestCase(false)]
    [TestCase(true)]
    public void Duplicate_object_renews_the_values_a_copy_must_not_share(bool wrapInGroup)
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = TestWorkspace.AddElement(scene, MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        var probe = new SeededCopyProbe();
        element.AddObject(probe);
        using var session = new AgentToolkitTestSession(scene);

        ToolResult<DuplicateObjectResponse> result =
            session.CreateEditTools().DuplicateObject(probe.Id.Value.ToString(), wrapInGroup: wrapInGroup);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(((SeededCopyProbe)FindCopy(scene, result.Value!)).Seed.Value, Is.Not.EqualTo(probe.Seed.Value));
    }

    // A copy holds a file-backed object itself, or saving it would write over the original's file.
    [TestCase(false)]
    [TestCase(true)]
    public void Duplicate_object_gives_the_copy_its_own_file_backed_objects(bool wrapInGroup)
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = TestWorkspace.AddElement(scene, MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        var file = new Uri(Path.Combine(Path.GetDirectoryName(scene.Uri!.LocalPath)!, "width.json"));
        var rect = new RectShape();
        var animation = new KeyFrameAnimation<float> { Uri = file, KeyFrames = { new KeyFrame<float> { Value = { Value = 50 } } } };
        rect.Width.SetKeyFrameAnimation(animation);
        element.AddObject(rect);
        using var session = new AgentToolkitTestSession(scene);

        ToolResult<DuplicateObjectResponse> result =
            session.CreateEditTools().DuplicateObject(rect.Id.Value.ToString(), wrapInGroup: wrapInGroup);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        KeyFrameAnimation<float> copied = ((RectShape)FindCopy(scene, result.Value!)).Width.GetKeyFrameAnimation()!;
        Assert.Multiple(() =>
        {
            Assert.That(copied.Uri, Is.Null);
            Assert.That(copied.KeyFrames.Single().Value, Is.EqualTo(50));
            Assert.That(rect.Width.GetKeyFrameAnimation()!.Uri, Is.EqualTo(file));
        });
    }

    // The copy a duplicate_object call made, in an element of its own or in the group around the original.
    private static EngineObject FindCopy(Scene scene, DuplicateObjectResponse response)
        => (EngineObject)scene.FindById(Guid.Parse(response.ObjectId))!;
}

// Renews its seed in a copy. A drawable, so that it can be wrapped in a group.
[SuppressResourceClassGeneration]
public sealed class SeededCopyProbe : Drawable, ICopyRenewable
{
    public SeededCopyProbe()
    {
        ScanProperties<SeededCopyProbe>();
    }

    public IProperty<string> Seed { get; } = Property.CreateValue(Guid.NewGuid().ToString("N"));

    // Duplicating draws nothing.
    public override Drawable.Resource ToResource(CompositionContext context) => throw new NotSupportedException();

    void ICopyRenewable.RenewForCopy() => Seed.Value = Guid.NewGuid().ToString("N");
}
