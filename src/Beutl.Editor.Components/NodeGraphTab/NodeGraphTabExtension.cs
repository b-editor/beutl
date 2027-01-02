using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Threading;
using Beutl.Editor.Components.NodeGraphTab.ViewModels;
using Beutl.Editor.Components.NodeGraphTab.Views;
using FluentAvalonia.UI.Controls;
using FluentIconSource = FluentIcons.Avalonia.Fluent.FluentIconSource;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Editor.Components.NodeGraphTab;

public sealed class NodeGraphTabExtension : ToolTabExtension
{
    public static readonly NodeGraphTabExtension Instance = new();

    public override bool CanMultiple => true;

    public override string Name => "NodeGraphTab";

    public override string DisplayName => Strings.NodeGraph;

    public override DockAnchor DefaultAnchor => DockAnchor.Bottom;

    public override string? Header => Strings.NodeGraph;

    internal const string DeleteCommandId = "nodeGraph.delete";
    internal const string FitAllCommandId = "nodeGraph.fitAll";
    internal const string FitSelectionCommandId = "nodeGraph.fitSelection";
    internal const string RenameCommandId = "nodeGraph.rename";
    internal const string CutCommandId = "nodeGraph.cut";
    internal const string CopyCommandId = "nodeGraph.copy";
    internal const string PasteCommandId = "nodeGraph.paste";
    internal const string DuplicateCommandId = "nodeGraph.duplicate";

    public override IEnumerable<ContextCommandDefinition> ContextCommands =>
    [
        new ContextCommandDefinition<NodeGraphView>(DeleteCommandId, Strings.Delete, "",
            [new("Delete"), new("Delete", OSPlatform.OSX), new("Back", OSPlatform.OSX)])
        {
            CanExecuteOn = (view, execution) => execution.KeyEventArgs is not null
                ? !execution.IsFromTextInput
                : view.FindNodes(source: null).Any(node => node.Delete.CanExecute()),
            ExecuteOnAsync = (view, execution) =>
            {
                bool deleted = view.DeleteSelectedNodes(execution.KeyEventArgs?.Source);
                execution.KeyEventArgs?.Handled = deleted;
                return Task.CompletedTask;
            }
        },
        Fit(FitAllCommandId, Strings.GraphFitAll, "F", selection: false),
        Fit(FitSelectionCommandId, Strings.GraphFitSelection, "Shift+F", selection: true),
        new ContextCommandDefinition<NodeGraphView>(RenameCommandId, Strings.Rename, "", [new("F2")])
        {
            CanExecuteOn = (view, execution) => !execution.IsFromTextInput && view.FindNodeToRename(execution.KeyEventArgs?.Source) is not null,
            ExecuteOnAsync = (view, execution) =>
            {
                if (view.FindNodeToRename(execution.KeyEventArgs?.Source) is not { } node) return Task.CompletedTask;

                if (execution.KeyEventArgs is not null) node.StartRename();
                // The palette gives the focus back as it closes, which would take it from the box for the name.
                else Dispatcher.UIThread.Post(node.StartRename, DispatcherPriority.ContextIdle);
                return Task.CompletedTask;
            }
        },
        Nodes(CutCommandId, Strings.Cut, "X", (view, nodes) => view.CutNodesAsync(nodes), edits: true),
        Nodes(CopyCommandId, Strings.Copy, "C", (view, nodes) => view.CopyNodesAsync(nodes), edits: false),
        new ContextCommandDefinition<NodeGraphView>(PasteCommandId, Strings.Paste, "", WithCommand("V"))
        {
            CanExecuteOn = (view, execution) => !execution.IsFromTextInput && view.CanEditNodes,
            ExecuteOnAsync = (view, _) => view.PasteNodesAsync(atPointer: false)
        },
        Nodes(DuplicateCommandId, Strings.Duplicate, "D", (view, nodes) =>
        {
            view.DuplicateNodes(nodes);
            return Task.CompletedTask;
        }, edits: true)
    ];

    private static ContextCommandKeyGesture[] WithCommand(string key) => [new($"Ctrl+{key}"), new($"Cmd+{key}", OSPlatform.OSX)];

    // For the selected nodes, or the one whose header has the focus.
    private static ContextCommandDefinition<NodeGraphView> Nodes(
        string id, string name, string key, Func<NodeGraphView, GraphNodeViewModel[], Task> run, bool edits)
        => new(id, name, "", WithCommand(key))
        {
            CanExecuteOn = (view, execution) => !execution.IsFromTextInput
                && (!edits || view.CanEditNodes) && view.FindNodes(execution.KeyEventArgs?.Source).Length > 0,
            ExecuteOnAsync = (view, execution) => run(view, view.FindNodes(execution.KeyEventArgs?.Source))
        };

    private static ContextCommandDefinition<NodeGraphView> Fit(string id, string name, string gesture, bool selection)
        => new(id, name, "", [new(gesture)])
        {
            CanExecuteOn = (view, execution) => !execution.IsFromTextInput && view.CanFit(selection),
            ExecuteOnAsync = (view, _) =>
            {
                view.Fit(selection);
                return Task.CompletedTask;
            }
        };

    public override FAIconSource? GetIcon()
    {
        return new FluentIconSource { Icon = Icon.Flow };
    }

    public override bool TryCreateContent(IEditorContext editorContext, [NotNullWhen(true)] out Control? control)
    {
        control = new NodeGraphTabView();
        return true;
    }

    public override bool TryCreateContext(IEditorContext editorContext, [NotNullWhen(true)] out IToolContext? context)
    {
        context = new NodeGraphTabViewModel(editorContext);
        return true;
    }
}
