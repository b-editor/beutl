using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Documents;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Engine;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Tests.Reconciliation;

public sealed class KeyFrameShorthandTests
{
    [Test]
    public void Shorthand_tuples_expand_into_a_typed_keyframe_animation()
    {
        (EditTools tools, Scene scene, Element element) = CreateSceneWithRect();

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(
            patch: OpacityPatch(element, new JsonArray(
                new JsonArray(0, 0, "CubicEaseOut"),
                new JsonArray(0.4, 100))),
            schemaVersion: SchemaVersion.Current);

        Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);

        IKeyFrameAnimation animation = RequireOpacityAnimation(scene);
        var keyFrames = ((IKeyFrameAnimation)animation).KeyFrames;

        Assert.Multiple(() =>
        {
            Assert.That(animation.ValueType, Is.EqualTo(typeof(float)));
            Assert.That(keyFrames, Has.Count.EqualTo(2));
            Assert.That(keyFrames[0].KeyTime.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(keyFrames[0].Easing.Value, Is.TypeOf<CubicEaseOut>());
            Assert.That(keyFrames[1].KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(0.4)));
        });
    }

    [Test]
    public void Shorthand_objects_are_accepted_alongside_sibling_animation_properties()
    {
        (EditTools tools, Scene scene, Element element) = CreateSceneWithRect();

        JsonObject patch = OpacityPatch(element, new JsonArray(
            new JsonObject { ["t"] = 0, ["v"] = 0 },
            new JsonObject { ["t"] = "00:00:01", ["v"] = 100, ["easing"] = "BackEaseOut" }));
        patch["Elements"]![0]!["Objects"]![0]!["Animations"]!["Opacity"]!["UseGlobalClock"] = true;

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(patch: patch, schemaVersion: SchemaVersion.Current);

        Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);

        var animation = (IKeyFrameAnimation)RequireOpacityAnimation(scene);

        Assert.Multiple(() =>
        {
            Assert.That(animation.UseGlobalClock.Value, Is.True);
            Assert.That(animation.KeyFrames, Has.Count.EqualTo(2));
            Assert.That(animation.KeyFrames[1].KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(animation.KeyFrames[1].Easing.Value, Is.TypeOf<BackEaseOut>());
        });
    }

    [Test]
    public void Shorthand_expands_on_a_transform_nested_in_a_new_drawable()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);

        ToolResult<ApplyEditResponse> apply = session.CreateEditTools().ApplyEdit(
            patch: InsertElementWith(new JsonObject
            {
                ["$type"] = IdentityHelper.WriteDiscriminator(typeof(RectShape)),
                [nameof(RectShape.Transform)] = TranslateYShorthand()
            }),
            schemaVersion: SchemaVersion.Current);

        Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
        var rect = (RectShape)scene.Children.Single().Objects.Single();
        IKeyFrameAnimation animation = ((TranslateTransform)rect.Transform.Value!).Y.GetKeyFrameAnimation()!;
        Assert.Multiple(() =>
        {
            Assert.That(animation.KeyFrames, Has.Count.EqualTo(2));
            Assert.That(animation.KeyFrames[1].Easing.Value, Is.TypeOf<CubicEaseOut>());
            Assert.That(apply.Value!.AppliedChangeSet!.ToJsonString(), Does.Not.Contain(KeyFrameShorthand.PropertyName));
        });
    }

    [Test]
    public void Shorthand_expands_on_a_new_transform_given_to_an_existing_drawable()
    {
        (EditTools tools, Scene scene, Element element) = CreateSceneWithRect();
        var rect = (RectShape)element.Objects.Single();

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(
            patch: new JsonObject
            {
                ["Elements"] = new JsonArray(new JsonObject
                {
                    [nameof(CoreObject.Id)] = element.Id.Value.ToString(),
                    ["Objects"] = new JsonArray(new JsonObject
                    {
                        [nameof(CoreObject.Id)] = rect.Id.Value.ToString(),
                        [nameof(RectShape.Transform)] = TranslateYShorthand()
                    })
                })
            },
            schemaVersion: SchemaVersion.Current);

        Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
        Assert.That(scene.Children.Single().Objects.Single(), Is.SameAs(rect));
        Assert.That(((TranslateTransform)rect.Transform.Value!).Y.GetKeyFrameAnimation(), Is.Not.Null);
    }

    [Test]
    public void Shorthand_takes_the_value_type_of_a_nested_list_item()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);

        ToolResult<ApplyEditResponse> apply = session.CreateEditTools().ApplyEdit(
            patch: InsertElementWith(new JsonObject
            {
                ["$type"] = IdentityHelper.WriteDiscriminator(typeof(RectShape)),
                [nameof(RectShape.FilterEffect)] = new JsonObject
                {
                    ["$type"] = IdentityHelper.WriteDiscriminator(typeof(FilterEffectGroup)),
                    [nameof(FilterEffectGroup.Children)] = new JsonArray(new JsonObject
                    {
                        ["$type"] = IdentityHelper.WriteDiscriminator(typeof(ColorShift)),
                        ["Animations"] = new JsonObject
                        {
                            [nameof(ColorShift.RedOffset)] = new JsonObject
                            {
                                [KeyFrameShorthand.PropertyName] = new JsonArray(
                                    new JsonArray(0, "30, 0"),
                                    new JsonArray(0.4, "0, 0"))
                            }
                        }
                    })
                }
            }),
            schemaVersion: SchemaVersion.Current);

        Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
        var rect = (RectShape)scene.Children.Single().Objects.Single();
        var shift = (ColorShift)((FilterEffectGroup)rect.FilterEffect.Value!).Children.Single();
        IKeyFrameAnimation animation = shift.RedOffset.GetKeyFrameAnimation()!;
        Assert.Multiple(() =>
        {
            Assert.That(animation.ValueType, Is.EqualTo(typeof(PixelPoint)));
            Assert.That(animation.KeyFrames[0].Value, Is.EqualTo(new PixelPoint(30, 0)));
        });
    }

    [Test]
    public void Shorthand_expands_on_a_nested_object_written_without_a_type()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);

        // Pen is sealed, so its nodes carry no $type and only the property holding it names the type.
        ToolResult<ApplyEditResponse> apply = session.CreateEditTools().ApplyEdit(
            patch: InsertElementWith(new JsonObject
            {
                ["$type"] = IdentityHelper.WriteDiscriminator(typeof(RectShape)),
                [nameof(RectShape.Pen)] = new JsonObject
                {
                    ["Animations"] = new JsonObject
                    {
                        [nameof(Pen.TrimEnd)] = new JsonObject
                        {
                            [KeyFrameShorthand.PropertyName] = new JsonArray(new JsonArray(0, 0), new JsonArray(0.5, 100))
                        }
                    }
                }
            }),
            schemaVersion: SchemaVersion.Current);

        Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
        var rect = (RectShape)scene.Children.Single().Objects.Single();
        Assert.That(rect.Pen.Value!.TrimEnd.GetKeyFrameAnimation()!.KeyFrames, Has.Count.EqualTo(2));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void A_bare_array_of_keyframes_is_shorthand_on_a_shape_and_its_pen(bool penExists)
    {
        (EditTools tools, _, Element element) = CreateSceneWithRect();
        var rect = (RectShape)element.Objects.Single();
        if (penExists) rect.Pen.Value = new Pen();
        static JsonArray Frames() => [new JsonObject { ["t"] = 0, ["v"] = 0 }, new JsonObject { ["t"] = 0.5, ["v"] = 100, ["easing"] = "CubicEaseOut" }];

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(
            patch: new JsonObject
            {
                ["Elements"] = new JsonArray(new JsonObject
                {
                    ["Id"] = element.Id.Value.ToString(),
                    ["Objects"] = new JsonArray(new JsonObject
                    {
                        ["Id"] = rect.Id.Value.ToString(),
                        ["Animations"] = new JsonObject { [nameof(RectShape.Opacity)] = Frames() },
                        [nameof(RectShape.Pen)] = new JsonObject { ["Animations"] = new JsonObject { [nameof(Pen.TrimEnd)] = Frames() } }
                    })
                })
            },
            schemaVersion: SchemaVersion.Current);

        Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
        Assert.That(rect.Opacity.GetKeyFrameAnimation()!.KeyFrames, Has.Count.EqualTo(2));
        Assert.That(rect.Pen.Value!.TrimEnd.GetKeyFrameAnimation()!.KeyFrames, Has.Count.EqualTo(2));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void A_bare_array_on_a_component_track_warns_about_a_late_keyframe(bool typed)
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = TestWorkspace.AddElement(scene, MediaTime.Zero, MediaTime.FromSeconds(2));
        var blur = new Blur();
        element.AddObject(new RectShape { FilterEffect = { Value = blur } });
        IComponentAnimation components = ComponentAnimations.Separate(blur.Sigma);
        using var session = new AgentToolkitTestSession(scene);
        JsonObject desired = session.Documents.Read(scene);
        JsonObject animation = desired["Elements"]![0]!["Objects"]![0]!["FilterEffect"]!["Animations"]!["Sigma"]!.AsObject();
        animation["Animations"] = JsonNode.Parse("""{"Width":[{"t":3,"v":10}]}""");
        if (!typed)
        {
            animation.Remove("$type");
            animation.Remove("Id");
        }

        ToolResult<ApplyEditResponse> apply = session.CreateEditTools().ApplyEdit(desired: desired, quiet: false);

        Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
        Assert.That(components.Components.Single(p => p.Name == "Width").GetKeyFrameAnimation()!.KeyFrames, Has.Count.EqualTo(1));
        Assert.That(apply.Value!.Validation!.Select(outcome => outcome.Message), Has.Some.Contains("local range"));
    }

    [Test]
    public void A_new_pen_that_cannot_be_read_says_why()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);

        ToolResult<ApplyEditResponse> apply = session.CreateEditTools().ApplyEdit(
            patch: InsertElementWith(new JsonObject
            {
                ["$type"] = IdentityHelper.WriteDiscriminator(typeof(RectShape)),
                [nameof(RectShape.Pen)] = new JsonObject { [nameof(Pen.TrimEnd)] = new JsonArray(1) }
            }),
            schemaVersion: SchemaVersion.Current);

        Assert.That(apply.Error?.Message, Does.Contain("Single").And.Not.Contain("Optional"));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Out_of_range_values_on_a_nested_object_written_without_a_type_are_coerced(bool shorthand)
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);
        JsonObject animation = shorthand
            ? new JsonObject
            {
                [KeyFrameShorthand.PropertyName] = new JsonArray(new JsonArray(0, -25), new JsonArray(0.5, 4))
            }
            : new JsonObject
            {
                ["$type"] = IdentityHelper.WriteDiscriminator(typeof(KeyFrameAnimation<float>)),
                [nameof(IKeyFrameAnimation.KeyFrames)] = new JsonArray(
                    CreateLongFormKeyFrame(0, -25),
                    CreateLongFormKeyFrame(0.5, 4))
            };

        ToolResult<ApplyEditResponse> apply = session.CreateEditTools().ApplyEdit(
            patch: InsertElementWith(new JsonObject
            {
                ["$type"] = IdentityHelper.WriteDiscriminator(typeof(RectShape)),
                [nameof(RectShape.Pen)] = new JsonObject
                {
                    ["Animations"] = new JsonObject { [nameof(Pen.Thickness)] = animation }
                }
            }),
            schemaVersion: SchemaVersion.Current);

        Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
        var rect = (RectShape)scene.Children.Single().Objects.Single();
        Assert.Multiple(() =>
        {
            Assert.That(
                rect.Pen.Value!.Thickness.GetKeyFrameAnimation()!.KeyFrames.Select(keyFrame => keyFrame.Value),
                Is.EqualTo(new object[] { 0f, 4f }));
            Assert.That(apply.Value!.Validation!.Count(outcome => outcome.Status == ValidationStatus.Coerced), Is.EqualTo(1));
        });
    }

    [Test]
    public void An_unknown_easing_is_rejected_by_name_with_the_accepted_form()
    {
        (EditTools tools, _, Element element) = CreateSceneWithRect();

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(
            patch: OpacityPatch(element, new JsonArray(new JsonArray(0, 0, "SwooshEaseOut"))),
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(apply.IsSuccess, Is.False);
            Assert.That(apply.Error!.Message, Does.Contain("SwooshEaseOut"));
            Assert.That(apply.Error.Hint, Does.Contain("no assembly prefix"));
        });
    }

    [Test]
    public void A_malformed_entry_is_rejected_with_its_index()
    {
        (EditTools tools, _, Element element) = CreateSceneWithRect();

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(
            patch: OpacityPatch(element, new JsonArray(new JsonArray(0, 0), "nonsense")),
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(apply.IsSuccess, Is.False);
            Assert.That(apply.Error!.Message, Does.Contain("Keyframe 1"));
        });
    }

    [Test]
    public void Keyframes_do_not_inflate_createdIds()
    {
        (EditTools tools, _, Element element) = CreateSceneWithRect();

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(
            patch: OpacityPatch(element, new JsonArray(
                new JsonArray(0, 0),
                new JsonArray(0.5, 50),
                new JsonArray(1.0, 100),
                new JsonArray(1.5, 0))),
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
            // Keyframes and their animation are not usable follow-up handles.
            Assert.That(apply.Value!.CreatedIds.Select(item => item.Path), Has.None.Contains("KeyFrames"));
            Assert.That(apply.Value.CreatedIds.Select(item => item.Path), Has.None.Contains("Animations"));
        });
    }

    [Test]
    public void Shorthand_replaces_an_existing_animation_rather_than_merging_into_it()
    {
        (EditTools tools, Scene scene, Element element) = CreateSceneWithRect();

        tools.ApplyEdit(
            patch: OpacityPatch(element, new JsonArray(new JsonArray(0, 0), new JsonArray(1.0, 100))),
            schemaVersion: SchemaVersion.Current);

        // A merge-patch over the existing animation retains its KeyFrames member next to $kf.
        // The expansion must win, or apply_edit reports success while keeping the old envelope.
        ToolResult<ApplyEditResponse> second = tools.ApplyEdit(
            patch: OpacityPatch(element, new JsonArray(new JsonArray(0, 100), new JsonArray(0.5, 25))),
            schemaVersion: SchemaVersion.Current);

        var animation = (IKeyFrameAnimation)RequireOpacityAnimation(scene);
        IReadOnlyList<ChangeSetEntry> changes = second.Value!.Changes!;
        JsonArray appliedChangeSet = second.Value.AppliedChangeSet!;

        Assert.Multiple(() =>
        {
            Assert.That(second.IsSuccess, Is.True, second.Error?.Message);
            Assert.That(animation.KeyFrames, Has.Count.EqualTo(2));
            Assert.That(animation.KeyFrames[^1].KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(0.5)));
            Assert.That(changes.Select(change => change.Path), Has.Some.Contains("KeyFrames"));
            Assert.That(changes.Select(change => change.Path), Has.None.Contains(KeyFrameShorthand.PropertyName));
            Assert.That(appliedChangeSet.ToJsonString(), Does.Contain("KeyFrames"));
            Assert.That(appliedChangeSet.ToJsonString(), Does.Not.Contain(KeyFrameShorthand.PropertyName));
        });
    }

    [TestCase(1e20)]
    [TestCase(double.NaN)]
    public void An_unrepresentable_time_is_rejected_rather_than_thrown(double seconds)
    {
        (EditTools tools, _, Element element) = CreateSceneWithRect();

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(
            patch: OpacityPatch(element, new JsonArray(new JsonArray(seconds, 0))),
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(apply.IsSuccess, Is.False);
            Assert.That(apply.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(apply.Error.Message, Does.Contain("Keyframe 0"));
        });
    }

    [Test]
    public void Maximum_timespan_string_is_preserved_without_double_rounding()
    {
        (EditTools tools, Scene scene, Element element) = CreateSceneWithRect();

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(
            patch: OpacityPatch(element, new JsonArray(
                new JsonArray(TimeSpan.MaxValue.ToString("c", CultureInfo.InvariantCulture), 100))),
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
            Assert.That(
                ((IKeyFrameAnimation)RequireOpacityAnimation(scene)).KeyFrames.Single().KeyTime.Value,
                Is.EqualTo(MediaTime.MaxValue));
        });
    }

    [Test]
    public void Maximum_numeric_time_is_preserved_without_overflow()
    {
        (EditTools tools, Scene scene, Element element) = CreateSceneWithRect();

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(
            patch: OpacityPatch(element, new JsonArray(
                new JsonArray(TimeSpan.MaxValue.TotalSeconds, 100))),
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
            Assert.That(
                ((IKeyFrameAnimation)RequireOpacityAnimation(scene)).KeyFrames.Single().KeyTime.Value,
                Is.EqualTo(MediaTime.MaxValue));
        });
    }

    [Test]
    public void A_non_string_easing_is_rejected_with_the_keyframe_index()
    {
        (EditTools tools, _, Element element) = CreateSceneWithRect();

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(
            patch: OpacityPatch(element, new JsonArray(new JsonArray(0, 0), new JsonArray(1, 100, 3))),
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(apply.IsSuccess, Is.False);
            Assert.That(apply.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(apply.Error.Message, Does.Contain("Keyframe 1"));
            Assert.That(apply.Error.Hint, Does.Contain("bare type name"));
        });
    }

    [Test]
    public void An_object_without_a_value_is_rejected_with_the_keyframe_index()
    {
        (EditTools tools, _, Element element) = CreateSceneWithRect();

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(
            patch: OpacityPatch(element, new JsonArray(new JsonObject { ["t"] = 1 })),
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(apply.IsSuccess, Is.False);
            Assert.That(apply.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(apply.Error.Message, Does.Contain("Keyframe 0"));
            Assert.That(apply.Error.Message, Does.Contain("no value"));
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Out_of_range_animation_values_are_reported_and_coerced_by_the_owning_property(bool shorthand)
    {
        (EditTools tools, Scene scene, Element element) = CreateSceneWithRect();
        JsonObject animation = shorthand
            ? new JsonObject
            {
                [KeyFrameShorthand.PropertyName] = new JsonArray(
                    new JsonArray(0, -25),
                    new JsonArray(1, 125))
            }
            : new JsonObject
            {
                ["$type"] = IdentityHelper.WriteDiscriminator(typeof(KeyFrameAnimation<float>)),
                [nameof(IKeyFrameAnimation.KeyFrames)] = new JsonArray(
                    CreateLongFormKeyFrame(0, -25),
                    CreateLongFormKeyFrame(1, 125))
            };

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(
            patch: OpacityAnimationPatch(element, animation),
            schemaVersion: SchemaVersion.Current);

        Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
        var keyFrames = ((IKeyFrameAnimation)RequireOpacityAnimation(scene)).KeyFrames;
        ChangeSetEntry animationChange = apply.Value!.Changes!.Single(change =>
            change.Path.EndsWith("/Animations/Opacity", StringComparison.Ordinal));
        JsonArray reportedKeyFrames = (JsonArray)animationChange.NewValue![nameof(IKeyFrameAnimation.KeyFrames)]!;
        JsonObject appliedAnimationChange = apply.Value.AppliedChangeSet!
            .OfType<JsonObject>()
            .Single(change => change["path"]!.GetValue<string>()
                .EndsWith("/Animations/Opacity", StringComparison.Ordinal));
        JsonArray appliedKeyFrames = (JsonArray)appliedAnimationChange["newValue"]![nameof(IKeyFrameAnimation.KeyFrames)]!;

        Assert.Multiple(() =>
        {
            Assert.That(
                apply.Value.Validation!.Count(outcome => outcome.Status == ValidationStatus.Coerced),
                Is.EqualTo(2));
            Assert.That(keyFrames.Select(keyFrame => keyFrame.Value), Is.EqualTo(new object[] { 0f, 100f }));
            Assert.That(ReadKeyFrameValues(reportedKeyFrames), Is.EqualTo(new[] { 0f, 100f }));
            Assert.That(ReadKeyFrameValues(appliedKeyFrames), Is.EqualTo(new[] { 0f, 100f }));
        });
    }

    [Test]
    public void Unrelated_edit_does_not_revalidate_an_unchanged_animation()
    {
        (EditTools tools, _, Element element) = CreateSceneWithRect();
        var rect = (RectShape)element.Objects.Single();
        var animation = new KeyFrameAnimation<float>();
        var keyFrame = new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = -25 } };
        animation.KeyFrames.Add(keyFrame, out _);
        rect.Opacity.SetKeyFrameAnimation(animation);

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(
            patch: new JsonObject
            {
                ["Elements"] = new JsonArray(new JsonObject
                {
                    [nameof(CoreObject.Id)] = element.Id.Value.ToString(),
                    ["Objects"] = new JsonArray(new JsonObject
                    {
                        [nameof(CoreObject.Id)] = rect.Id.Value.ToString(),
                        [nameof(CoreObject.Name)] = "renamed"
                    })
                })
            },
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
            Assert.That(rect.Name.Value, Is.EqualTo("renamed"));
            Assert.That(rect.Opacity.GetKeyFrameAnimation(), Is.SameAs(animation));
            Assert.That(keyFrame.Value.Value, Is.EqualTo(-25));
            Assert.That(apply.Value!.Changes!.Select(change => change.Path), Has.None.Contains("Animations"));
            Assert.That(apply.Value.Validation, Has.None.Matches<ValidationOutcome>(outcome =>
                outcome is { Status: ValidationStatus.Coerced or ValidationStatus.Rejected }));
        });
    }

    [Test]
    public void Animation_metadata_edit_does_not_revalidate_unchanged_keyframe_values()
    {
        (EditTools tools, Scene scene, Element element) = CreateSceneWithRect();
        var rect = (RectShape)element.Objects.Single();
        var animation = new KeyFrameAnimation<float>();
        var keyFrame = new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = -25 } };
        animation.KeyFrames.Add(keyFrame, out _);
        rect.Opacity.SetKeyFrameAnimation(animation);

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(
            patch: OpacityAnimationPatch(
                element,
                new JsonObject
                {
                    [nameof(CoreObject.Id)] = animation.Id.Value.ToString(),
                    [nameof(IKeyFrameAnimation.UseGlobalClock)] = true
                }),
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
            Assert.That(rect.Opacity.GetKeyFrameAnimation(), Is.SameAs(animation));
            Assert.That(animation.UseGlobalClock.Value, Is.True);
            Assert.That(keyFrame.Value.Value, Is.EqualTo(-25));
            Assert.That(apply.Value!.Changes!.Select(change => change.Path), Has.None.EndsWith("/Value"));
            Assert.That(apply.Value.Validation, Has.None.Matches<ValidationOutcome>(outcome =>
                outcome is { Status: ValidationStatus.Coerced or ValidationStatus.Rejected }));
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Unrelated_edit_skips_ambiguous_animation_validation_for_duplicate_ids(bool invalidFirst)
    {
        string dir = TestWorkspace.CreateDirectory();
        var scene = new Scene(1920, 1080, "Scene") { Uri = new Uri(Path.Combine(dir, "Scene.scene")) };
        float firstOpacity = invalidFirst ? -25 : 50;
        float secondOpacity = invalidFirst ? 50 : -25;
        (Element firstElement, RectShape firstRect, KeyFrame<float> firstKeyFrame) =
            AddAnimatedRect(scene, dir, "first", firstOpacity);
        (_, RectShape secondRect, KeyFrame<float> secondKeyFrame) =
            AddAnimatedRect(scene, dir, "second", secondOpacity);
        secondRect.Id.Value = firstRect.Id.Value;

        var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(
            patch: new JsonObject { [nameof(CoreObject.Name)] = "renamed" },
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
            Assert.That(scene.Name.Value, Is.EqualTo("renamed"));
            Assert.That(firstElement.Objects.Single(), Is.SameAs(firstRect));
            Assert.That(firstKeyFrame.Value.Value, Is.EqualTo(firstOpacity));
            Assert.That(secondKeyFrame.Value.Value, Is.EqualTo(secondOpacity));
            Assert.That(apply.Value!.Changes!.Select(change => change.Path), Has.None.Contains("Animations"));
            Assert.That(apply.Value.Validation, Has.None.Matches<ValidationOutcome>(outcome =>
                outcome is { Status: ValidationStatus.Coerced or ValidationStatus.Rejected }));
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Animation_edit_rejects_ambiguous_owner_id_before_coercion(bool targetFirst)
    {
        string dir = TestWorkspace.CreateDirectory();
        var scene = new Scene(1920, 1080, "Scene") { Uri = new Uri(Path.Combine(dir, "Scene.scene")) };
        (Element firstElement, RectShape firstRect, KeyFrame<float> firstKeyFrame) =
            AddAnimatedRect(scene, dir, "first", 25);
        (Element secondElement, RectShape secondRect, KeyFrame<float> secondKeyFrame) =
            AddAnimatedRect(scene, dir, "second", 75);
        secondRect.Id.Value = firstRect.Id.Value;

        var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(
            patch: OpacityPatch(
                targetFirst ? firstElement : secondElement,
                new JsonArray(new JsonArray(0, -25))),
            schemaVersion: SchemaVersion.Current);

        Assert.That(apply.IsSuccess, Is.False);
        Assert.That(apply.Error, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(apply.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(apply.Error.Message, Does.Contain(firstRect.Id.Value.ToString()));
            Assert.That(apply.Error.Hint, Does.Contain("unique Id"));
            Assert.That(firstKeyFrame.Value.Value, Is.EqualTo(25));
            Assert.That(secondKeyFrame.Value.Value, Is.EqualTo(75));
        });
    }

    [Test]
    public void Reordering_duplicate_ids_does_not_look_like_an_animation_edit()
    {
        string dir = TestWorkspace.CreateDirectory();
        var scene = new Scene(1920, 1080, "Scene") { Uri = new Uri(Path.Combine(dir, "Scene.scene")) };
        (Element firstElement, RectShape firstRect, _) = AddAnimatedRect(scene, dir, "first", 25);
        (Element secondElement, RectShape secondRect, _) = AddAnimatedRect(scene, dir, "second", 75);
        secondRect.Id.Value = firstRect.Id.Value;
        secondElement.Objects.Remove(secondRect);
        scene.Children.Remove(secondElement);
        firstElement.AddObject(secondRect);
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        JsonObject desired = session.Documents.Read(scene);
        JsonArray objects = (JsonArray)((JsonObject)((JsonArray)desired["Elements"]!)[0]!)["Objects"]!;
        JsonNode first = objects[0]!.DeepClone();
        JsonNode second = objects[1]!.DeepClone();
        objects.Clear();
        objects.Add(second);
        objects.Add(first);

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(
            desired: desired,
            schemaVersion: SchemaVersion.Current);

        Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
        Assert.Multiple(() =>
        {
            Assert.That(firstElement.Objects.Select(item => item.Name.Value), Is.EqualTo(new[] { "second", "first" }));
            Assert.That(
                firstElement.Objects.Cast<RectShape>()
                    .Select(item => ((KeyFrameAnimation<float>)item.Opacity.GetKeyFrameAnimation()!).KeyFrames[0].Value),
                Is.EqualTo(new[] { 75f, 25f }));
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Relative_out_of_range_times_warn_for_shorthand_and_long_form(bool shorthand)
    {
        (EditTools tools, _, Element element) = CreateSceneWithRect();
        JsonObject animation = shorthand
            ? new JsonObject
            {
                [KeyFrameShorthand.PropertyName] = new JsonArray(new JsonArray(3, 100))
            }
            : new JsonObject
            {
                ["$type"] = IdentityHelper.WriteDiscriminator(typeof(KeyFrameAnimation<float>)),
                [nameof(IKeyFrameAnimation.KeyFrames)] = new JsonArray(CreateLongFormKeyFrame(3, 100))
            };

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(
            patch: OpacityAnimationPatch(element, animation),
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
            Assert.That(apply.Value!.Validation, Has.One.Matches<ValidationOutcome>(outcome =>
                outcome is { Status: ValidationStatus.Warning, Message: { } message, Hint: { } hint }
                && message.Contains("00:00:03", StringComparison.Ordinal)
                && message.Contains("outside Element", StringComparison.Ordinal)
                && message.Contains("UseGlobalClock=false", StringComparison.Ordinal)
                && hint.Contains("UseGlobalClock=true", StringComparison.Ordinal)));
        });
    }

    [Test]
    public void Replacement_shorthand_range_warning_uses_the_new_envelope()
    {
        (EditTools tools, _, Element element) = CreateSceneWithRect();
        tools.ApplyEdit(
            patch: OpacityPatch(element, new JsonArray(new JsonArray(0, 0), new JsonArray(1, 100))),
            schemaVersion: SchemaVersion.Current);

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(
            patch: OpacityPatch(element, new JsonArray(new JsonArray(0, 0), new JsonArray(3, 100))),
            schemaVersion: SchemaVersion.Current);

        Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
        Assert.That(apply.Value!.Validation, Has.One.Matches<ValidationOutcome>(outcome =>
            outcome is { Status: ValidationStatus.Warning, Message: { } message }
            && message.Contains("00:00:03", StringComparison.Ordinal)));
    }

    private static IKeyFrameAnimation RequireOpacityAnimation(Scene scene)
    {
        var shape = (RectShape)scene.Children.Single().Objects.Single();
        IProperty property = shape.Properties.Single(item => item.Name == nameof(RectShape.Opacity));
        Assert.That(property.GetKeyFrameAnimation(), Is.Not.Null);
        return property.GetKeyFrameAnimation()!;
    }

    private static JsonObject OpacityPatch(Element element, JsonArray keyframes)
        => OpacityAnimationPatch(
            element,
            new JsonObject { [KeyFrameShorthand.PropertyName] = keyframes });

    private static JsonObject OpacityAnimationPatch(Element element, JsonObject animation)
    {
        return new JsonObject
        {
            ["Elements"] = new JsonArray(new JsonObject
            {
                [nameof(CoreObject.Id)] = element.Id.Value.ToString(),
                ["Objects"] = new JsonArray(new JsonObject
                {
                    [nameof(CoreObject.Id)] = element.Objects.Single().Id.Value.ToString(),
                    ["Animations"] = new JsonObject
                    {
                        ["Opacity"] = animation
                    }
                })
            })
        };
    }

    private static JsonObject InsertElementWith(JsonObject drawable)
    {
        return new JsonObject
        {
            ["Elements"] = new JsonArray(new JsonObject
            {
                ["$type"] = IdentityHelper.WriteDiscriminator(typeof(Element)),
                [nameof(Element.Start)] = "00:00:00",
                [nameof(Element.Length)] = "00:00:01",
                ["Objects"] = new JsonArray(drawable)
            })
        };
    }

    private static JsonObject TranslateYShorthand()
    {
        return new JsonObject
        {
            ["$type"] = IdentityHelper.WriteDiscriminator(typeof(TranslateTransform)),
            ["Animations"] = new JsonObject
            {
                [nameof(TranslateTransform.Y)] = new JsonObject
                {
                    [KeyFrameShorthand.PropertyName] = new JsonArray(
                        new JsonArray(0, 0),
                        new JsonArray(0.5, 100, "CubicEaseOut"))
                }
            }
        };
    }

    private static JsonObject CreateLongFormKeyFrame(double seconds, float value)
    {
        return new JsonObject
        {
            ["$type"] = IdentityHelper.WriteDiscriminator(typeof(KeyFrame<float>)),
            [nameof(KeyFrame.KeyTime)] = TimeSpan.FromSeconds(seconds).ToString("c"),
            [nameof(KeyFrame<float>.Value)] = value
        };
    }

    private static float[] ReadKeyFrameValues(JsonArray keyFrames)
        => keyFrames
            .OfType<JsonObject>()
            .Select(keyFrame => keyFrame[nameof(KeyFrame<float>.Value)]!.Deserialize<float>())
            .ToArray();

    private static (Element Element, RectShape Rect, KeyFrame<float> KeyFrame) AddAnimatedRect(
        Scene scene,
        string directory,
        string name,
        float opacity)
    {
        var element = new Element
        {
            Name = { Value = name },
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(2) },
            Uri = new Uri(Path.Combine(directory, $"{name}.belm"))
        };
        var rect = new RectShape { Name = { Value = name } };
        var animation = new KeyFrameAnimation<float>();
        var keyFrame = new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = opacity } };
        animation.KeyFrames.Add(keyFrame, out _);
        rect.Opacity.SetKeyFrameAnimation(animation);
        element.AddObject(rect);
        scene.Children.Add(element);
        return (element, rect, keyFrame);
    }

    private static (EditTools Tools, Scene Scene, Element Element) CreateSceneWithRect()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = TestWorkspace.AddElement(scene, MediaTime.Zero, MediaTime.FromSeconds(2));
        element.AddObject(new RectShape { Name = { Value = "plate" } });

        var session = new AgentToolkitTestSession(scene);
        return (session.CreateEditTools(), scene, element);
    }
}
