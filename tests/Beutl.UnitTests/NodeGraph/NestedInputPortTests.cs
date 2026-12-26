using System.Collections.Specialized;
using System.Reactive.Linq;
using Beutl.Animation;
using Beutl.Composition;
using Beutl.Editor;
using Beutl.Editor.Operations;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.NodeGraph.Nodes.Group;
using Beutl.Serialization;
using Beutl.UnitTests.TestInfrastructure;
using static Beutl.UnitTests.NodeGraph.NodeGraphTestHelpers;

namespace Beutl.UnitTests.NodeGraph;

[TestFixture]
public class NestedInputPortTests
{
    [TestCase(false)]
    [TestCase(true)]
    public void PublishingSuppressionStillSynchronizesObjectAndListPorts(bool list)
    {
        var graph = new GraphModel();
        GraphNode node;
        IExpressionProperty property;
        Action add;
        Action remove;
        if (list)
        {
            var group = new FactoryNode<TransformGroup>();
            var item = new TranslateTransform();
            node = group;
            property = item.X;
            add = () => group.Object.Value.Children.Add(item);
            remove = () => group.Object.Value.Children.Remove(item);
        }
        else
        {
            var factory = new FactoryNode<Pen>();
            factory.Object.Value.Brush.Value = null;
            var brush = new SolidColorBrush();
            node = factory;
            property = brush.Opacity;
            add = () => factory.Object.Value.Brush.Value = brush;
            remove = () => factory.Object.Value.Brush.Value = null;
        }
        graph.Nodes.Add(node);
        var source = Source(graph, 42f);
        using var history = new HistoryHarness(graph);
        INestedInputPort port;
        using (PublishingSuppression.Enter())
        {
            add();
            port = Find(node, property);
            graph.Connect(port, source);
        }
        Assert.That(history.History.HasPendingOperations, Is.False);
        Evaluate(graph);
        Assert.That(((IExpressionProperty<float>)property).Evaluate(CompositionContext.Default), Is.EqualTo(42f));

        using (PublishingSuppression.Enter())
            remove();

        Assert.That(node.NestedInputPorts, Does.Not.Contain(port));
        Assert.That(graph.AllConnections, Is.Empty);
        Assert.That(property.Expression, Is.Null);
    }

