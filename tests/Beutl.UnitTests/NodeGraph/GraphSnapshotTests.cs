using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Proxy;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Composition;
using Beutl.NodeGraph.Nodes;
using Beutl.NodeGraph.Nodes.Group;
using Beutl.NodeGraph.Nodes.Shaders;
using Beutl.UnitTests.TestInfrastructure;
using static Beutl.UnitTests.NodeGraph.NodeGraphTestHelpers;

namespace Beutl.UnitTests.NodeGraph;

[TestFixture]
public sealed class GraphSnapshotTests
{
    [TestCase("animation")]
    [TestCase("expression")]
    [TestCase("alias")]
    public void InvalidNestedEdgesDoNotBlockOtherwiseAcyclicNodes(string invalidation)
    {
        var model = new GraphModel();
        var factory = new FactoryNode<SnapshotBrushHolder>();
        var brush = new SolidColorBrush();
        factory.Object.Value.Brush.Value = brush;
        var probe = new NestedCycleProbeNode();
        model.Nodes.AddRange([factory, probe]);
        var nested = Find(factory, brush.Opacity);
        var invalid = model.Connect(nested, probe.Output);
        var valid = model.Connect(probe.Input, (IOutputPort)factory.Items.Single(p => p.Name.Value == "Output"));
        Action invalidate;
        Action restore;
        if (invalidation == "alias")
        {
            var other = new FactoryNode<Pen>();
            var otherBrush = new SolidColorBrush();
            other.Object.Value.Brush.Value = otherBrush;
            model.Nodes.Add(other);
            model.Connect(Find(other, otherBrush.Opacity), Source(model, 0f, "Opacity"));
            invalidate = () => other.Object.Value.Brush.Value = brush;
            restore = () => other.Object.Value.Brush.Value = otherBrush;
        }
        else if (invalidation == "expression")
        {
            invalidate = () => factory.Object.Value.Brush.Expression = new ConstantExpression<Brush?>(new SolidColorBrush());
            restore = () => factory.Object.Value.Brush.Expression = null;
        }
        else
        {
            var animation = new KeyFrameAnimation<Brush?>();
            animation.KeyFrames.Add(new KeyFrame<Brush?> { Value = { Value = new SolidColorBrush() } });
            invalidate = () => factory.Object.Value.Brush.SetKeyFrameAnimation(animation);
            restore = () => factory.Object.Value.Brush.SetKeyFrameAnimation(null);
        }
        using var snapshot = new GraphSnapshot();
        snapshot.Build(model, CompositionContext.Default);
        snapshot.Evaluate(CompositionContext.Default);
        Assert.That(probe.EvaluationCount, Is.Zero, "A valid cycle must still be blocked.");

        invalidate();
        Assert.That(factory.CanConnectInput(nested), Is.False);
        snapshot.MarkDirty();
        snapshot.Build(model, CompositionContext.Default);
        snapshot.Evaluate(CompositionContext.Default);

        Assert.Multiple(() =>
        {
            Assert.That(nested.Connection.Value.Value, Is.SameAs(invalid));
            Assert.That(invalid.Status.Value, Is.EqualTo(ConnectionStatus.Error));
            Assert.That(valid.Status.Value, Is.EqualTo(ConnectionStatus.Success));
            Assert.That(probe.EvaluationCount, Is.EqualTo(1));
            Assert.That(probe.LastInput, Is.SameAs(factory.Object.Value));
        });

        restore();
        Assert.That(factory.CanConnectInput(nested), Is.True);
        snapshot.MarkDirty();
        snapshot.Build(model, CompositionContext.Default);
        snapshot.Evaluate(CompositionContext.Default);
        Assert.That(probe.EvaluationCount, Is.EqualTo(1), "Restoring the edge must restore cycle detection.");
        Assert.That(invalid.Status.Value, Is.EqualTo(ConnectionStatus.Error));
        Assert.That(valid.Status.Value, Is.EqualTo(ConnectionStatus.Error));
    }

