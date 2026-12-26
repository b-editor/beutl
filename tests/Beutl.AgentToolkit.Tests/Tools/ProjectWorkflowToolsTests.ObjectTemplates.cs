using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Animation;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics.Transitions;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Tests.Tools;

public sealed partial class ProjectWorkflowToolsTests
{
    [Test]
    public async Task Object_template_saves_a_nested_brush_and_replaces_a_property_as_one_undo_step()
    {
        string profile = TestWorkspace.CreateDirectory();
        using (var library = new ObjectTemplateService(SceneRenderServices.Empty, Path.Combine(profile, "templates")))
        {
            Assert.That(await library.AddFromInstanceAsync(new Element(), "Existing element"), Is.Not.Null);
        }

        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(profile);
        ListTemplatesResponse existing = Success(await Call<ListTemplatesResponse>(server.Client, "list_templates"));
        Assert.That(
            existing.Templates.Single().BaseType,
            Is.EqualTo(IdentityHelper.WriteDiscriminator(typeof(Element)))
        );
        FileEditingSession session = await CreateProjectAsync(server);
        Element element = TestWorkspace.AddElement(session.Scene, MediaTime.Zero, MediaTime.FromSeconds(1));
        var sourceBrush = new SolidColorBrush(Colors.Red);
        var source = new RectShape { Fill = { Value = sourceBrush } };
        var target = new RectShape();
        Brush original = target.Fill.Value!;
        element.AddObject(source);
        element.AddObject(target);
        session.History.Commit("Seed shapes");
        session.History.Clear();

        ReadDocumentResponse read = Success(
            await Call<ReadDocumentResponse>(server.Client, "read_document", ("rootId", source.Id.Value.ToString()))
        );
        string brushId = read.Document!["Fill"]!["Id"]!.GetValue<string>();
        ObjectTemplateSummary saved = Success(
            await Call<ObjectTemplateSummary>(
                server.Client,
                "save_object_template",
                ("objectId", brushId),
                ("name", "Red fill")
            )
        );

        Assert.Multiple(() =>
        {
            Assert.That(saved.Name, Is.EqualTo("Red fill"));
            Assert.That(saved.BaseType, Is.EqualTo(IdentityHelper.WriteDiscriminator(typeof(Brush))));
            Assert.That(saved.Type, Is.EqualTo(IdentityHelper.WriteDiscriminator(typeof(SolidColorBrush))));
            Assert.That(File.Exists(Path.Combine(profile, "templates", "Red fill.json")), Is.True);
            Assert.That(session.History.UndoCount, Is.Zero);
        });
        ListTemplatesResponse all = Success(await Call<ListTemplatesResponse>(server.Client, "list_templates"));
        Assert.That(all.Templates, Is.EquivalentTo(existing.Templates.Append(saved)));
        ListTemplatesResponse brushes = Success(
            await Call<ListTemplatesResponse>(server.Client, "list_templates", ("baseType", "Brush"))
        );
        Assert.That(brushes.Templates, Is.EqualTo(new[] { saved }));
        brushes = Success(
            await Call<ListTemplatesResponse>(server.Client, "list_templates", ("baseType", saved.BaseType))
        );
        Assert.That(brushes.Templates, Is.EqualTo(new[] { saved }));

        ApplyObjectTemplateResponse applied = Success(
            await Call<ApplyObjectTemplateResponse>(
                server.Client,
                "apply_object_template",
                ("templateId", saved.TemplateId),
                ("objectId", target.Id.Value.ToString()),
                ("propertyName", nameof(target.Fill))
            )
        );
        Assert.That(target.Fill.Value, Is.TypeOf<SolidColorBrush>());
        var appliedBrush = (SolidColorBrush)target.Fill.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(appliedBrush.Color.Value, Is.EqualTo(Colors.Red));
            Assert.That(applied.ObjectId, Is.EqualTo(appliedBrush.Id.Value.ToString()));
            Assert.That(applied.ObjectId, Is.Not.EqualTo(brushId));
            Assert.That(source.Fill.Value, Is.SameAs(sourceBrush));
            Assert.That(session.History.UndoCount, Is.EqualTo(1));
            Assert.That(session.IsDirty, Is.True);
        });

        HistoryStateResponse undo = Success(await Call<HistoryStateResponse>(server.Client, "undo"));
        Assert.That(undo.Applied.Single().Name, Is.EqualTo(CommandNames.ApplyTemplate));
        Assert.That(target.Fill.Value, Is.SameAs(original));
        Assert.That(session.History.UndoCount, Is.Zero);
    }

    // A template holds the flick counts that files do, which applying it must not read as the seconds an agent writes.
    [Test]
    public async Task Object_template_keeps_the_exact_flicks_of_its_keyframes_when_applied()
    {
        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(
            TestWorkspace.CreateDirectory()
        );
        FileEditingSession session = await CreateProjectAsync(server);
        Element element = TestWorkspace.AddElement(session.Scene, MediaTime.Zero, MediaTime.FromSeconds(2));
        var slide = new TranslateTransform();
        var animation = new KeyFrameAnimation<float>();
        // Off every tick and frame, so that only flicks read as flicks give these back.
        animation.KeyFrames.Add(
            new KeyFrame<float> { KeyTime = { Value = new MediaTime(987_654_321) }, Value = { Value = 10 } },
            out _
        );
        animation.KeyFrames.Add(
            new KeyFrame<float> { KeyTime = { Value = new MediaTime(1_234_567_891) }, Value = { Value = 20 } },
            out _
        );
        slide.X.SetKeyFrameAnimation(animation);
        var source = new RectShape { Transform = { Value = slide } };
        var target = new RectShape();
        element.AddObject(source);
        element.AddObject(target);
        session.History.Commit("Seed a transform");
        session.History.Clear();
        ObjectTemplateSummary saved = Success(
            await Call<ObjectTemplateSummary>(
                server.Client,
                "save_object_template",
                ("objectId", slide.Id.Value.ToString()),
                ("name", "Slide")
            )
        );

        Success(
            await Call<ApplyObjectTemplateResponse>(
                server.Client,
                "apply_object_template",
                ("templateId", saved.TemplateId),
                ("objectId", target.Id.Value.ToString()),
                ("propertyName", nameof(target.Transform))
            )
        );

        var applied = (TranslateTransform)target.Transform.Value!;
        Assert.That(
            applied.X.GetKeyFrameAnimation()!.KeyFrames.Select(keyFrame => keyFrame.KeyTime.Value.Flicks),
            Is.EqualTo(new long[] { 987_654_321, 1_234_567_891 })
        );
    }

    [Test]
    public async Task Object_template_inserts_an_effect_group_with_fresh_ids_at_the_requested_index()
    {
        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(
            TestWorkspace.CreateDirectory()
        );
        FileEditingSession session = await CreateProjectAsync(server);
        Element element = TestWorkspace.AddElement(session.Scene, MediaTime.Zero, MediaTime.FromSeconds(1));
        var source = new RectShape();
        var target = new RectShape();
        var sourceGroup = (FilterEffectGroup)source.FilterEffect.Value!;
        var targetGroup = (FilterEffectGroup)target.FilterEffect.Value!;
        var blur = new Blur { Sigma = { Value = new Size(7, 11) } };
        sourceGroup.Children.Add(blur);
        var before = new Blur();
        var after = new Blur();
        targetGroup.Children.Add(before);
        targetGroup.Children.Add(after);
        element.AddObject(source);
        element.AddObject(target);
        session.History.Commit("Seed effects");
        session.History.Clear();
        ObjectTemplateSummary saved = Success(
            await Call<ObjectTemplateSummary>(
                server.Client,
                "save_object_template",
                ("objectId", sourceGroup.Id.Value.ToString()),
                ("name", "Effect group")
            )
        );

        ToolResult<ApplyObjectTemplateResponse> outOfRange = await Call<ApplyObjectTemplateResponse>(
            server.Client,
            "apply_object_template",
            ("templateId", saved.TemplateId),
            ("objectId", targetGroup.Id.Value.ToString()),
            ("propertyName", nameof(targetGroup.Children)),
            ("index", 3)
        );
        Assert.That(outOfRange.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
        Assert.That(outOfRange.Error?.Target, Is.EqualTo("index"));
        Assert.That(targetGroup.Children, Is.EqualTo(new FilterEffect[] { before, after }));
        Assert.That(session.History.UndoCount, Is.Zero);

        ApplyObjectTemplateResponse applied = Success(
            await Call<ApplyObjectTemplateResponse>(
                server.Client,
                "apply_object_template",
                ("templateId", saved.TemplateId),
                ("objectId", targetGroup.Id.Value.ToString()),
                ("propertyName", nameof(targetGroup.Children)),
                ("index", 1)
            )
        );
        Assert.That(targetGroup.Children, Has.Count.EqualTo(3));
        var inserted = (FilterEffectGroup)targetGroup.Children[1];
        var insertedBlur = (Blur)inserted.Children.Single();
        Assert.Multiple(() =>
        {
            Assert.That(targetGroup.Children[0], Is.SameAs(before));
            Assert.That(targetGroup.Children[2], Is.SameAs(after));
            Assert.That(inserted.Id.Value, Is.Not.EqualTo(sourceGroup.Id.Value));
            Assert.That(applied.ObjectId, Is.EqualTo(inserted.Id.Value.ToString()));
            Assert.That(insertedBlur.Id.Value, Is.Not.EqualTo(blur.Id.Value));
            Assert.That(insertedBlur.Sigma.Value, Is.EqualTo(blur.Sigma.Value));
            Assert.That(session.History.UndoCount, Is.EqualTo(1));
        });

        Success(await Call<HistoryStateResponse>(server.Client, "undo"));
        Assert.That(targetGroup.Children, Is.EqualTo(new FilterEffect[] { before, after }));
        Assert.That(session.History.UndoCount, Is.Zero);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Object_template_inserts_a_drawable_group_with_its_portal(bool hasExistingObject)
    {
        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(
            TestWorkspace.CreateDirectory()
        );
        FileEditingSession session = await CreateProjectAsync(server);
        Element source = TestWorkspace.AddElement(
            session.Scene,
            MediaTime.Zero,
            MediaTime.FromSeconds(1),
            "source.belm"
        );
        Element target = TestWorkspace.AddElement(
            session.Scene,
            MediaTime.FromSeconds(1),
            MediaTime.FromSeconds(1),
            "target.belm"
        );
        var group = new DrawableGroup();
        var child = new RectShape { Name = { Value = "Group child" } };
        group.Children.Add(child);
        source.AddObject(group);
        var sourcePortal = (PortalObject)source.Objects[0];
        RectShape[] existing = hasExistingObject ? [new RectShape()] : [];
        foreach (RectShape shape in existing)
            target.AddObject(shape);
        session.History.Commit("Seed group template");
        session.History.Clear();
        ObjectTemplateSummary saved = Success(
            await Call<ObjectTemplateSummary>(
                server.Client,
                "save_object_template",
                ("objectId", group.Id.Value.ToString()),
                ("name", "Drawable group")
            )
        );

        int index = existing.Length;
        ApplyObjectTemplateResponse applied = Success(
            await Call<ApplyObjectTemplateResponse>(
                server.Client,
                "apply_object_template",
                ("templateId", saved.TemplateId),
                ("objectId", target.Id.Value.ToString()),
                ("propertyName", nameof(target.Objects)),
                ("index", index)
            )
        );

        Assert.That(target.Objects, Has.Count.EqualTo(index + 2));
        var portal = (PortalObject)target.Objects[index];
        var inserted = (DrawableGroup)target.Objects[index + 1];
        Drawable insertedChild = inserted.Children.Single();
        Assert.Multiple(() =>
        {
            Assert.That(target.Objects.Take(index), Is.EqualTo(existing));
            Assert.That(portal.Id.Value, Is.Not.EqualTo(sourcePortal.Id.Value));
            Assert.That(portal.Count.Value, Is.EqualTo(sourcePortal.Count.Value));
            Assert.That(portal.Clear.Value, Is.EqualTo(sourcePortal.Clear.Value));
            Assert.That(inserted.Id.Value, Is.Not.EqualTo(group.Id.Value));
            Assert.That(applied.ObjectId, Is.EqualTo(inserted.Id.Value.ToString()));
            Assert.That(insertedChild.Id.Value, Is.Not.EqualTo(child.Id.Value));
            Assert.That(insertedChild.Name.Value, Is.EqualTo(child.Name.Value));
            Assert.That(session.History.UndoCount, Is.EqualTo(1));
        });

        HistoryStateResponse undo = Success(await Call<HistoryStateResponse>(server.Client, "undo"));
        Assert.That(undo.Applied.Single().Name, Is.EqualTo(CommandNames.ApplyTemplate));
        Assert.That(target.Objects, Is.EqualTo(existing));
        Assert.That(session.History.UndoCount, Is.Zero);
    }

    [TestCase(nameof(Element.EnterTransition))]
    [TestCase(nameof(Element.ExitTransition))]
    public async Task Object_template_applies_to_an_unset_clip_transition_in_one_undo_step(string propertyName)
    {
        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(
            TestWorkspace.CreateDirectory()
        );
        FileEditingSession session = await CreateProjectAsync(server);
        Element source = TestWorkspace.AddElement(
            session.Scene,
            MediaTime.Zero,
            MediaTime.FromSeconds(1),
            "source.belm"
        );
        Element target = TestWorkspace.AddElement(
            session.Scene,
            MediaTime.FromSeconds(2),
            MediaTime.FromSeconds(1),
            "target.belm"
        );
        var transition = new CrossDissolveTransition { Duration = { Value = MediaTime.FromSeconds(0.4) } };
        source.AddObject(new RectShape());
        source.EnterTransition.Value = transition;
        target.AddObject(new RectShape());
        session.History.Commit("Seed clips");
        session.History.Clear();

        ReadDocumentResponse read = Success(
            await Call<ReadDocumentResponse>(server.Client, "read_document", ("rootId", target.Id.Value.ToString()))
        );
        Assert.That(read.Document!.ContainsKey(propertyName), Is.False);
        ObjectTemplateSummary saved = Success(
            await Call<ObjectTemplateSummary>(
                server.Client,
                "save_object_template",
                ("objectId", transition.Id.Value.ToString()),
                ("name", "Cross dissolve")
            )
        );
        ToolResult<ApplyObjectTemplateResponse> unknown = await Call<ApplyObjectTemplateResponse>(
            server.Client,
            "apply_object_template",
            ("templateId", saved.TemplateId),
            ("objectId", target.Id.Value.ToString()),
            ("propertyName", "UnknownTransition")
        );
        Assert.That(unknown.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
        Assert.That(unknown.Error?.Target, Is.EqualTo("propertyName"));
        Assert.That(session.History.UndoCount, Is.Zero);

        ApplyObjectTemplateResponse applied = Success(
            await Call<ApplyObjectTemplateResponse>(
                server.Client,
                "apply_object_template",
                ("templateId", saved.TemplateId),
                ("objectId", target.Id.Value.ToString()),
                ("propertyName", propertyName)
            )
        );
        IProperty<ClipTransition?> property =
            propertyName == nameof(Element.EnterTransition) ? target.EnterTransition : target.ExitTransition;
        Assert.That(property.Value, Is.TypeOf<CrossDissolveTransition>());
        ClipTransition inserted = property.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(applied.ObjectId, Is.EqualTo(inserted.Id.Value.ToString()));
            Assert.That(inserted.Id.Value, Is.Not.EqualTo(transition.Id.Value));
            Assert.That(inserted.Duration.Value, Is.EqualTo(transition.Duration.Value));
            Assert.That(session.History.UndoCount, Is.EqualTo(1));
        });

        HistoryStateResponse undo = Success(await Call<HistoryStateResponse>(server.Client, "undo"));
        Assert.That(undo.Applied.Single().Name, Is.EqualTo(CommandNames.ApplyTemplate));
        Assert.That(property.Value, Is.Null);
        Assert.That(session.History.UndoCount, Is.Zero);
    }

    [Test]
    public async Task Object_template_rejects_an_incompatible_property_type()
    {
        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(
            TestWorkspace.CreateDirectory()
        );
        FileEditingSession session = await CreateProjectAsync(server);
        Element element = TestWorkspace.AddElement(session.Scene, MediaTime.Zero, MediaTime.FromSeconds(1));
        var shape = new RectShape { FilterEffect = { Value = new Blur() } };
        Brush original = shape.Fill.Value!;
        element.AddObject(shape);
        session.History.Commit("Seed shape");
        session.History.Clear();
        ObjectTemplateSummary saved = Success(
            await Call<ObjectTemplateSummary>(
                server.Client,
                "save_object_template",
                ("objectId", shape.FilterEffect.Value!.Id.Value.ToString()),
                ("name", "Blur")
            )
        );

        ToolResult<ApplyObjectTemplateResponse> result = await Call<ApplyObjectTemplateResponse>(
            server.Client,
            "apply_object_template",
            ("templateId", saved.TemplateId),
            ("objectId", shape.Id.Value.ToString()),
            ("propertyName", nameof(shape.Fill))
        );
        Assert.Multiple(() =>
        {
            Assert.That(result.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(
                result.Error?.Message,
                Does.Contain(nameof(Blur)).And.Contain(nameof(Brush)).And.Contain(nameof(shape.Fill))
            );
            Assert.That(shape.Fill.Value, Is.SameAs(original));
            Assert.That(session.History.UndoCount, Is.Zero);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Object_template_respects_element_and_layer_locks(bool layerLocked)
    {
        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(
            TestWorkspace.CreateDirectory()
        );
        FileEditingSession session = await CreateProjectAsync(server);
        Element element = TestWorkspace.AddElement(session.Scene, MediaTime.Zero, MediaTime.FromSeconds(1));
        var source = new RectShape { Fill = { Value = new SolidColorBrush(Colors.Red) } };
        var target = new RectShape();
        Brush original = target.Fill.Value!;
        element.AddObject(source);
        element.AddObject(target);
        if (layerLocked)
            session.Scene.Layers.Add(
                new TimelineLayer { ZIndex = { Value = element.ZIndex.Value }, IsLocked = { Value = true } }
            );
        else
            element.IsLocked.Value = true;
        session.History.Commit("Seed locked shape");
        session.History.Clear();
        ObjectTemplateSummary saved = Success(
            await Call<ObjectTemplateSummary>(
                server.Client,
                "save_object_template",
                ("objectId", source.Fill.Value!.Id.Value.ToString()),
                ("name", "Red fill")
            )
        );

        ToolResult<ApplyObjectTemplateResponse> result = await Call<ApplyObjectTemplateResponse>(
            server.Client,
            "apply_object_template",
            ("templateId", saved.TemplateId),
            ("objectId", target.Id.Value.ToString()),
            ("propertyName", nameof(target.Fill))
        );
        Assert.Multiple(() =>
        {
            Assert.That(result.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(result.Error?.Message, Does.Contain("locked"));
            Assert.That(target.Fill.Value, Is.SameAs(original));
            Assert.That(session.History.UndoCount, Is.Zero);
        });
    }
}
