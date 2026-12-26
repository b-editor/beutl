using Avalonia.Controls;

namespace Beutl.Views.Export;

// The export button of the title bar, which also tells how far the running export is and what came of the last one.
internal sealed partial class ExportButton : UserControl
{
    public ExportButton()
    {
        InitializeComponent();
    }
}