    [Test]
    public void GroupRebuildsNestedConnectionsAndRefreshesInputOutputSlotsWhileSnapshotIsAlive()
    {
        var graph = new GraphModel();
        using SceneHistoryHarness scene = AttachToScene(graph, "group-snapshot-update");
        var group = new GroupNode();
        var probe = new GroupPenProbeNode();
        graph.Nodes.Add(group);
        graph.Nodes.Add(probe);
        var input = new GroupInput();
        var output = new GroupOutput();
        var factory = new FactoryNode<Pen>();
        factory.Object.Value.Brush.Value = null;
        group.Group.Value.Nodes.AddRange([input, output, factory]);
        input.AddNodePort((IInputPort)factory.Items.Single(p => p.Name.Value == "Thickness"), out _);
        output.AddNodePort((IOutputPort)factory.Items.Single(p => p.Name.Value == "Output"), out _);
        group.Items.Single(p => p.Name.Value == "Thickness").Property!.SetValue(17f);
        graph.Connect(probe.Input, (IOutputPort)group.Items.Single(p => p.Name.Value == "Output"));
        using var snapshot = new GraphSnapshot();
        snapshot.Build(graph, CompositionContext.Default);
        snapshot.Evaluate(CompositionContext.Default);
        Assert.That(probe.LastThickness, Is.EqualTo(17f));

        var brush = new SolidColorBrush();
        factory.Object.Value.Brush.Value = brush;
        var source = new LayerInputNode();
        var value = new LayerInputNode.LayerInputPort<float>();
        value.SetupProperty("Opacity");
        value.Property!.SetValue(25f);
        source.Items.Add(value);
        // Both group I/O slot indices change when the new upstream node comes first.
        group.Group.Value.Nodes.Insert(0, source);
        var nested = Find(factory, brush.Opacity);
        var connection = group.Group.Value.Connect(nested, value);

        snapshot.Evaluate(CompositionContext.Default);

        Assert.Multiple(() =>
        {
            Assert.That(probe.LastThickness, Is.EqualTo(17f));
            Assert.That(probe.LastOpacity, Is.EqualTo(25f));
            Assert.That(connection.Status.Value, Is.EqualTo(ConnectionStatus.Success));
        });

        group.Group.Value.Disconnect(connection);
        brush.Opacity.Value = 80f;
        group.Group.Value.Nodes.Remove(source);
        snapshot.Evaluate(CompositionContext.Default);
        Assert.That(probe.LastThickness, Is.EqualTo(17f));
        Assert.That(probe.LastOpacity, Is.EqualTo(80f));
    }

    // The UI thread marks the snapshot dirty while the render thread may be building it.
    [Test]
    public void AChangeMadeDuringABuildIsBuiltNextTime()
    {
        var model = new GraphModel();
        var probe = new InitializeProbeNode();
        model.Nodes.Add(probe);
        using var snapshot = new GraphSnapshot();
        probe.Initializing = () =>
        {
            probe.Initializing = null;
            snapshot.MarkDirty();
        };

        snapshot.Build(model, CompositionContext.Default);
        snapshot.Build(model, CompositionContext.Default);
        Assert.That(probe.Initializations, Is.EqualTo(2));

        snapshot.Build(model, CompositionContext.Default);
        Assert.That(probe.Initializations, Is.EqualTo(2), "Without a change there is nothing to rebuild.");
    }

    [Test]
    public void CycleConnectionsAreMarkedAsErrors()
    {
        var model = new GraphModel();
        var first = new CountingPassThroughGraphNode();
        var second = new CountingPassThroughGraphNode();
        model.Nodes.Add(first);
        model.Nodes.Add(second);
        model.Connect(first.Input, second.Output);
        model.Connect(second.Input, first.Output);
        using var snapshot = new GraphSnapshot();
        snapshot.Build(model, CompositionContext.Default);
        Assert.That(model.AllConnections.Select(connection => connection.Status.Value), Is.All.EqualTo(ConnectionStatus.Error));
    }

    // Evaluation sets the status again on every pass, so a status change alone must not become an undo step.
    [Test]
    public void EvaluatedStatusAddsNoUndoEntry()
    {
        var model = new GraphModel();
        var factory = new FactoryNode<Pen>();
        model.Nodes.Add(factory);
        var value = Source(model, 17f);
        using var history = new HistoryHarness(model);
        var connection = model.Connect((IInputPort)factory.Items.Single(p => p.Name.Value == "Thickness"), value);
        history.History.Commit("Connect");

        Evaluate(model);
        history.History.Commit("After evaluation");

        Assert.That(connection.Status.Value, Is.EqualTo(ConnectionStatus.Success));
        Assert.That(history.History.UndoCount, Is.EqualTo(1));
        Assert.That(history.History.Undo(), Is.True);
        Assert.That(model.AllConnections, Is.Empty, "The first Undo removes the connection itself.");
    }

