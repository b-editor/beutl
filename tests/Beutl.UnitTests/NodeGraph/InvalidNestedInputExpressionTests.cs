using System.Reactive.Linq;
using Beutl.Animation;
using Beutl.Composition;
using Beutl.Editor;
using Beutl.Editor.Operations;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.NodeGraph.Nodes.Group;
using Beutl.Serialization;
using Beutl.UnitTests.TestInfrastructure;
using static Beutl.UnitTests.NodeGraph.NodeGraphTestHelpers;

namespace Beutl.UnitTests.NodeGraph;

[TestFixture]
public class InvalidNestedInputExpressionTests
{
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public void RejectedAliasesUseLocalOrAnimatedValuesAndRecoverThroughHistory(bool grouped, bool animated)
    {
        var graph = new GraphModel();
        var group = new GroupNode();
        if (grouped)
            graph.Nodes.Add(group);
        GraphModel otherGraph = grouped ? group.Group.Value : graph;
        var first = new GeometryShapeNode();
        var second = new GeometryShapeNode();
        var shared = new SolidColorBrush(Colors.White, 35f);
        var separate = new SolidColorBrush(Colors.White, 65f);
        if (animated)
        {
            var animation = new KeyFrameAnimation<float>();
            animation.KeyFrames.Add(new KeyFrame<float> { Value = { Value = 55f } });
            shared.Opacity.SetKeyFrameAnimation(animation);
        }
        first.Fill.Property!.SetValue(shared);
        second.Fill.Property!.SetValue(separate);
        graph.Nodes.Add(first);
        otherGraph.Nodes.Add(second);
        var firstConnection = graph.Connect(Find(first, shared.Opacity), Source(graph, 12f, "Opacity"));
        var secondConnection = otherGraph.Connect(Find(second, separate.Opacity), Source(otherGraph, 90f, "Opacity"));
        Evaluate(graph);
        using var resource = shared.ToResource(CompositionContext.Default);
        Assert.That(resource.Opacity, Is.EqualTo(12f));
        using var history = new HistoryHarness(graph);
        var recordedExpressions = new List<ChangeOperation>();
        using var subscription = history.Observer.Operations.Subscribe(operation =>
        {
            if (
                !HistoryReplay.IsActive
                && operation is UpdatePropertyValueOperation<IExpression<float>> path
                && path.PropertyPath.EndsWith(".Expression", StringComparison.Ordinal)
            )
                recordedExpressions.Add(operation);
        });

        void CheckFallback()
        {
            Evaluate(graph);
            bool versionBumped = false;
            resource.Reconcile(shared, CompositionContext.Default, ref versionBumped);
            Assert.Multiple(() =>
            {
                Assert.That(firstConnection.Status.Value, Is.EqualTo(ConnectionStatus.Error));
                Assert.That(secondConnection.Status.Value, Is.EqualTo(ConnectionStatus.Error));
                Assert.That(shared.Opacity.Expression, Is.SameAs(shared.Opacity.GetKeyFrameAnimation()));
                Assert.That(shared.Opacity.Evaluate(CompositionContext.Default), Is.EqualTo(animated ? 55f : 35f));
                Assert.That(resource.Opacity, Is.EqualTo(animated ? 55f : 35f));
                Assert.That(recordedExpressions, Is.Empty, "Derived expression changes must not be recorded.");
            });
        }

        second.Fill.Property.SetValue(shared);
        history.History.Commit("Share brush");
        Assert.That(history.History.HasPendingOperations, Is.False);
        CheckFallback();
        Assert.That(history.History.UndoCount, Is.EqualTo(1));

        Assert.That(history.History.Undo(), Is.True);
        Evaluate(graph);
        Assert.That(firstConnection.Status.Value, Is.EqualTo(ConnectionStatus.Success));
        Assert.That(secondConnection.Status.Value, Is.EqualTo(ConnectionStatus.Success));
        Assert.That(shared.Opacity.Evaluate(CompositionContext.Default), Is.EqualTo(12f));
        Assert.That(separate.Opacity.Evaluate(CompositionContext.Default), Is.EqualTo(90f));
        Assert.That(recordedExpressions, Is.Empty);

        Assert.That(history.History.Redo(), Is.True);
        CheckFallback();
        otherGraph.Disconnect(secondConnection);
        Evaluate(graph);
        Assert.That(firstConnection.Status.Value, Is.EqualTo(ConnectionStatus.Success));
        Assert.That(shared.Opacity.Evaluate(CompositionContext.Default), Is.EqualTo(12f));
    }

