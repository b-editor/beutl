using Beutl.Animation;
using Beutl.Editor;
using Beutl.Editor.Observers;
using Beutl.Editor.Operations;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.ProjectSystem;

namespace Beutl.UnitTests.Editor;

[TestFixture]
public class PropertyReferenceIndexTests
{
    [Test]
    public void A_reference_link_marks_the_follower_and_not_the_edited_element()
    {
        var scene = new Scene();
        var target = new RectShape { Width = { Value = 10 } };
        AddElement(scene, target);
        var follower = new RectShape
        {
            Width = { Expression = new ReferenceExpression<float>(target.Id.Value, nameof(RectShape.Width)) },
        };
        Element followerElement = AddElement(scene, follower);
        using var session = new IndexSession(scene);

        Assert.That(session.Query(), Is.Empty);
        target.Width.Value = 20;
        session.Commit("edit target");

        Assert.That(session.Query(), Is.EquivalentTo(new[] { followerElement }));
        Assert.That(session.Query(), Is.Empty);
    }

    [Test]
    public void A_get_property_expression_link_marks_the_follower()
    {
        var scene = new Scene();
        var target = new RectShape { Width = { Value = 10 } };
        AddElement(scene, target);
        var follower = new RectShape
        {
            Width =
            {
                Expression = new StringExpression<float>(
                    $"GetProperty<float>(\"{{{target.Id.Value}}}.{nameof(RectShape.Width)}\")"
                ),
            },
        };
        Element followerElement = AddElement(scene, follower);
        using var session = new IndexSession(scene);
        Assert.That(session.Query(), Is.Empty);

        target.Width.Value = 20;
        session.Commit("edit target");

        Assert.That(session.Query(), Is.EquivalentTo(new[] { followerElement }));
    }

    [Test]
    public void An_expression_reading_two_properties_is_marked_when_either_changes()
    {
        var scene = new Scene();
        var first = new RectShape { Width = { Value = 10 } };
        var second = new RectShape { Width = { Value = 20 } };
        AddElement(scene, first);
        AddElement(scene, second);
        var follower = new RectShape
        {
            Width =
            {
                Expression = new StringExpression<float>(
                    $"GetProperty<float>(\"{{{first.Id.Value}}}.{nameof(RectShape.Width)}\") "
                        + $"+ GetProperty<float>(\"{{{second.Id.Value}}}.{nameof(RectShape.Width)}\")"
                ),
            },
        };
        Element followerElement = AddElement(scene, follower);
        using var session = new IndexSession(scene);
        Assert.That(session.Query(), Is.Empty);

        first.Width.Value = 11;
        session.Commit("edit first");
        Assert.That(session.Query(), Is.EquivalentTo(new[] { followerElement }));

        second.Width.Value = 21;
        session.Commit("edit second");
        Assert.That(session.Query(), Is.EquivalentTo(new[] { followerElement }));
    }

    [Test]
    public void A_reference_without_a_path_marks_the_follower_when_the_named_object_changes()
    {
        var scene = new Scene();
        var target = new RectShape();
        var brush = new SolidColorBrush(Colors.Red);
        target.Fill.Value = brush;
        AddElement(scene, target);
        var follower = new RectShape { Fill = { Expression = new ReferenceExpression<Brush?>(brush.Id.Value) } };
        Element followerElement = AddElement(scene, follower);
        using var session = new IndexSession(scene);
        Assert.That(session.Query(), Is.Empty);

        brush.Color.Value = Colors.Blue;
        session.Commit("edit brush");

        Assert.That(session.Query(), Is.EquivalentTo(new[] { followerElement }));
    }

    [Test]
    public void An_expression_on_a_nested_brush_marks_the_follower()
    {
        var scene = new Scene();
        var target = new RectShape();
        var targetBrush = new SolidColorBrush(Colors.Red);
        target.Fill.Value = targetBrush;
        AddElement(scene, target);
        var follower = new RectShape();
        var followerBrush = new SolidColorBrush
        {
            Color =
            {
                Expression = new ReferenceExpression<Color>(targetBrush.Id.Value, nameof(SolidColorBrush.Color)),
            },
        };
        follower.Fill.Value = followerBrush;
        Element followerElement = AddElement(scene, follower);
        using var session = new IndexSession(scene);
        Assert.That(session.Query(), Is.Empty);

        targetBrush.Color.Value = Colors.Blue;
        session.Commit("edit target brush");

        Assert.That(session.Query(), Is.EquivalentTo(new[] { followerElement }));
    }

