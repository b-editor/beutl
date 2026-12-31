using Avalonia;
using Avalonia.Controls;
using Beutl.Editor.Components.Helpers;
using Beutl.ViewModels;

namespace Beutl.Views;

// How a project is on the computers that share it (ProjectSyncLine), below its name in a list.
internal sealed partial class ProjectSyncLineView : UserControl
{
    public ProjectSyncLineView()
    {
        InitializeComponent();
        HighContrastClass.Follow(this);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        // The tooltip can be another one while the text stays the same.
        InvalidateArrange();
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Size arranged = base.ArrangeOverride(finalSize);
        var line = DataContext as ProjectSyncLine;
        bool isCut = text.Children.OfType<TextBlock>().Any(part => part.TextLayout.TextLines.Any(row => row.HasCollapsed));
        ToolTip.SetTip(this, !isCut ? line?.Detail : line?.Detail is { } detail ? $"{line.Text}\n{detail}" : line?.Text);
        return arranged;
    }
}
