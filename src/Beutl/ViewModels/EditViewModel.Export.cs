using Beutl.Services.OtherComputers;
using Beutl.ViewModels.Export;

namespace Beutl.ViewModels;

public partial class EditViewModel : IExportEditor
{
    private ExportPanelViewModel? _exportPanel;

    // What the export button of the title bar opens for this scene.
    internal ExportPanelViewModel ExportPanel
    {
        get
        {
            if (_exportPanel is null)
            {
                _exportPanel = new ExportPanelViewModel(this);
                _exportPanel.DisposeWith(_disposables);
            }

            return _exportPanel;
        }
    }
}
