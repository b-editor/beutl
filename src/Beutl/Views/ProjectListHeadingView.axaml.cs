using Avalonia.Controls;

namespace Beutl.Views;

// The name of a computer, or of the cloud, above its projects (ProjectListHeading).
internal sealed partial class ProjectListHeadingView : UserControl
{
    public ProjectListHeadingView() => InitializeComponent();

    // Makes the row of a list a heading, or an entry again when the list uses it for one. A heading cannot be chosen, and has no menu.
    public static void Prepare(Control container, object? row)
    {
        bool isHeading = row is ViewModels.ProjectListHeading;
        container.Classes.Set("heading", isHeading);
        container.IsEnabled = !isHeading;
    }
}
