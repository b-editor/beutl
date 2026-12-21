using Avalonia.Controls;
using Avalonia.Interactivity;
using Beutl.Editor.PropertyEditors;

namespace Beutl.Editor.Components.PropertyEditors.Views;

public partial class ListItemEditorHost : UserControl, IListItemEditor
{
    private bool _headerOverridden;

    public ListItemEditorHost()
    {
        InitializeComponent();
    }

    public Control? ReorderHandle => reorderHandle;

    public event EventHandler? DeleteRequested;

    public string? Header
    {
        get => headerText.Text;
        set
        {
            _headerOverridden = value is not null;
            headerText.Text = value ?? DataContextHeader();
        }
    }

    public void SetChild(Control control)
    {
        content.Content = control;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (!_headerOverridden)
        {
            headerText.Text = DataContextHeader();
        }
    }

    private string? DataContextHeader()
        => (DataContext as PropertyEditorViewModel)?.Header;

    private void DeleteClick(object? sender, RoutedEventArgs e)
    {
        DeleteRequested?.Invoke(this, EventArgs.Empty);
    }
}