    // The UI thread owns Connection.Status, so evaluation on another thread posts the statuses that changed.
    [Test]
    public void EvaluationPostsChangedStatusesInsteadOfWritingThem()
    {
        var model = new GraphModel();
        var factory = new FactoryNode<Pen>();
        model.Nodes.Add(factory);
        var connection = model.Connect((IInputPort)factory.Items.Single(p => p.Name.Value == "Thickness"), Source(model, 17f));
        var posted = new List<Action>();
        GraphSnapshot.PostToDocumentThread = posted.Add;
        try
        {
            using var snapshot = new GraphSnapshot();
            snapshot.Build(model, CompositionContext.Default);
            snapshot.Evaluate(CompositionContext.Default);
            Assert.That(connection.Status.Value, Is.EqualTo(ConnectionStatus.Connected));
            Assert.That(posted, Has.Count.EqualTo(1));

            posted[0]();
            snapshot.Evaluate(CompositionContext.Default);

            Assert.That(connection.Status.Value, Is.EqualTo(ConnectionStatus.Success));
            Assert.That(posted, Has.Count.EqualTo(1), "An unchanged status is not posted again.");
        }
        finally
        {
            GraphSnapshot.PostToDocumentThread = null;
        }
    }

    [Test]
    public void APostedStatusLeavesAConnectionRemovedMeanwhileDisconnected()
    {
        var model = new GraphModel();
        var factory = new FactoryNode<Pen>();
        model.Nodes.Add(factory);
        var connection = model.Connect((IInputPort)factory.Items.Single(p => p.Name.Value == "Thickness"), Source(model, 17f));
        var posted = new List<Action>();
        GraphSnapshot.PostToDocumentThread = posted.Add;
        try
        {
            using var snapshot = new GraphSnapshot();
            snapshot.Build(model, CompositionContext.Default);
            snapshot.Evaluate(CompositionContext.Default);
            model.Disconnect(connection);
            posted.ForEach(write => write());
        }
        finally
        {
            GraphSnapshot.PostToDocumentThread = null;
        }

        Assert.That(connection.Status.Value, Is.EqualTo(ConnectionStatus.Disconnected));
    }