    [Test]
    public void RejectedConnectionDoesNotClearAUserExpression()
    {
        var graph = new GraphModel();
        var node = new FactoryNode<Pen>();
        var brush = new SolidColorBrush();
        node.Object.Value.Brush.Value = brush;
        graph.Nodes.Add(node);
        var connection = graph.Connect(Find(node, brush.Opacity), Source(graph, 12f, "Opacity"));
        var expression = Expression.Create<float>("73");
        brush.Opacity.Expression = expression;
        node.Object.Value.Brush.Expression = Expression.CreateReference<Brush>(Guid.NewGuid());

        Evaluate(graph);

        Assert.That(connection.Status.Value, Is.EqualTo(ConnectionStatus.Error));
        Assert.That(brush.Opacity.Expression, Is.SameAs(expression));
        Assert.That(brush.Opacity.Evaluate(CompositionContext.Default), Is.EqualTo(73f));
    }

    [Test]
    public void AUserExpressionComesBackWhenTheConnectionGoes()
    {
        var graph = new GraphModel();
        var node = new FactoryNode<Pen>();
        var brush = new SolidColorBrush();
        node.Object.Value.Brush.Value = brush;
        graph.Nodes.Add(node);
        IOutputPort source = Source(graph, 12f, "Opacity");
        using var history = new HistoryHarness(graph);
        var expression = Expression.Create<float>("73");
        brush.Opacity.Expression = expression;
        history.History.Commit("Set expression");

        graph.Connect(Find(node, brush.Opacity), source);
        history.History.Commit("Connect");
        Assert.That(brush.Opacity.Expression, Is.InstanceOf<NodePortExpression<float>>());

        Assert.That(history.History.Undo(), Is.True);
        Assert.That(
            brush.Opacity.Expression,
            Is.SameAs(expression),
            "undoing the connection gives the expression back"
        );

        var again = graph.Connect(Find(node, brush.Opacity), source);
        graph.Disconnect(again);
        Assert.That(brush.Opacity.Expression, Is.SameAs(expression), "disconnecting gives the expression back");
    }

    [Test]
    public void AReloadedConnectionGivesTheSavedExpressionBack()
    {
        var graph = new GraphModel();
        var node = new FactoryNode<Pen>();
        var brush = new SolidColorBrush();
        node.Object.Value.Brush.Value = brush;
        graph.Nodes.Add(node);
        brush.Opacity.Expression = Expression.Create<float>("73");
        INestedInputPort port = Find(node, brush.Opacity);
        graph.Connect(port, Source(graph, 12f, "Opacity"));

        var json = CoreSerializer.SerializeToJsonObject(graph);
        var restored = (GraphModel)CoreSerializer.DeserializeFromJsonObject(json, typeof(GraphModel));
        Evaluate(restored);
        var restoredPort = (INestedInputPort)restored.FindNodePort(port.Id.Value)!;
        var restoredOpacity = (IExpressionProperty<float>)restoredPort.Property!.GetEngineProperty()!;
        Assert.That(
            restoredOpacity.Evaluate(CompositionContext.Default),
            Is.EqualTo(12f),
            "the reloaded connection drives the property"
        );

        restored.Disconnect(restored.AllConnections.Single());

        Assert.That(restoredOpacity.Expression?.ExpressionString, Is.EqualTo("73"));
    }
}