    [Test]
    public void An_expression_on_an_effect_in_a_list_marks_the_follower()
    {
        var scene = new Scene();
        var targetShape = new RectShape();
        var targetBlur = new Blur { Sigma = { Value = new Size(1, 1) } };
        ((FilterEffectGroup)targetShape.FilterEffect.Value!).Children.Add(targetBlur);
        AddElement(scene, targetShape);

        var followerShape = new RectShape();
        var followerBlur = new Blur
        {
            Sigma = { Expression = new ReferenceExpression<Size>(targetBlur.Id.Value, nameof(Blur.Sigma)) },
        };
        ((FilterEffectGroup)followerShape.FilterEffect.Value!).Children.Add(followerBlur);
        Element followerElement = AddElement(scene, followerShape);
        using var session = new IndexSession(scene);
        Assert.That(session.Query(), Is.Empty);

        targetBlur.Sigma.Value = new Size(5, 5);
        session.Commit("edit target blur");

        Assert.That(session.Query(), Is.EquivalentTo(new[] { followerElement }));
    }

    [Test]
    public void An_expression_on_a_node_graph_member_marks_the_follower()
    {
        var scene = new Scene();
        var targetText = new TextBlock { Text = { Value = "before" } };
        AddElement(scene, targetText);

        var graph = new NodeGraphDrawable();
        var node = new TextNode();
        node.Object.Value.Text.Expression = new ReferenceExpression<string?>(
            targetText.Id.Value,
            nameof(TextBlock.Text)
        );
        graph.Model.Value!.Nodes.Add(node);
        Element followerElement = AddElement(scene, graph);
        using var session = new IndexSession(scene);
        Assert.That(session.Query(), Is.Empty);

        targetText.Text.Value = "after";
        session.Commit("edit target text");

        Assert.That(session.Query(), Is.EquivalentTo(new[] { followerElement }));
    }