    [Test]
    public void BuildPostsExpressionUpdatesInsteadOfMutatingDocumentSynchronously()
    {
        var model = new GraphModel();
        var factory = new FactoryNode<Pen>();
        var brush = new SolidColorBrush { Opacity = { Value = 77f } };
        factory.Object.Value.Brush.Value = brush;
        model.Nodes.Add(factory);
        INestedInputPort opacityPort = factory.NestedInputPorts.Single(port => ReferenceEquals(port.Property?.GetEngineProperty(), brush.Opacity));
        model.Connect(opacityPort, Source(model, 12f));
        Assert.That(brush.Opacity.Expression, Is.InstanceOf<NodePortExpression<float>>());

        // Overriding Brush rejects the nested Opacity input; Build must marshal restoring the expression.
        factory.Object.Value.Brush.Expression = Expression.CreateReference<Brush>(Guid.NewGuid());
        var posted = new List<Action>();
        GraphSnapshot.PostToDocumentThread = posted.Add;
        try
        {
            using var snapshot = new GraphSnapshot();
            snapshot.Build(model, CompositionContext.Default);
            Assert.That(brush.Opacity.Expression, Is.InstanceOf<NodePortExpression<float>>());
            Assert.That(posted, Has.Count.GreaterThanOrEqualTo(1));

            posted.ForEach(write => write());
            Assert.That(brush.Opacity.Expression, Is.Null);
        }
        finally
        {
            GraphSnapshot.PostToDocumentThread = null;
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public void NestedInputRecoversExpressionAndValueWhenParentExpressionIsCleared(bool flushBeforeRecovery)
    {
        var model = new GraphModel();
        var factory = new FactoryNode<Pen>();
        var brush = new SolidColorBrush();
        factory.Object.Value.Brush.Value = brush;
        model.Nodes.Add(factory);
        var port = Find(factory, brush.Opacity);
        model.Connect(port, Source(model, 12f));

        var posted = new List<Action>();
        GraphSnapshot.PostToDocumentThread = posted.Add;
        try
        {
            using var snapshot = new GraphSnapshot();
            factory.Object.Value.Brush.Expression = Expression.CreateReference<Brush>(Guid.NewGuid());
            Assert.That(factory.CanConnectInput(port), Is.False);
            snapshot.Build(model, CompositionContext.Default);
            if (flushBeforeRecovery)
            {
                posted.ForEach(write => write());
                posted.Clear();
            }

            factory.Object.Value.Brush.Expression = null;
            Assert.That(factory.CanConnectInput(port), Is.True);
            snapshot.MarkDirty();
            snapshot.Build(model, CompositionContext.Default);
            snapshot.Evaluate(CompositionContext.Default);
            posted.ForEach(write => write());

            Assert.Multiple(() =>
            {
                Assert.That(brush.Opacity.Expression, Is.InstanceOf<NodePortExpression<float>>());
                Assert.That(((NodePortExpression<float>)brush.Opacity.Expression!).Value, Is.EqualTo(12f));
            });
        }
        finally
        {
            GraphSnapshot.PostToDocumentThread = null;
        }
    }

    [Test]
    public void EvaluationUsesPerSnapshotPortValuesWithoutMutatingSharedDocument()
    {
        var model = new GraphModel();
        var factory = new FactoryNode<Pen>();
        var probe = new GroupPenProbeNode();
        model.Nodes.Add(factory);
        model.Nodes.Add(probe);

        IOutputPort source = Source(model, 10f);
        var animation = new KeyFrameAnimation<float>
        {
            UseGlobalClock = { Value = true },
            KeyFrames =
            {
                new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(0) }, Value = { Value = 10f }, Easing = { Value = new LinearEasing() } },
                new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = 50f }, Easing = { Value = new LinearEasing() } }
            }
        };
        ((NodePropertyAdapter<float>)source.FindHierarchicalParent<GraphNode>()!.Items[0].Property!).Animation = animation;

        model.Connect((IInputPort)factory.Items.Single(p => p.Name.Value == "Thickness"), source);
        model.Connect(probe.Input, (IOutputPort)factory.Items.Single(p => p.Name.Value == "Output"));

        var posted = new List<Action>();
        GraphSnapshot.PostToDocumentThread = posted.Add;
        try
        {
            var documentExpr = (NodePortExpression<float>)factory.Object.Value.Thickness.Expression!;
            documentExpr.Value = 999f;

            using var firstSnapshot = new GraphSnapshot();
            using var secondSnapshot = new GraphSnapshot();
            var contextAt0 = new CompositionContext(MediaTime.FromSeconds(0)) { DisableResourceShare = true };
            var contextAt1 = new CompositionContext(MediaTime.FromSeconds(1)) { DisableResourceShare = true };

            firstSnapshot.Build(model, contextAt0);
            secondSnapshot.Build(model, contextAt1);

            firstSnapshot.Evaluate(contextAt0);
            Assert.That(probe.LastThickness, Is.EqualTo(10f).Within(0.01f));
            Assert.That(documentExpr.Value, Is.EqualTo(999f), "DisableResourceShare evaluation must not overwrite document expression state.");

            secondSnapshot.Evaluate(contextAt1);
            Assert.That(probe.LastThickness, Is.EqualTo(50f).Within(0.01f));
            Assert.That(documentExpr.Value, Is.EqualTo(999f));
        }
        finally
        {
            GraphSnapshot.PostToDocumentThread = null;
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public void GroupedFactoryObjectPropagatesWiredOverridesToOuterNode(bool disableResourceShare)
    {
        var graph = new GraphModel();
        using SceneHistoryHarness scene = AttachToScene(graph, "group-override-propagation");
        var group = new GroupNode();
        var probe = new GroupPenProbeNode();
        graph.Nodes.Add(group);
        graph.Nodes.Add(probe);

        var input = new GroupInput();
        var output = new GroupOutput();
        var factory = new FactoryNode<Pen>();
        var brush = new SolidColorBrush { Opacity = { Value = 80f } };
        factory.Object.Value.Brush.Value = brush;
        group.Group.Value.Nodes.AddRange([input, output, factory]);

        IOutputPort thicknessSource = Source(group.Group.Value, 10f, "Thickness");
        var animation = new KeyFrameAnimation<float>
        {
            UseGlobalClock = { Value = true },
            KeyFrames =
            {
                new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(0) }, Value = { Value = 10f }, Easing = { Value = new LinearEasing() } },
                new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = 50f }, Easing = { Value = new LinearEasing() } }
            }
        };
        ((NodePropertyAdapter<float>)thicknessSource.FindHierarchicalParent<GraphNode>()!.Items[0].Property!).Animation = animation;

        group.Group.Value.Connect((IInputPort)factory.Items.Single(p => p.Name.Value == "Thickness"), thicknessSource);
        group.Group.Value.Connect(Find(factory, brush.Opacity), Source(group.Group.Value, 35f, "Opacity"));
        output.AddNodePort((IOutputPort)factory.Items.Single(p => p.Name.Value == "Output"), out _);
        graph.Connect(probe.Input, (IOutputPort)group.Items.Single(p => p.Name.Value == "Output"));

        var posted = new List<Action>();
        GraphSnapshot.PostToDocumentThread = posted.Add;
        try
        {
            var thicknessExpr = (NodePortExpression<float>)factory.Object.Value.Thickness.Expression!;
            var opacityExpr = (NodePortExpression<float>)brush.Opacity.Expression!;
            thicknessExpr.Value = 999f;
            opacityExpr.Value = 888f;

            using var firstSnapshot = new GraphSnapshot();
            using var secondSnapshot = new GraphSnapshot();
            var contextAt0 = new CompositionContext(MediaTime.FromSeconds(0)) { DisableResourceShare = disableResourceShare };
            var contextAt1 = new CompositionContext(MediaTime.FromSeconds(1)) { DisableResourceShare = disableResourceShare };

            firstSnapshot.Build(graph, contextAt0);
            secondSnapshot.Build(graph, contextAt1);

            firstSnapshot.Evaluate(contextAt0);
            Assert.Multiple(() =>
            {
                Assert.That(probe.LastThickness, Is.EqualTo(10f).Within(0.01f));
                Assert.That(probe.LastOpacity, Is.EqualTo(35f).Within(0.01f));
                Assert.That(thicknessExpr.Value, Is.EqualTo(999f));
                Assert.That(opacityExpr.Value, Is.EqualTo(888f));
            });

            secondSnapshot.Evaluate(contextAt1);
            Assert.Multiple(() =>
            {
                Assert.That(probe.LastThickness, Is.EqualTo(50f).Within(0.01f));
                Assert.That(probe.LastOpacity, Is.EqualTo(35f).Within(0.01f));
                Assert.That(thicknessExpr.Value, Is.EqualTo(999f));
                Assert.That(opacityExpr.Value, Is.EqualTo(888f));
            });
        }
        finally
        {
            GraphSnapshot.PostToDocumentThread = null;
        }
    }

    [Test]
    public void ShaderLoopInheritsOuterPropertyOverridesWhileIsolatingSteps()
    {
        var graph = new GraphModel();
        using SceneHistoryHarness scene = AttachToScene(graph, "loop-override-inheritance");
        var outerFactory = new FactoryNode<Pen>();
        var loop = new ShaderRepeatNode();
        var outerProbe = new GroupPenProbeNode();
        graph.Nodes.AddRange([outerFactory, loop, outerProbe]);

        graph.Connect((IInputPort)outerFactory.Items.Single(p => p.Name.Value == "Thickness"), Source(graph, 24f, "OuterThickness"));
        loop.Count.Property!.SetValue(3);

        var loopInput = (ShaderLoopInput)loop.Group.Value.Input.Value!;
        var loopOutput = (ShaderLoopOutput)loop.Group.Value.Output.Value!;
        var loopInfo = loop.Group.Value.Nodes.OfType<ShaderLoopInfoNode>().Single();
        var innerFactory = new FactoryNode<Pen>();
        var loopProbe = new LoopPenProbeNode();
        loop.Group.Value.Nodes.AddRange([innerFactory, loopProbe]);

        loopInput.AddNodePort(loopProbe.OuterPen, out _);
        loop.Group.Value.Connect((IInputPort)innerFactory.Items.Single(p => p.Name.Value == "Thickness"), loopInfo.Index);
        loop.Group.Value.Connect(loopProbe.InnerPen, (IOutputPort)innerFactory.Items.Single(p => p.Name.Value == "Output"));
        loopOutput.AddNodePort((IOutputPort)innerFactory.Items.Single(p => p.Name.Value == "Output"), out _);

        IInputPort loopOuterPenInput = loop.Items.OfType<IInputPort>().Single(p => p.Name.Value == loopProbe.OuterPen.Name.Value);
        IOutputPort loopInnerPenOutput = loop.Items.OfType<IOutputPort>().Single(p => p.Name.Value == "Output");
        graph.Connect(loopOuterPenInput, (IOutputPort)outerFactory.Items.Single(p => p.Name.Value == "Output"));
        graph.Connect(outerProbe.Input, loopInnerPenOutput);

        var outerExpr = (NodePortExpression<float>)outerFactory.Object.Value.Thickness.Expression!;
        var innerExpr = (NodePortExpression<float>)innerFactory.Object.Value.Thickness.Expression!;
        outerExpr.Value = 999f;
        innerExpr.Value = 777f;

        using var snapshot = new GraphSnapshot();
        var context = new CompositionContext(MediaTime.Zero) { DisableResourceShare = true };
        snapshot.Build(graph, context);
        snapshot.Evaluate(context);

        Assert.Multiple(() =>
        {
            Assert.That(loopProbe.OuterThicknesses, Is.EqualTo(new float?[] { 24f, 24f, 24f }));
            Assert.That(loopProbe.InnerThicknesses, Is.EqualTo(new float?[] { 0f, 1f, 2f }));
            Assert.That(outerProbe.LastThickness, Is.EqualTo(2f));
            Assert.That(outerExpr.Value, Is.EqualTo(999f));
            Assert.That(innerExpr.Value, Is.EqualTo(777f));
        });
    }

    [TestCase(float.NaN)]
    [TestCase(float.PositiveInfinity)]
    [TestCase(float.NegativeInfinity)]
    public void NonFiniteWiredPortOverrideFallsBackAndReportsError(float invalidValue)
    {
        var model = new GraphModel();
        var factory = new FactoryNode<Pen>();
        factory.Object.Value.Thickness.Value = 13f;
        var probe = new GroupPenProbeNode();
        model.Nodes.AddRange([factory, probe]);

        IOutputPort source = Source(model, invalidValue, "Thickness");
        model.Connect((IInputPort)factory.Items.Single(p => p.Name.Value == "Thickness"), source);
        model.Connect(probe.Input, (IOutputPort)factory.Items.Single(p => p.Name.Value == "Output"));

        using var snapshot = new GraphSnapshot();
        var context = new CompositionContext(MediaTime.Zero) { DisableResourceShare = true };
        snapshot.Build(model, context);
        snapshot.Evaluate(context);

        Assert.Multiple(() =>
        {
            Assert.That(probe.LastThickness, Is.EqualTo(13f));
            Assert.That(factory.Object.Value.Thickness.ExpressionError, Does.Contain("finite number"));
        });

        source.FindHierarchicalParent<GraphNode>()!.Items[0].Property!.SetValue(27f);
        snapshot.Evaluate(context);

        Assert.Multiple(() =>
        {
            Assert.That(probe.LastThickness, Is.EqualTo(27f));
            Assert.That(factory.Object.Value.Thickness.ExpressionError, Is.Null);
        });
    }

    [Test]
    public void RapidDocumentPortValueUpdatesApplyLatestSampleWhenValueRevertsBeforeDispatch()
    {
        var model = new GraphModel();
        var factory = new FactoryNode<Pen>();
        model.Nodes.Add(factory);

        IOutputPort source = Source(model, 10f, "Thickness");
        var sourceProperty = source.FindHierarchicalParent<GraphNode>()!.Items[0].Property!;
        model.Connect((IInputPort)factory.Items.Single(p => p.Name.Value == "Thickness"), source);

        var posted = new List<Action>();
        GraphSnapshot.PostToDocumentThread = posted.Add;
        try
        {
            var documentExpr = (NodePortExpression<float>)factory.Object.Value.Thickness.Expression!;
            using var snapshot = new GraphSnapshot();
            snapshot.Build(model, CompositionContext.Default);

            // Seed cache at 10.
            snapshot.Evaluate(CompositionContext.Default);
            posted.ForEach(write => write());
            posted.Clear();
            Assert.That(documentExpr.Value, Is.EqualTo(10f));

            // Rapidly evaluate 20 then revert to 10 before the document-thread callback runs.
            sourceProperty.SetValue(20f);
            snapshot.Evaluate(CompositionContext.Default);
            Assert.That(posted, Has.Count.EqualTo(1));

            sourceProperty.SetValue(10f);
            snapshot.Evaluate(CompositionContext.Default);
            Assert.That(posted, Has.Count.EqualTo(1), "Pending update should coalesce into the already queued callback.");

            posted.ForEach(write => write());
            posted.Clear();
            Assert.That(documentExpr.Value, Is.EqualTo(10f), "Reverting to the previous value before dispatch must not leave the stale intermediate value.");

            // Subsequent change after flush must still queue and apply.
            sourceProperty.SetValue(30f);
            snapshot.Evaluate(CompositionContext.Default);
            Assert.That(posted, Has.Count.EqualTo(1));
            posted.ForEach(write => write());
            Assert.That(documentExpr.Value, Is.EqualTo(30f));
        }
        finally
        {
            GraphSnapshot.PostToDocumentThread = null;
        }
    }

    [Test]
    public void Evaluate_RefreshesRoutingFlagsWithoutRebuild()
    {
        var model = new GraphModel();
        var node = new ContextCaptureNode();
        model.Nodes.Add(node);
        using var snapshot = new GraphSnapshot();
        var firstContext = new CompositionContext(MediaTime.Zero)
        {
            DisableResourceShare = false,
            PreferProxy = true,
            PreferredProxyPreset = ProxyPreset.Half,
            TargetDomain = new Rect(0, 0, 1920, 1080),
        };
        var secondContext = new CompositionContext(MediaTime.FromSeconds(1))
        {
            DisableResourceShare = true,
            PreferProxy = false,
            PreferredProxyPreset = ProxyPreset.Eighth,
            TargetDomain = new Rect(0, 0, 1280, 720),
        };

        snapshot.Build(model, firstContext);
        snapshot.Evaluate(firstContext);
        snapshot.Evaluate(secondContext);

        Assert.Multiple(() =>
        {
            Assert.That(node.CapturedContexts, Has.Count.EqualTo(2));
            Assert.That(node.CapturedContexts[0].PreferProxy, Is.True);
            Assert.That(node.CapturedContexts[0].PreferredProxyPreset, Is.EqualTo(ProxyPreset.Half));
            Assert.That(node.CapturedContexts[1].DisableResourceShare, Is.True);
            Assert.That(node.CapturedContexts[1].PreferProxy, Is.False);
            Assert.That(node.CapturedContexts[1].PreferredProxyPreset, Is.EqualTo(ProxyPreset.Eighth));
            Assert.That(node.CapturedContexts[0].TargetDomain, Is.EqualTo(firstContext.TargetDomain));
            Assert.That(node.CapturedContexts[1].TargetDomain, Is.EqualTo(secondContext.TargetDomain));
        });
    }

    // The editor adds ports on its own thread, between a render thread's build and its evaluation. Three are more than
    // a loop has of its own.
    [Test]
    public void BoundaryPortsAddedAfterTheBuildLeaveTheOthersTheirValues([Values] bool loop, [Values] bool addOutput)
    {
        var model = new GraphModel();
        GroupNode group = loop ? new ShaderRepeatNode() : new GroupNode();
        model.Nodes.Add(group);
        // A group mirrors its inner ports only once it is attached.
        using SceneHistoryHarness scene = AttachToScene(model, "beutl-group-port");
        if (!loop)
        {
            group.Group.Value.Nodes.Add(new GroupInput());
            group.Group.Value.Nodes.Add(new GroupOutput());
        }

        GroupInput input = group.Group.Value.Input.Value!;
        GroupOutput output = group.Group.Value.Output.Value!;
        int first = input.Items.Count;
        for (int i = 0; i < 2; i++)
        {
            input.Items.Add(new GroupInput.GroupInputPort<float>());
            ((IInputPort)group.Items[output.Items.Count + first + i]).Property!.SetValue(i + 1f);
        }

        using var snapshot = new GraphSnapshot();
        snapshot.Build(model, CompositionContext.Default);

        for (int i = 0; i < 3; i++)
        {
            if (addOutput)
                output.Items.Add(new GroupOutput.GroupOutputPort<float>());
            else
                input.Items.Add(new GroupInput.GroupInputPort<float>());
        }

        snapshot.Evaluate(CompositionContext.Default);

        GraphSnapshot inner = ((GroupNode.Resource)snapshot.GetResource(0)!).InnerSnapshot!;
        int slot = inner.FindSlotIndex(input);
        Assert.That(new[] { inner.GetItemValue(slot, first)?.GetBoxed(), inner.GetItemValue(slot, first + 1)?.GetBoxed() },
            Is.EqualTo(new object[] { 1f, 2f }));
    }

    // A replay's passes run at their own times, so the time on screen has to travel apart from them.
    [TestCase(false)]
    [TestCase(true)]
    public void LoopPassesKeepTheDisplayedTime(bool replay)
    {
        var model = new GraphModel();
        ShaderLoopNode loop = replay ? new ShaderReplayNode() : new ShaderRepeatNode();
        model.Nodes.Add(loop);
        var probe = new ContextCaptureNode();
        loop.Group.Value.Nodes.Add(probe);
        using var snapshot = new GraphSnapshot();
        var context = new CompositionContext(MediaTime.FromSeconds(1)) { DisplayTime = MediaTime.FromSeconds(3) };

        snapshot.Build(model, context);
        snapshot.Evaluate(context);

        Assert.That(probe.CapturedContexts.Select(captured => captured.DisplayedTime),
            Is.Not.Empty.And.All.EqualTo(MediaTime.FromSeconds(3)));
    }
}

