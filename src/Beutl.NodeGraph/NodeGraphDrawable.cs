using System.ComponentModel.DataAnnotations;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Language;
using Beutl.NodeGraph.Composition;

namespace Beutl.NodeGraph;

[Display(Name = nameof(GraphicsStrings.NodeGraphDrawable), ResourceType = typeof(GraphicsStrings))]
[SuppressResourceClassGeneration]
public sealed partial class NodeGraphDrawable : Drawable, INodeGraphHost
{
    public NodeGraphDrawable()
    {
        ScanProperties<NodeGraphDrawable>();
        HideProperties(Transform, AlignmentX, AlignmentY, TransformOrigin, FilterEffect, BlendMode, Opacity);
        Model.Value = new GraphModel();
    }

    [Display(Name = nameof(Strings.NodeGraph), ResourceType = typeof(Strings))]
    [SettingKind(SettingKind.Content)]
    public IExpressionProperty<GraphModel?> Model { get; } = Property.CreateExpression<GraphModel?>();

    public override Resource ToResource(CompositionContext context)
    {
        bool versionBumped = false;
        var resource = new Resource();
        resource.Reconcile(this, context, ref versionBumped);
        return resource;
    }

    public new sealed class Resource : Drawable.Resource
    {
        private readonly GraphSnapshot _snapshot = new();
        private GraphModel? _model;

        public List<RenderNode> OutputRenderNode { get; private set; } = [];

        // A graph drawable records its output directly in its parent's coordinates.
        internal override bool RecordsContentInParentSpace => true;

        protected override Size MeasureCore(Size availableSize) => availableSize;

        protected override void OnDraw(GraphicsContext2D context)
        {
        }

        protected override void RenderCore(GraphicsContext2D context)
        {
            if (GetOriginal() is { } graph)
                EffectEditingPlacement.ObserveGraphOutputs(graph, OutputRenderNode);

            foreach (var output in OutputRenderNode)
            {
                context.DrawNode(
                    output,
                    n => new ReferencesChildRenderNode(n),
                    (refNode, n) => refNode.Update(n));
            }
        }

        public override void Reconcile(EngineObject obj, CompositionContext context, ref bool versionBumped)
        {
            base.Reconcile(obj, context, ref versionBumped);
            OutputRenderNode.Clear();
            if (obj is NodeGraphDrawable drawable)
            {
                if (_model != drawable.Model.Value)
                {
                    _model?.TopologyChanged -= OnModelTopologyChanged;
                    _model = drawable.Model.Value;
                    _model?.TopologyChanged += OnModelTopologyChanged;
                    _snapshot.MarkDirty();
                }

                if (_model != null)
                {
                    _snapshot.Build(_model, context);

                    _snapshot.Evaluate(context);

                    _snapshot.CollectOutputRenderNodes(_model, OutputRenderNode);

                    Version++;
                    versionBumped = true;
                }
            }
            else
            {
                _model?.TopologyChanged -= OnModelTopologyChanged;
                _snapshot.MarkDirty();
            }

            CompleteReconciliation(context);
        }

        private void OnModelTopologyChanged(object? sender, EventArgs e)
        {
            _snapshot.MarkDirty();
        }

        protected override void Dispose(bool disposing)
        {
            _model?.TopologyChanged -= OnModelTopologyChanged;
            _model = null;
            if (disposing) _snapshot.Dispose();
            base.Dispose(disposing);
        }
    }
}
