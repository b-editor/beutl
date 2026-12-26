using System.Collections.ObjectModel;
using Beutl.Editor.Components.OutputTab;
using Beutl.Editor.Components.OutputTab.ViewModels;

namespace Beutl.Editor.Components.AgentTab.ViewModels;

internal sealed partial class AgentTabViewModel
{
    private readonly RunningOutputRows _exports = new();

    // The exports that turns of this thread started, of whichever scene. Usually the turn ends long before its export does.
    // The last ones stay here until another starts, as the bar that shows them takes a moment to close.
    public ReadOnlyObservableCollection<RunningOutputViewModel> Exports => _exports.Items;

    public bool HasExports
    {
        get;
        private set => Set(ref field, value);
    }

    private void UpdateExports()
    {
        IRunningOutput[] exports = _controller is { } controller
            ? [.. _host.RunningOutputs.Value.Where(output => output.AgentThreadId == controller.ThreadId)]
            : [];
        if (exports.Length > 0)
            _exports.Show(exports);
        HasExports = exports.Length > 0;
    }
}