    [Test]
    public void A_key_frame_edit_of_the_read_property_marks_the_follower()
    {
        var scene = new Scene();
        var target = new RectShape();
        var animation = new KeyFrameAnimation<float>();
        var keyFrame = new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.FromSeconds(0.5f) },
            Value = { Value = 10 },
        };
        animation.KeyFrames.Add(keyFrame);
        target.Width.SetKeyFrameAnimation(animation);
        AddElement(scene, target);
        var follower = new RectShape
        {
            Width = { Expression = new ReferenceExpression<float>(target.Id.Value, nameof(RectShape.Width)) },
        };
        Element followerElement = AddElement(scene, follower);
        using var session = new IndexSession(scene);
        Assert.That(session.Query(), Is.Empty);

        keyFrame.Value.Value = 20;
        session.Commit("edit key frame");

        Assert.That(session.Query(), Is.EquivalentTo(new[] { followerElement }));
    }

    // The key frames count from the start of the element, so the value the follower reads changes with it.
    [Test]
    public void Moving_the_element_of_the_read_property_marks_the_follower()
    {
        var scene = new Scene();
        var target = new RectShape();
        target.Width.SetKeyFrameAnimation(new KeyFrameAnimation<float>());
        Element targetElement = AddElement(scene, target);
        var follower = new RectShape
        {
            Width = { Expression = new ReferenceExpression<float>(target.Id.Value, nameof(RectShape.Width)) },
        };
        Element followerElement = AddElement(scene, follower);
        using var session = new IndexSession(scene);
        Assert.That(session.Query(), Is.Empty);

        targetElement.Start.Value = MediaTime.FromSeconds(1);
        session.Commit("move target");

        Assert.That(session.Query(), Is.EquivalentTo(new[] { followerElement }));
    }

    [Test]
    public void Replacing_the_named_object_and_undoing_marks_the_follower()
    {
        var scene = new Scene();
        var brush = new SolidColorBrush(Colors.Red);
        var target = new RectShape { Fill = { Value = brush } };
        AddElement(scene, target);
        var follower = new SolidColorBrush
        {
            Color = { Expression = new ReferenceExpression<Color>(brush.Id.Value, nameof(SolidColorBrush.Color)) },
        };
        Element followerElement = AddElement(scene, new RectShape { Fill = { Value = follower } });
        using var session = new IndexSession(scene);
        Assert.That(session.Query(), Is.Empty);

        target.Fill.Value = new SolidColorBrush(Colors.Blue);
        session.Commit("replace brush");
        Assert.That(session.Query(), Is.EquivalentTo(new[] { followerElement }));

        session.History.Undo();
        Assert.That(session.Query(), Is.EquivalentTo(new[] { followerElement }));
    }

    [Test]
    public void A_chain_marks_every_follower_from_the_changed_object()
    {
        var scene = new Scene();
        var last = new RectShape { Width = { Value = 10 } };
        AddElement(scene, last);
        var middle = new RectShape
        {
            Width = { Expression = new ReferenceExpression<float>(last.Id.Value, nameof(RectShape.Width)) },
        };
        Element middleElement = AddElement(scene, middle);
        var first = new RectShape
        {
            Width = { Expression = new ReferenceExpression<float>(middle.Id.Value, nameof(RectShape.Width)) },
        };
        Element firstElement = AddElement(scene, first);
        using var session = new IndexSession(scene);
        Assert.That(session.Query(), Is.Empty);

        last.Width.Value = 30;
        session.Commit("edit chain end");

        Assert.That(session.Query(), Is.EquivalentTo(new[] { middleElement, firstElement }));
    }

    [Test]
    public void A_scene_input_that_reads_a_property_passes_its_change_to_the_follower()
    {
        var scene = new Scene();
        var target = new RectShape { Width = { Value = 10 } };
        AddElement(scene, target);
        var holder = new RectShape();
        var input = new SceneInput { Holder = { Value = holder } };
        input.PropertyNames.Add(nameof(RectShape.Width));
        scene.Inputs.Add(input);
        var follower = new RectShape
        {
            Width = { Expression = new ReferenceExpression<float>(holder.Id.Value, nameof(RectShape.Width)) },
        };
        Element followerElement = AddElement(scene, follower);
        using var session = new IndexSession(scene);
        target.Width.Value = 20;
        session.Commit("edit target before linking the input");
        Assert.That(session.Query(), Is.Empty);

        holder.Width.Expression = new StringExpression<float>(
            $"GetProperty<float>(\"{target.Id.Value}.{nameof(RectShape.Width)}\")"
        );
        session.Commit("link input");
        Assert.That(session.Query(), Is.EquivalentTo(new[] { followerElement }));
        target.Width.Value = 30;
        session.Commit("edit target");
        Assert.That(session.Query(), Is.EquivalentTo(new[] { followerElement }));
        Assert.That(session.Index.ScannedElements, Is.EqualTo(3));

        holder.Width.Expression = null;
        session.Commit("unlink input");
        session.Query();
        target.Width.Value = 40;
        session.Commit("edit target after unlinking the input");
        Assert.That(session.Query(), Is.Empty);
    }

    [Test]
    public void A_cycle_ends_and_marks_its_members()
    {
        var scene = new Scene();
        var first = new RectShape { Width = { Value = 10 } };
        var second = new RectShape { Width = { Value = 20 } };
        first.Width.Expression = new ReferenceExpression<float>(second.Id.Value, nameof(RectShape.Width));
        second.Width.Expression = new ReferenceExpression<float>(first.Id.Value, nameof(RectShape.Width));
        Element firstElement = AddElement(scene, first);
        Element secondElement = AddElement(scene, second);
        using var session = new IndexSession(scene);
        Assert.That(session.Query(), Is.Empty);

        first.Width.Value = 11;
        session.Commit("edit cycle member");

        Assert.That(session.Query(), Is.EquivalentTo(new[] { firstElement, secondElement }));
    }

    [Test]
    public void Adding_changing_and_removing_an_expression_updates_the_followers()
    {
        var scene = new Scene();
        var first = new RectShape { Width = { Value = 10 } };
        var second = new RectShape { Width = { Value = 20 } };
        AddElement(scene, first);
        AddElement(scene, second);
        var follower = new RectShape();
        Element followerElement = AddElement(scene, follower);
        using var session = new IndexSession(scene);
        Assert.That(session.Query(), Is.Empty);

        first.Width.Value = 11;
        session.Commit("edit first before linking");
        Assert.That(session.Query(), Is.Empty);

        follower.Width.Expression = new ReferenceExpression<float>(first.Id.Value, nameof(RectShape.Width));
        session.Commit("link to first");
        Assert.That(session.Query(), Is.Empty);
        first.Width.Value = 12;
        session.Commit("edit first after linking");
        Assert.That(session.Query(), Is.EquivalentTo(new[] { followerElement }));

        follower.Width.Expression = new ReferenceExpression<float>(second.Id.Value, nameof(RectShape.Width));
        session.Commit("link to second");
        Assert.That(session.Query(), Is.Empty);
        first.Width.Value = 13;
        session.Commit("edit first after relinking");
        Assert.That(session.Query(), Is.Empty);
        second.Width.Value = 21;
        session.Commit("edit second after relinking");
        Assert.That(session.Query(), Is.EquivalentTo(new[] { followerElement }));

        follower.Width.Expression = null;
        session.Commit("unlink");
        Assert.That(session.Query(), Is.Empty);
        second.Width.Value = 22;
        session.Commit("edit second after unlinking");
        Assert.That(session.Query(), Is.Empty);
    }

    [Test]
    public void Removing_the_read_element_and_undoing_marks_the_follower()
    {
        var scene = new Scene();
        var target = new RectShape { Width = { Value = 10 } };
        Element targetElement = AddElement(scene, target);
        var follower = new RectShape
        {
            Width = { Expression = new ReferenceExpression<float>(target.Id.Value, nameof(RectShape.Width)) },
        };
        Element followerElement = AddElement(scene, follower);
        using var session = new IndexSession(scene);
        Assert.That(session.Query(), Is.Empty);

        scene.Children.Remove(targetElement);
        session.Commit("remove target");
        Assert.That(session.Query(), Is.EquivalentTo(new[] { followerElement }));

        session.History.Undo();
        Assert.That(session.Query(), Is.EquivalentTo(new[] { followerElement }));
    }

    [Test]
    public void An_element_that_leaves_the_scene_no_longer_reads_and_reads_again_when_it_returns()
    {
        var scene = new Scene();
        var target = new RectShape { Width = { Value = 10 } };
        AddElement(scene, target);
        var follower = new RectShape
        {
            Width = { Expression = new ReferenceExpression<float>(target.Id.Value, nameof(RectShape.Width)) },
        };
        Element followerElement = AddElement(scene, follower);
        using var session = new IndexSession(scene);
        Assert.That(session.Query(), Is.Empty);

        scene.Children.Remove(followerElement);
        session.Commit("remove follower");
        Assert.That(session.Query(), Is.Empty);
        target.Width.Value = 11;
        session.Commit("edit target while follower is out");
        Assert.That(session.Query(), Is.Empty);

        scene.Children.Add(followerElement);
        session.Commit("return follower");
        Assert.That(session.Query(), Is.Empty);
        target.Width.Value = 12;
        session.Commit("edit target after follower returns");
        Assert.That(session.Query(), Is.EquivalentTo(new[] { followerElement }));
    }

    [Test]
    public void An_edit_of_an_unrelated_element_re_reads_only_that_element()
    {
        var scene = new Scene();
        var target = new RectShape { Width = { Value = 10 } };
        AddElement(scene, target);
        var follower = new RectShape
        {
            Width = { Expression = new ReferenceExpression<float>(target.Id.Value, nameof(RectShape.Width)) },
        };
        Element followerElement = AddElement(scene, follower);
        var last = new RectShape { Width = { Value = 30 } };
        AddElement(scene, last);
        using var session = new IndexSession(scene);

        Assert.That(session.Query(), Is.Empty);
        Assert.That(session.Index.ScannedElements, Is.EqualTo(3));

        last.Width.Value = 31;
        session.Commit("edit unrelated");
        Assert.That(session.Query(), Is.Empty);
        Assert.That(session.Index.ScannedElements, Is.EqualTo(4));

        target.Width.Value = 11;
        session.Commit("edit target");
        Assert.That(session.Query(), Is.EquivalentTo(new[] { followerElement }));
        Assert.That(session.Index.ScannedElements, Is.EqualTo(5));
    }

    private static Element AddElement(Scene scene, EngineObject obj, double start = 0, double length = 1)
    {
        var element = new Element
        {
            Start = { Value = MediaTime.FromSeconds(start) },
            Length = { Value = MediaTime.FromSeconds(length) },
        };
        element.AddObject(obj);
        scene.Children.Add(element);
        return element;
    }

    private sealed class IndexSession : IDisposable
    {
        private readonly CoreObjectOperationObserver _observer;
        private readonly List<ChangeOperation> _operations = [];

        public IndexSession(Scene scene)
        {
            Scene = scene;
            var sequence = new OperationSequenceGenerator();
            Index = new PropertyReferenceIndex(scene);
            _observer = new CoreObjectOperationObserver(null, scene, sequence);
            _observer.Operations.Subscribe(Index.Invalidate);
            _observer.Operations.Subscribe(_operations.Add);
            History = new HistoryManager(sequence);
            History.Subscribe(_observer);
        }

        public Scene Scene { get; }

        public PropertyReferenceIndex Index { get; }

        public HistoryManager History { get; }

        public void Commit(string name) => History.Commit(name);

        public IReadOnlySet<Element> Query()
        {
            ChangeOperation[] operations = [.. _operations];
            _operations.Clear();
            return Index.GetAffectedElements(operations);
        }

        public void Dispose()
        {
            _observer.Dispose();
            History.Dispose();
        }
    }
}