internal sealed partial class NestedCycleProbeNode : GraphNode
{
    public NestedCycleProbeNode()
    {
        Input = AddInput<SnapshotBrushHolder?>("Input");
        Output = AddOutput<float>("Opacity");
    }

    public InputPort<SnapshotBrushHolder?> Input { get; }
    public OutputPort<float> Output { get; }
    public int EvaluationCount { get; set; }
    public SnapshotBrushHolder? LastInput { get; set; }

    public partial class Resource
    {
        public override void Update(GraphCompositionContext context)
        {
            var node = RequireOriginal();
            node.EvaluationCount++;
            node.LastInput = Input;
            Output = 42f;
        }
    }
}

internal sealed partial class InitializeProbeNode : GraphNode
{
    public Action? Initializing { get; set; }

    public int Initializations { get; set; }

    public partial class Resource
    {
        public override void Initialize(GraphCompositionContext context)
        {
            InitializeProbeNode node = RequireOriginal();
            node.Initializations++;
            node.Initializing?.Invoke();
        }
    }
}

internal sealed partial class SnapshotBrushHolder : EngineObject
{
    public SnapshotBrushHolder() => ScanProperties<SnapshotBrushHolder>();

    public IExpressionProperty<Brush?> Brush { get; } = Property.CreateAnimatable<Brush?>();
}