    [Test]
    public void NestedValuesAreEvaluatedWithoutCreatingAnEditor()
    {
        var graph = new GraphModel();
        var node = new GeometryShapeNode();
        var brush = new SolidColorBrush();
        var pen = new Pen();
        pen.Brush.Value = brush;
        node.Pen.Property!.SetValue(pen);
        graph.Nodes.Add(node);
        int roots = node.Items.Count;
        graph.Connect(Find(node, pen.Thickness), Source(graph, 17f));
        graph.Connect(Find(node, brush.Color), Source(graph, Colors.Red));

        Evaluate(graph);

        Assert.Multiple(() =>
        {
            Assert.That(pen.Thickness.Evaluate(CompositionContext.Default), Is.EqualTo(17f));
            Assert.That(brush.Color.Evaluate(CompositionContext.Default), Is.EqualTo(Colors.Red));
            Assert.That(node.Items.Count, Is.EqualTo(roots));
            Assert.That(graph.AllConnections.Select(c => c.Status.Value), Is.All.EqualTo(ConnectionStatus.Success));
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public void ParentAndDescendantConnectionsAreExclusive(bool parentFirst)
    {
        var graph = new GraphModel();
        var node = new GeometryShapeNode();
        var pen = new Pen();
        node.Pen.Property!.SetValue(pen);
        graph.Nodes.Add(node);
        var child = Find(node, pen.Thickness);
        var parentSource = Source(graph, new Pen());
        var childSource = Source(graph, 12f);
        IInputPort first = parentFirst ? node.Pen : child;
        IInputPort second = parentFirst ? child : node.Pen;
        var firstConnection = graph.Connect(first, parentFirst ? parentSource : childSource);

        Assert.That(node.CanConnectInput(second), Is.False);
        Assert.Throws<InvalidOperationException>(() => graph.Connect(second, parentFirst ? childSource : parentSource));
        Assert.That(graph.AllConnections, Is.EqualTo(new[] { firstConnection }));
        Assert.That(second.Connection.Value.IsNull, Is.True);
        graph.Disconnect(firstConnection);
        Assert.That(node.CanConnectInput(second), Is.True);
    }

    [Test]
    public void MutationServiceRejectsConflictingConnectionWithoutRecordingAnOperation()
    {
        var graph = new GraphModel();
        var node = new GeometryShapeNode();
        var pen = new Pen();
        node.Pen.Property!.SetValue(pen);
        graph.Nodes.Add(node);
        var source = Source(graph, 12f);
        graph.Connect(Find(node, pen.Thickness), source);
        var parentSource = Source(graph, new Pen());
        using var history = new HistoryHarness(graph);
        var service = new NodeGraphMutationService(history.History);

        var outcome = service.TryConnect(
            graph,
            node,
            node.Pen,
            parentSource.FindRequiredHierarchicalParent<GraphNode>(),
            parentSource
        );

        Assert.That(outcome, Is.EqualTo(NodeConnectOutcome.None));
        Assert.That(history.History.HasPendingOperations, Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void EditingExpressionAfterDisconnect_UndoRestoresTheActualPreviousExpression(bool nested)
    {
        var graph = new GraphModel();
        SolidColorBrush brush;
        GraphNode node;
        IInputPort input;
        if (nested)
        {
            var pen = new FactoryNode<Pen>();
            brush = new SolidColorBrush();
            pen.Object.Value.Brush.Value = brush;
            node = pen;
            input = Find(node, brush.Opacity);
        }
        else
        {
            var factory = new FactoryNode<SolidColorBrush>();
            brush = factory.Object.Value;
            node = factory;
            input = (IInputPort)node.Items.Single(p => p.Name.Value == nameof(Brush.Opacity));
        }
        var originalExpression = Expression.Create<float>("75");
        brush.Opacity.Expression = originalExpression;
        graph.Nodes.Add(node);
        var output = Source(graph, 25f);
        using var history = new HistoryHarness(graph);

        var connection = graph.Connect(input, output);
        history.History.Commit("Connect");
        graph.Disconnect(connection);
        history.History.Commit("Disconnect");
        Assert.That(
            brush.Opacity.Expression,
            Is.SameAs(originalExpression),
            "Disconnecting gives the replaced expression back."
        );

        var editedExpression = Expression.Create<float>("30");
        brush.Opacity.Expression = editedExpression;
        history.History.Commit("Edit expression");
        Assert.That(history.History.UndoCount, Is.EqualTo(3));

        Assert.That(history.History.Undo(), Is.True);
        Assert.That(
            brush.Opacity.Expression,
            Is.SameAs(originalExpression),
            "Undo must restore the state after disconnection."
        );
        Assert.That(graph.AllConnections, Is.Empty);
        Assert.That(history.History.HasPendingOperations, Is.False);

        Assert.That(history.History.Redo(), Is.True);
        Assert.That(brush.Opacity.Expression, Is.SameAs(editedExpression));
        Assert.That(history.History.UndoCount, Is.EqualTo(3));
        Assert.That(history.History.HasPendingOperations, Is.False);
    }

    [Test]
    public void ReplacingObjectRebindsMatchingPropertiesAndReleasesOldObject()
    {
        var graph = new GraphModel();
        var node = new FactoryNode<Pen>();
        var oldBrush = new SolidColorBrush();
        node.Object.Value.Brush.Value = oldBrush;
        graph.Nodes.Add(node);
        INestedInputPort port = Find(node, oldBrush.Color);
        var connection = graph.Connect(port, Source(graph, Colors.Red));
        var replacement = new SolidColorBrush();

        node.Object.Value.Brush.Value = replacement;
        Evaluate(graph);

        Assert.Multiple(() =>
        {
            Assert.That(Find(node, replacement.Color), Is.SameAs(port));
            Assert.That(port.Connection.Value.Value, Is.SameAs(connection));
            Assert.That(replacement.Color.Evaluate(CompositionContext.Default), Is.EqualTo(Colors.Red));
            Assert.That(oldBrush.Color.Expression, Is.Null);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ReplacementAndNullChangesRestorePortsAndValuesOnUndo(bool setNull)
    {
        var graph = new GraphModel();
        var node = new FactoryNode<Pen>();
        var original = new SolidColorBrush();
        node.Object.Value.Brush.Value = original;
        graph.Nodes.Add(node);
        var port = Find(node, original.Color);
        var connection = graph.Connect(port, Source(graph, Colors.Red));
        using var history = new HistoryHarness(graph);
        var replacement = setNull ? null : new SolidColorBrush();

        node.Object.Value.Brush.Value = replacement;
        history.History.Commit("Replace brush");
        Assert.That(history.History.UndoCount, Is.EqualTo(1));
        Assert.That(original.Color.Expression, Is.Null);
        if (setNull)
            Assert.That(graph.AllConnections, Is.Empty);
        else
            Assert.That(Find(node, replacement!.Color), Is.SameAs(port));

        history.History.Undo();
        Evaluate(graph);
        Assert.That(node.Object.Value.Brush.Value, Is.SameAs(original));
        Assert.That(Find(node, original.Color), Is.SameAs(port));
        Assert.That(graph.AllConnections.Single(), Is.SameAs(connection));
        Assert.That(original.Color.Evaluate(CompositionContext.Default), Is.EqualTo(Colors.Red));

        history.History.Redo();
        Evaluate(graph);
        Assert.That(node.Object.Value.Brush.Value, Is.SameAs(replacement));
        Assert.That(original.Color.Expression, Is.Null);
        if (setNull)
            Assert.That(graph.AllConnections, Is.Empty);
        else
            Assert.That(replacement!.Color.Evaluate(CompositionContext.Default), Is.EqualTo(Colors.Red));
    }

    [Test]
    public void NestedObjectInputConflictsOnlyWithItsDescendants()
    {
        var graph = new GraphModel();
        var node = new GeometryShapeNode();
        var pen = new Pen();
        var brush = new SolidColorBrush();
        pen.Brush.Value = brush;
        node.Pen.Property!.SetValue(pen);
        graph.Nodes.Add(node);
        graph.Connect(Find(node, brush.Color), Source(graph, Colors.Red));

        Assert.That(node.CanConnectInput(Find(node, pen.Brush)), Is.False);
        Assert.That(node.CanConnectInput(Find(node, pen.Thickness)), Is.True);
        Assert.That(node.CanConnectInput(Find(node, brush.Opacity)), Is.True);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void AliasedPropertiesRejectASecondConnectionAndKeepTheFirst(bool penFirst)
    {
        var graph = new GraphModel();
        var node = new GeometryShapeNode();
        var brush = new SolidColorBrush();
        var pen = new Pen();
        pen.Brush.Value = brush;
        node.Fill.Property!.SetValue(brush);
        node.Pen.Property!.SetValue(pen);
        graph.Nodes.Add(node);
        var fillColor = node.NestedInputPorts.Single(p =>
            p.RootMember.Id == node.Fill.Id.Value && ReferenceEquals(p.Property!.GetEngineProperty(), brush.Color)
        );
        var penColor = node.NestedInputPorts.Single(p =>
            p.RootMember.Id == node.Pen.Id.Value && ReferenceEquals(p.Property!.GetEngineProperty(), brush.Color)
        );
        var first = penFirst ? penColor : fillColor;
        var second = penFirst ? fillColor : penColor;
        var red = Source(graph, Colors.Red);
        var blue = Source(graph, Colors.Blue);
        var connection = graph.Connect(first, red);

        Assert.That(node.CanConnectInput(second), Is.False);
        Assert.Throws<InvalidOperationException>(() => graph.Connect(second, blue));
        Evaluate(graph);
        Assert.That(graph.AllConnections.Single(), Is.SameAs(connection));
        Assert.That(brush.Color.Evaluate(CompositionContext.Default), Is.EqualTo(Colors.Red));
        Assert.That(connection.Status.Value, Is.EqualTo(ConnectionStatus.Success));

        graph.Disconnect(connection);
        Assert.That(node.CanConnectInput(second), Is.True);
        graph.Connect(second, blue);
        Evaluate(graph);
        Assert.That(brush.Color.Evaluate(CompositionContext.Default), Is.EqualTo(Colors.Blue));
    }

    [TestCase(false, "flat")]
    [TestCase(true, "flat")]
    [TestCase(false, "nested")]
    [TestCase(true, "nested")]
    [TestCase(false, "siblings")]
    [TestCase(true, "siblings")]
    public void AliasedPropertiesOnDifferentNodesRejectASecondConnection(bool reverse, string layout)
    {
        var graph = new GraphModel();
        GraphModel AddGroup(GraphModel parent)
        {
            var group = new GroupNode();
            parent.Nodes.Add(group);
            return group.Group.Value;
        }
        GraphModel firstGraph = layout == "siblings" ? AddGroup(graph) : graph;
        GraphModel secondGraph = layout == "flat" ? graph : AddGroup(AddGroup(graph));
        var first = new GeometryShapeNode();
        var second = new GeometryShapeNode();
        var brush = new SolidColorBrush();
        first.Fill.Property!.SetValue(brush);
        second.Fill.Property!.SetValue(brush);
        firstGraph.Nodes.Add(first);
        secondGraph.Nodes.Add(second);
        if (reverse)
        {
            (first, second) = (second, first);
            (firstGraph, secondGraph) = (secondGraph, firstGraph);
        }
        var firstPort = Find(first, brush.Color);
        var secondPort = Find(second, brush.Color);
        var red = Source(firstGraph, Colors.Red);
        var blue = Source(secondGraph, Colors.Blue);
        Assert.That(second.CanConnectInput(secondPort), Is.True);
        var connection = firstGraph.Connect(firstPort, red);

        Assert.That(second.CanConnectInput(secondPort), Is.False);
        Assert.Throws<InvalidOperationException>(() => secondGraph.Connect(secondPort, blue));
        Assert.That(second.CanConnectInput(Find(second, brush.Opacity)), Is.True);
        Evaluate(graph);
        Assert.That(firstGraph.AllConnections.Single(), Is.SameAs(connection));
        Assert.That(connection.Status.Value, Is.EqualTo(ConnectionStatus.Success));
        Assert.That(brush.Color.Evaluate(CompositionContext.Default), Is.EqualTo(Colors.Red));

        firstGraph.Disconnect(connection);
        Assert.That(second.CanConnectInput(secondPort), Is.True);
        secondGraph.Connect(secondPort, blue);
        Evaluate(graph);
        Assert.That(first.CanConnectInput(firstPort), Is.False);
        Assert.That(brush.Color.Evaluate(CompositionContext.Default), Is.EqualTo(Colors.Blue));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void GroupAliasesRecoverAfterDisconnectingEitherWriter(bool disconnectOuter)
    {
        var graph = new GraphModel();
        var group = new GroupNode();
        var outer = new GeometryShapeNode();
        var inner = new GeometryShapeNode();
        var shared = new SolidColorBrush();
        var separate = new SolidColorBrush();
        outer.Fill.Property!.SetValue(shared);
        inner.Fill.Property!.SetValue(separate);
        graph.Nodes.AddRange([outer, group]);
        group.Group.Value.Nodes.Add(inner);
        var outerPort = Find(outer, shared.Color);
        var innerPort = Find(inner, separate.Color);
        var outerConnection = graph.Connect(outerPort, Source(graph, Colors.Red));
        var innerConnection = group.Group.Value.Connect(innerPort, Source(group.Group.Value, Colors.Blue));
        Evaluate(graph);

        inner.Fill.Property.SetValue(shared);
        Assert.That(outer.CanConnectInput(outerPort), Is.False);
        Assert.That(inner.CanConnectInput(innerPort), Is.False);
        if (disconnectOuter)
            graph.Disconnect(outerConnection);
        else
            group.Group.Value.Disconnect(innerConnection);
        Evaluate(graph);

        Assert.That(
            (disconnectOuter ? innerConnection : outerConnection).Status.Value,
            Is.EqualTo(ConnectionStatus.Success)
        );
        Assert.That(
            shared.Color.Evaluate(CompositionContext.Default),
            Is.EqualTo(disconnectOuter ? Colors.Blue : Colors.Red)
        );
    }

    [TestCase(false)]
    [TestCase(true)]
    public void RebindingConnectedPathsToTheSamePropertyCanRecoverWithoutLosingConnections(bool differentNodes)
    {
        var graph = new GraphModel();
        var node = new GeometryShapeNode();
        var fillBrush = new SolidColorBrush();
        var penBrush = new SolidColorBrush();
        var pen = new Pen();
        pen.Brush.Value = penBrush;
        node.Fill.Property!.SetValue(fillBrush);
        node.Pen.Property!.SetValue(pen);
        graph.Nodes.Add(node);
        var otherNode = new GeometryShapeNode();
        if (differentNodes)
        {
            otherNode.Fill.Property!.SetValue(penBrush);
            graph.Nodes.Add(otherNode);
        }
        graph.Connect(Find(node, fillBrush.Color), Source(graph, Colors.Red));
        var penConnection = graph.Connect(
            Find(differentNodes ? otherNode : node, penBrush.Color),
            Source(graph, Colors.Blue)
        );
        Evaluate(graph);
        using var history = new HistoryHarness(graph);

        if (differentNodes)
            otherNode.Fill.Property!.SetValue(fillBrush);
        else
            pen.Brush.Value = fillBrush;
        history.History.Commit("Share brush");
        Evaluate(graph);

        Assert.That(graph.AllConnections, Has.Count.EqualTo(2));
        Assert.That(graph.AllConnections.Select(c => c.Status.Value), Is.All.EqualTo(ConnectionStatus.Error));

        Assert.That(history.History.Undo(), Is.True);
        Evaluate(graph);
        Assert.That(graph.AllConnections.Select(c => c.Status.Value), Is.All.EqualTo(ConnectionStatus.Success));
        Assert.That(fillBrush.Color.Evaluate(CompositionContext.Default), Is.EqualTo(Colors.Red));
        Assert.That(penBrush.Color.Evaluate(CompositionContext.Default), Is.EqualTo(Colors.Blue));

        Assert.That(history.History.Redo(), Is.True);
        Evaluate(graph);
        Assert.That(graph.AllConnections.Select(c => c.Status.Value), Is.All.EqualTo(ConnectionStatus.Error));
        graph.Disconnect(penConnection);
        Evaluate(graph);
        Assert.That(graph.AllConnections.Single().Status.Value, Is.EqualTo(ConnectionStatus.Success));
        Assert.That(fillBrush.Color.Evaluate(CompositionContext.Default), Is.EqualTo(Colors.Red));
    }

    [Test]
    public void InsertingListItemWithSamePropertyNamesDoesNotChangeExistingBindings()
    {
        var graph = new GraphModel();
        var node = new FactoryNode<TransformGroup>();
        var original = new TranslateTransform();
        node.Object.Value.Children.Add(original);
        graph.Nodes.Add(node);
        var port = Find(node, original.X);
        graph.Connect(port, Source(graph, 42f));

        var inserted = new TranslateTransform();
        node.Object.Value.Children.Insert(0, inserted);
        Evaluate(graph);

        Assert.That(Find(node, original.X), Is.SameAs(port));
        Assert.That(Find(node, inserted.X).Id.Value, Is.Not.EqualTo(port.Id.Value));
        Assert.That(original.X.Evaluate(CompositionContext.Default), Is.EqualTo(42f));
        Assert.That(inserted.X.Evaluate(CompositionContext.Default), Is.Zero);
    }

    [Test]
    public void NumericListsAndStructureComponentsAreNotExpandedIntoPorts()
    {
        var node = new GeometryShapeNode();
        var pen = new Pen();
        pen.DashArray.Value = [1f, 2f];
        node.Pen.Property!.SetValue(pen);

        Assert.That(node.NestedInputPorts.Any(p => p.PropertyPath.Any(s => s.StartsWith("i:"))), Is.False);
        Assert.That(node.NestedInputPorts.All(p => p.PropertyPath.Count == 1), Is.True);
    }

    [Test]
    public void ListPropertyWithoutExpressionSupportOnlyExposesItsElementsProperties()
    {
        var graph = new GraphModel();
        var node = new FactoryNode<TransformGroup>();
        var item = new TranslateTransform();
        node.Object.Value.Children.Add(item);
        graph.Nodes.Add(node);
        var listPort = (IInputPort)node.Items.Single(p => p.Name.Value == nameof(TransformGroup.Children));
        var source = Source(graph, node.Object.Value.Children.Value);

        Assert.That(node.CanConnectInput(listPort), Is.False);
        Assert.That(node.CanConnectInput(Find(node, item.X)), Is.True);
        Assert.Throws<InvalidOperationException>(() => graph.Connect(listPort, source));
        Assert.That(graph.AllConnections, Is.Empty);
    }

    [Test]
    public void GroupInputsKeepTheirRootIndicesWhenNestedPortsArePresent()
    {
        var graph = new GraphModel();
        using SceneHistoryHarness scene = AttachToScene(graph, "nested-group-inputs");
        var group = new GroupNode();
        graph.Nodes.Add(group);
        var input = new GroupInput();
        var output = new GroupOutput();
        var factory = new FactoryNode<Pen>();
        var brush = new SolidColorBrush();
        factory.Object.Value.Brush.Value = brush;
        group.Group.Value.Nodes.Add(input);
        group.Group.Value.Nodes.Add(output);
        group.Group.Value.Nodes.Add(factory);
        input.AddNodePort((IInputPort)factory.Items.Single(p => p.Name.Value == "Brush"), out _);
        output.AddNodePort((IOutputPort)factory.Items.Single(p => p.Name.Value == "Output"), out _);
        var roots = group.Items.ToArray();
        graph.Connect(Find(group, brush.Opacity), Source(graph, 25f));

        Evaluate(graph);

        Assert.That(group.Items, Is.EqualTo(roots));
        Assert.That(group.EnumerateMembers().Take(roots.Length), Is.EqualTo(roots));
        Assert.That(
            factory
                .Object.Value.Brush.Evaluate(CompositionContext.Default)!
                .Opacity.Evaluate(CompositionContext.Default),
            Is.EqualTo(25f)
        );
        Assert.That(graph.AllConnections.Single().Status.Value, Is.EqualTo(ConnectionStatus.Success));
    }

    [Test]
    public void DifferentBrushTypePreservesCommonPropertiesAndDisconnectsRemovedOnes()
    {
        var graph = new GraphModel();
        var node = new FactoryNode<Pen>();
        var brush = new SolidColorBrush();
        node.Object.Value.Brush.Value = brush;
        graph.Nodes.Add(node);
        var opacity = Find(node, brush.Opacity);
        graph.Connect(opacity, Source(graph, 25f));
        graph.Connect(Find(node, brush.Color), Source(graph, Colors.Red));

        var gradient = new LinearGradientBrush();
        node.Object.Value.Brush.Value = gradient;
        Evaluate(graph);

        Assert.That(Find(node, gradient.Opacity), Is.SameAs(opacity));
        Assert.That(gradient.Opacity.Evaluate(CompositionContext.Default), Is.EqualTo(25f));
        Assert.That(graph.AllConnections, Has.Count.EqualTo(1));
        Assert.That(brush.Color.Expression, Is.Null);
    }

    [Test]
    public void ListMoveKeepsConnectionOnItsObjectAndDeletionCanBeUndone()
    {
        var graph = new GraphModel();
        var node = new FactoryNode<TransformGroup>();
        var first = new TranslateTransform();
        var second = new TranslateTransform();
        node.Object.Value.Children.Add(first);
        node.Object.Value.Children.Add(second);
        graph.Nodes.Add(node);
        INestedInputPort port = Find(node, first.X);
        var connection = graph.Connect(port, Source(graph, 42f));
        using var history = new HistoryHarness(graph);

        node.Object.Value.Children.Move(0, 1);
        history.History.Commit("Move");
        Evaluate(graph);
        Assert.That(Find(node, first.X), Is.SameAs(port));
        Assert.That(first.X.Evaluate(CompositionContext.Default), Is.EqualTo(42f));
        Assert.That(second.X.Evaluate(CompositionContext.Default), Is.Zero);

        node.Object.Value.Children.Remove(first);
        history.History.Commit("Remove");
        Assert.That(graph.AllConnections, Is.Empty);
        Assert.That(first.X.Expression, Is.Null);

        history.History.Undo();
        Evaluate(graph);
        Assert.That(Find(node, first.X), Is.SameAs(port));
        Assert.That(graph.AllConnections.Single(), Is.SameAs(connection));
        Assert.That(first.X.Evaluate(CompositionContext.Default), Is.EqualTo(42f));

        history.History.Redo();
        Assert.That(graph.AllConnections, Is.Empty);
        Assert.That(node.NestedInputPorts.Any(p => p.Id.Value == port.Id.Value), Is.False);
    }

    [Test]
    public void ReplacingListItemDoesNotTransferItsConnection()
    {
        var graph = new GraphModel();
        var node = new FactoryNode<TransformGroup>();
        var first = new TranslateTransform();
        node.Object.Value.Children.Add(first);
        graph.Nodes.Add(node);
        var oldPort = Find(node, first.X);
        graph.Connect(oldPort, Source(graph, 42f));
        var replacement = new TranslateTransform();

        node.Object.Value.Children[0] = replacement;

        Assert.That(graph.AllConnections, Is.Empty);
        Assert.That(Find(node, replacement.X).Id.Value, Is.Not.EqualTo(oldPort.Id.Value));
        Assert.That(first.X.Expression, Is.Null);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void SaveAndReloadRestoresNestedConnections(bool list)
    {
        var graph = new GraphModel();
        GraphNode node;
        IProperty target;
        if (list)
        {
            var group = new FactoryNode<TransformGroup>();
            var transform = new TranslateTransform();
            group.Object.Value.Children.Add(transform);
            node = group;
            target = transform.X;
        }
        else
        {
            var pen = new FactoryNode<Pen>();
            var brush = new SolidColorBrush();
            pen.Object.Value.Brush.Value = brush;
            node = pen;
            target = brush.Opacity;
        }
        graph.Nodes.Add(node);
        var port = Find(node, target);
        graph.Connect(port, Source(graph, 42f));

        var json = CoreSerializer.SerializeToJsonObject(graph);
        var restored = (GraphModel)CoreSerializer.DeserializeFromJsonObject(json, typeof(GraphModel));
        Evaluate(restored);

        var restoredPort = (INestedInputPort)restored.FindNodePort(port.Id.Value)!;
        Assert.That(restoredPort, Is.Not.Null);
        var restoredProperty = (IExpressionProperty<float>)restoredPort.Property!.GetEngineProperty()!;
        Assert.That(restoredProperty.Expression, Is.InstanceOf<NodePortExpression<float>>());
        Assert.That(restoredProperty.Evaluate(CompositionContext.Default), Is.EqualTo(42f));
        Assert.That(restored.AllConnections.Single().Status.Value, Is.EqualTo(ConnectionStatus.Success));
    }

    [Test]
    public void ConnectionOverAnExpressionAndKeyFrames_SavesTheSameJsonAndGivesEachBack()
    {
        var graph = new GraphModel();
        var node = new FactoryNode<TransformGroup>();
        var transform = new TranslateTransform();
        transform.X.SetKeyFrameAnimation(TestAnimations.Linear(0f, 100f, MediaTime.FromSeconds(1)));
        transform.X.Expression = Expression.Create<float>("7");
        node.Object.Value.Children.Add(transform);
        graph.Nodes.Add(node);
        var port = Find(node, transform.X);
        graph.Connect(port, Source(graph, 42f));
        Evaluate(graph);

        var json = CoreSerializer.SerializeToJsonObject(graph);
        var restored = (GraphModel)CoreSerializer.DeserializeFromJsonObject(json, typeof(GraphModel));
        Evaluate(restored);
        var x =
            (IExpressionProperty<float>)
                ((INestedInputPort)restored.FindNodePort(port.Id.Value)!).Property!.GetEngineProperty()!;
        var context = new CompositionContext(MediaTime.FromSeconds(0.5));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(CoreSerializer.SerializeToJsonObject(restored).ToJsonString(), Is.EqualTo(json.ToJsonString()));
            Assert.That(x.Evaluate(context), Is.EqualTo(42f));
            Assert.That(x.Expression, Is.InstanceOf<NodePortExpression<float>>());
            Assert.That(x.Expression!.Replaced!.ExpressionString, Is.EqualTo("7"));
            Assert.That(x.Expression.Replaced.Replaced, Is.SameAs(x.GetKeyFrameAnimation()).And.Not.Null);
        }

        restored.Disconnect(restored.AllConnections.Single());
        Assert.That(x.Evaluate(context), Is.EqualTo(7f));
        x.Expression = null;
        Assert.That(x.Evaluate(context), Is.EqualTo(50f).Within(1e-4f));
    }

    [Test]
    public void Connection_over_component_tracks_round_trips_and_restores_them_on_disconnect()
    {
        var graph = new GraphModel();
        var node = new FactoryNode<Pen>();
        var brush = new SolidColorBrush();
        node.Object.Value.Brush.Value = brush;
        graph.Nodes.Add(node);
        var split = ComponentAnimations.Separate(brush.Color);
        var red = (IProperty<byte>)split.Components.Single(p => p.Name == "R");
        red.SetKeyFrameAnimation(TestAnimations.Linear((byte)0, (byte)255, MediaTime.FromSeconds(2)));
        var port = Find(node, brush.Color);
        graph.Connect(port, Source(graph, Colors.Blue));
        Evaluate(graph);

        var json = CoreSerializer.SerializeToJsonObject(graph);
        var restored = (GraphModel)CoreSerializer.DeserializeFromJsonObject(json, typeof(GraphModel));
        Evaluate(restored);
        var color =
            (IExpressionProperty<Color>)
                ((INestedInputPort)restored.FindNodePort(port.Id.Value)!).Property!.GetEngineProperty()!;
        Assert.That(CoreSerializer.SerializeToJsonObject(restored).ToJsonString(), Is.EqualTo(json.ToJsonString()));
        Assert.That(color.Evaluate(CompositionContext.Default), Is.EqualTo(Colors.Blue));
        Assert.That(
            color.Expression!.Replaced,
            Is.SameAs(color.GetPropertyAnimation()).And.InstanceOf<IComponentAnimation>()
        );
        restored.Disconnect(restored.AllConnections.Single());
        Assert.That(color.HasExpression, Is.False);
        Assert.That(color.Evaluate(CompositionContext.Default), Is.EqualTo(Colors.Cyan));
        Assert.That(color.Evaluate(new EvaluationContext(MediaTime.FromSeconds(2))), Is.EqualTo(Colors.White));
    }

    [Test]
    public void MissingBrushPreservesConnectionsThroughSaveRepairAndUndo()
    {
        var graph = new GraphModel();
        var node = new FactoryNode<Pen>();
        var brush = new SolidColorBrush();
        node.Object.Value.Brush.Value = brush;
        graph.Nodes.Add(node);
        var originalPort = Find(node, brush.Color);
        var originalConnection = graph.Connect(originalPort, Source(graph, Colors.Red));
        var json = CoreSerializer.SerializeToJsonObject(graph);
        var brushJson = json["Nodes"]![0]!["Object"]!["Brush"]!.AsObject();
        string savedType = brushJson["$type"]!.GetValue<string>();
        brushJson["$type"] = "[Beutl.Engine]Beutl.Media:MissingBrush";

        var restored = (GraphModel)CoreSerializer.DeserializeFromJsonObject(json, typeof(GraphModel));
        Evaluate(restored);
        Assert.That(restored.AllConnections.Single().Id.Value, Is.EqualTo(originalConnection.Id.Value));
        Assert.That(restored.FindNodePort(originalPort.Id.Value), Is.Not.Null);

        restored = (GraphModel)
            CoreSerializer.DeserializeFromJsonObject(
                CoreSerializer.SerializeToJsonObject(restored),
                typeof(GraphModel)
            );
        Evaluate(restored);
        var restoredNode = (FactoryNode<Pen>)restored.Nodes[0];
        var fallback = (FallbackBrush)restoredNode.Object.Value.Brush.Value!;
        var port = (INestedInputPort)restored.FindNodePort(originalPort.Id.Value)!;
        var connection = restored.AllConnections.Single();
        Assert.Multiple(() =>
        {
            Assert.That(port.Property, Is.Null);
            Assert.That(port.Connection.Value.Value, Is.SameAs(connection));
            Assert.That(connection.Id.Value, Is.EqualTo(originalConnection.Id.Value));
            Assert.That(connection.Status.Value, Is.EqualTo(ConnectionStatus.Error));
            Assert.That(restoredNode.CanConnectInput(port), Is.False);
        });

        var repairJson = fallback.Json!.DeepClone().AsObject();
        repairJson["$type"] = savedType;
        var repaired = (SolidColorBrush)CoreSerializer.DeserializeFromJsonObject(repairJson, typeof(Brush));
        using var history = new HistoryHarness(restored);
        var recorded = new List<ChangeOperation>();
        using var subscription = history.Observer.Operations.Subscribe(operation =>
        {
            if (!HistoryReplay.IsActive)
                recorded.Add(operation);
        });
        restoredNode.Object.Value.Brush.Value = repaired;
        history.History.Commit("Repair brush");
        Evaluate(restored);
        Assert.That(Find(restoredNode, repaired.Color), Is.SameAs(port));
        Assert.That(repaired.Color.Evaluate(CompositionContext.Default), Is.EqualTo(Colors.Red));
        Assert.That(connection.Status.Value, Is.EqualTo(ConnectionStatus.Success));

        Assert.That(history.History.Undo(), Is.True);
        Evaluate(restored);
        Assert.That(restoredNode.Object.Value.Brush.Value, Is.SameAs(fallback));
        Assert.That(port.Property, Is.Null);
        Assert.That(repaired.Color.Expression, Is.Null);
        Assert.That(restored.AllConnections.Single(), Is.SameAs(connection));
        Assert.That(connection.Status.Value, Is.EqualTo(ConnectionStatus.Error));

        Assert.That(history.History.Redo(), Is.True);
        Evaluate(restored);
        Assert.That(Find(restoredNode, repaired.Color), Is.SameAs(port));
        Assert.That(repaired.Color.Evaluate(CompositionContext.Default), Is.EqualTo(Colors.Red));
        Assert.That(restored.AllConnections.Single(), Is.SameAs(connection));
        Assert.That(recorded, Has.Count.EqualTo(1), "Repairing and rebinding must only record the brush replacement.");
    }

    [TestCase(false)]
    [TestCase(true)]
    public void MissingListElementKeepsItsSerializedIdentityUntilRepaired(bool unpopulatedFallback)
    {
        var graph = new GraphModel();
        var node = new FactoryNode<TransformGroup>();
        var transform = new TranslateTransform();
        node.Object.Value.Children.AddRange([transform, new TranslateTransform()]);
        graph.Nodes.Add(node);
        var port = Find(node, transform.X);
        var connection = graph.Connect(port, Source(graph, 42f));
        var json = CoreSerializer.SerializeToJsonObject(graph);
        var transformJson = json["Nodes"]![0]!["Object"]!["Children"]![0]!.AsObject();
        string savedType = transformJson["$type"]!.GetValue<string>();
        transformJson["$type"] = "[Beutl.Engine]Beutl.Graphics.Transformation:MissingTransform";

        if (unpopulatedFallback)
        {
            // Deserialization exceptions retain the JSON without populating the fallback object.
            var fallback = new FallbackTransform { Json = transformJson.DeepClone().AsObject() };
            Assert.That(fallback.Id.Value, Is.Not.EqualTo(transform.Id.Value));
            node.Object.Value.Children[0] = fallback;
        }
        else
        {
            graph = (GraphModel)CoreSerializer.DeserializeFromJsonObject(json, typeof(GraphModel));
            node = (FactoryNode<TransformGroup>)graph.Nodes[0];
        }
        Evaluate(graph);
        Assert.That(graph.AllConnections.Single().Id.Value, Is.EqualTo(connection.Id.Value));
        Assert.That(((INestedInputPort)graph.FindNodePort(port.Id.Value)!).Property, Is.Null);

        node.Object.Value.Children.Move(0, 1);
        graph = (GraphModel)
            CoreSerializer.DeserializeFromJsonObject(CoreSerializer.SerializeToJsonObject(graph), typeof(GraphModel));
        Evaluate(graph);
        node = (FactoryNode<TransformGroup>)graph.Nodes[0];
        var retainedPort = (INestedInputPort)graph.FindNodePort(port.Id.Value)!;
        var repairJson = ((IFallback)node.Object.Value.Children[1]).Json!.DeepClone().AsObject();
        repairJson["$type"] = savedType;
        var repaired = (TranslateTransform)CoreSerializer.DeserializeFromJsonObject(repairJson, typeof(Transform));
        node.Object.Value.Children[1] = repaired;
        Evaluate(graph);

        Assert.That(Find(node, repaired.X), Is.SameAs(retainedPort));
        Assert.That(graph.AllConnections.Single().Id.Value, Is.EqualTo(connection.Id.Value));
        Assert.That(repaired.X.Evaluate(CompositionContext.Default), Is.EqualTo(42f));
        Assert.That(
            ((TranslateTransform)node.Object.Value.Children[0]).X.Evaluate(CompositionContext.Default),
            Is.Zero
        );
        Assert.That(graph.AllConnections.Single().Status.Value, Is.EqualTo(ConnectionStatus.Success));
    }

    [Test]
    public void BulkListChangesPublishOnePortCollectionAndTopologyUpdate()
    {
        var node = new FactoryNode<TransformGroup>();
        int collectionChanges = 0;
        int bindingChanges = 0;
        int topologyChanges = 0;
        NotifyCollectionChangedAction? action = null;
        node.NestedInputPorts.CollectionChanged += (_, e) =>
        {
            collectionChanges++;
            action = e.Action;
        };
        node.NestedInputPortsChanged += (_, _) => bindingChanges++;
        node.TopologyChanged += (_, _) => topologyChanges++;
        var transforms = Enumerable.Range(0, 800).Select(i => (Transform)new TranslateTransform(i, 0)).ToArray();

        node.Object.Value.Children.AddRange(transforms);

        Assert.That(node.NestedInputPorts, Has.Count.EqualTo(1600));
        Assert.That(collectionChanges, Is.EqualTo(1));
        Assert.That(bindingChanges, Is.EqualTo(1));
        Assert.That(topologyChanges, Is.EqualTo(1));
        Assert.That(action, Is.EqualTo(NotifyCollectionChangedAction.Add));

        node.Object.Value.Children.Clear();

        Assert.That(node.NestedInputPorts, Is.Empty);
        Assert.That(collectionChanges, Is.EqualTo(2));
        Assert.That(bindingChanges, Is.EqualTo(2));
        Assert.That(topologyChanges, Is.EqualTo(2));
        Assert.That(action, Is.EqualTo(NotifyCollectionChangedAction.Remove));
    }

    [Test]
    public void BulkDeletionAndUndoRestoreOriginalPortsAndConnections()
    {
        var graph = new GraphModel();
        var node = new FactoryNode<TransformGroup>();
        var first = new TranslateTransform();
        var second = new TranslateTransform();
        var third = new TranslateTransform();
        node.Object.Value.Children.AddRange([first, second, third]);
        graph.Nodes.Add(node);
        var firstConnection = graph.Connect(Find(node, first.X), Source(graph, 42f));
        var thirdConnection = graph.Connect(Find(node, third.X), Source(graph, 73f));
        var originalPorts = node.NestedInputPorts.ToArray();
        // The deleted elements occupy separate ranges in the stable port collection.
        node.Object.Value.Children.Move(1, 2);
        using var history = new HistoryHarness(graph);

        node.Object.Value.Children.RemoveRange(0, 2);
        history.History.Commit("Remove transforms");
        Assert.That(history.History.UndoCount, Is.EqualTo(1));
        Assert.That(graph.AllConnections, Is.Empty);
        Assert.That(node.NestedInputPorts, Has.Count.EqualTo(2));

        Assert.That(history.History.Undo(), Is.True);
        Evaluate(graph);
        Assert.That(node.Object.Value.Children, Is.EqualTo(new[] { first, third, second }));
        Assert.That(node.NestedInputPorts, Is.EqualTo(originalPorts));
        Assert.That(graph.AllConnections, Is.EquivalentTo(new[] { firstConnection, thirdConnection }));
        Assert.That(first.X.Evaluate(CompositionContext.Default), Is.EqualTo(42f));
        Assert.That(third.X.Evaluate(CompositionContext.Default), Is.EqualTo(73f));

        Assert.That(history.History.Redo(), Is.True);
        Assert.That(node.Object.Value.Children, Is.EqualTo(new[] { second }));
        Assert.That(graph.AllConnections, Is.Empty);
        Assert.That(first.X.Expression, Is.Null);
        Assert.That(third.X.Expression, Is.Null);
    }

    [Test]
    public void LegacyGraphWithoutNestedPortDataBuildsPortsOnLoad()
    {
        var node = new FactoryNode<Pen>();
        node.Object.Value.Brush.Value = new SolidColorBrush();
        var json = CoreSerializer.SerializeToJsonObject(node);
        json.Remove(nameof(GraphNode.NestedInputPorts));

        var restored = (FactoryNode<Pen>)CoreSerializer.DeserializeFromJsonObject(json, typeof(GraphNode));

        Assert.That(Find(restored, ((SolidColorBrush)restored.Object.Value.Brush.Value!).Color), Is.Not.Null);
    }

    [Test]
    public void SavingAnUnchangedNodeDoesNotInvalidateItsTopology()
    {
        var node = new FactoryNode<Pen>();
        node.Object.Value.Brush.Value = new SolidColorBrush();
        int changes = 0;
        node.TopologyChanged += (_, _) => changes++;

        CoreSerializer.SerializeToJsonObject(node);

        Assert.That(changes, Is.Zero);
    }

    [Test]
    public void RemovingNodeDisconnectsItsNestedInputsAndUndoRestoresThem()
    {
        var graph = new GraphModel();
        var node = new FactoryNode<Pen>();
        var brush = new SolidColorBrush();
        node.Object.Value.Brush.Value = brush;
        graph.Nodes.Add(node);
        var connection = graph.Connect(Find(node, brush.Color), Source(graph, Colors.Red));
        using var history = new HistoryHarness(graph);
        var service = new NodeGraphMutationService(history.History);

        service.RemoveNode(graph, node);
        Assert.That(graph.AllConnections, Is.Empty);
        history.History.Undo();
        Evaluate(graph);

        Assert.That(graph.AllConnections.Single(), Is.SameAs(connection));
        Assert.That(brush.Color.Evaluate(CompositionContext.Default), Is.EqualTo(Colors.Red));
    }
}
