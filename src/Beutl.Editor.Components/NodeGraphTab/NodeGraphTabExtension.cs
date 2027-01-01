using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Avalonia.Controls;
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

    public override IEnumerable<ContextCommandDefinition> ContextCommands =>
    [
        new ContextCommandDefinition<NodeGraphView>(DeleteCommandId, Strings.Delete, "",
            [new("Delete"), new("Delete", OSPlatform.OSX), new("Back", OSPlatform.OSX)])
        {
            CanExecuteOn = (_, execution) => execution.KeyEventArgs is not null && !execution.IsFromTextInput,
            ExecuteOnAsync = (view, execution) =>
            {
                var key = execution.KeyEventArgs!;
                key.Handled = view.DeleteSelectedNodes(key.Source);
                return Task.CompletedTask;
            }
        },
        Fit(FitAllCommandId, Strings.GraphFitAll, "F", selection: false),
        Fit(FitSelectionCommandId, Strings.GraphFitSelection, "Shift+F", selection: true),
        new ContextCommandDefinition<NodeGraphView>(RenameCommandId, Strings.Rename, "", [new("F2")])
        {
            CanExecuteOn = (view, execution) => execution is { KeyEventArgs: { } key, IsFromTextInput: false } && view.FindNodeToRename(key.Source) is not null,
            ExecuteOnAsync = (view, execution) =>
            {
                view.FindNodeToRename(execution.KeyEventArgs!.Source)?.StartRename();
                return Task.CompletedTask;
            }
        }
    ];

    private static ContextCommandDefinition<NodeGraphView> Fit(string id, string name, string gesture, bool selection)
        => new(id, name, "", [new(gesture)])
        {
            CanExecuteOn = (view, execution) => execution.KeyEventArgs is not null && !execution.IsFromTextInput && view.CanFit(selection),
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