internal sealed partial class GroupPenProbeNode : GraphNode
{
    public GroupPenProbeNode() => Input = AddInput<Pen?>("Input");

    public InputPort<Pen?> Input { get; }

    public float? LastThickness { get; set; }

    public float? LastOpacity { get; set; }

    public partial class Resource
    {
        public override void Update(GraphCompositionContext context)
        {
            var node = RequireOriginal();
            node.LastThickness = Input?.Thickness.Evaluate(context);
            node.LastOpacity = Input?.Brush.Evaluate(context)?.Opacity.Evaluate(context);
        }
    }
}

internal sealed partial class LoopPenProbeNode : GraphNode
{
    public LoopPenProbeNode()
    {
        OuterPen = AddInput<Pen?>("OuterPen");
        InnerPen = AddInput<Pen?>("InnerPen");
    }

    public InputPort<Pen?> OuterPen { get; }

    public InputPort<Pen?> InnerPen { get; }

    public List<float?> OuterThicknesses { get; } = [];

    public List<float?> InnerThicknesses { get; } = [];

    public partial class Resource
    {
        public override void Update(GraphCompositionContext context)
        {
            var node = RequireOriginal();
            node.OuterThicknesses.Add(OuterPen?.Thickness.Evaluate(context));
            node.InnerThicknesses.Add(InnerPen?.Thickness.Evaluate(context));
        }
    }
}

internal sealed partial class ContextCaptureNode : GraphNode
{
    public List<CapturedGraphContext> CapturedContexts { get; } = [];

    public partial class Resource
    {
        public override void Update(GraphCompositionContext context)
        {
            ContextCaptureNode node = RequireOriginal();
            node.CapturedContexts.Add(new CapturedGraphContext(
                context.DisableResourceShare,
                context.PreferProxy,
                context.PreferredProxyPreset,
                context.TargetDomain,
                context.DisplayedTime));
        }
    }
}

internal readonly record struct CapturedGraphContext(
    bool DisableResourceShare,
    bool PreferProxy,
    ProxyPreset PreferredProxyPreset,
    Rect? TargetDomain,
    MediaTime DisplayedTime);
