using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Beutl.Editor.PropertyEditors;

namespace Beutl.Editor.Components.PropertyEditors.Views;

public partial class ListItemEditorHost : UserControl, IListItemEditor, IListItemEditorHeader
{
    public static readonly StyledProperty<object?> MenuContentProperty = AvaloniaProperty.Register<
        ListItemEditorHost,
        object?
    >(nameof(MenuContent));

    private bool _headerOverridden;
    private INotifyPropertyChanged? _observedHeaderContext;

    public ListItemEditorHost()
    {
        InitializeComponent();
    }

    public Control? ReorderHandle => reorderHandle;

    public event EventHandler? DeleteRequested;

    public object? MenuContent
    {
        get => GetValue(MenuContentProperty);
        set => SetValue(MenuContentProperty, value);
    }

    public string? Header
    {
        get => headerText.Text;
        set
        {
            _headerOverridden = value is not null;
            headerText.Text = value ?? GetDataContextHeader();
        }
    }

    public void SetChild(Control control)
    {
        content.Content = control;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ObserveHeaderContext();
        UpdateHeaderFromDataContext();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        ObserveHeaderContext();
        UpdateHeaderFromDataContext();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        UnobserveHeaderContext();
        base.OnDetachedFromVisualTree(e);
    }

    private void ObserveHeaderContext()
    {
        if (ReferenceEquals(_observedHeaderContext, DataContext))
        {
            return;
        }

        UnobserveHeaderContext();
        if (DataContext is INotifyPropertyChanged notify)
        {
            _observedHeaderContext = notify;
            notify.PropertyChanged += OnHeaderContextPropertyChanged;
        }
    }

    private void UnobserveHeaderContext()
    {
        if (_observedHeaderContext is { } context)
        {
            context.PropertyChanged -= OnHeaderContextPropertyChanged;
            _observedHeaderContext = null;
        }
    }

    private void OnHeaderContextPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_headerOverridden && (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == "Header"))
        {
            headerText.Text = GetDataContextHeader();
        }
    }

    private void UpdateHeaderFromDataContext()
    {
        if (!_headerOverridden)
        {
            headerText.Text = GetDataContextHeader();
        }
    }

    private string? GetDataContextHeader()
    {
        if (DataContext is PropertyEditorViewModel viewModel)
        {
            return viewModel.Header;
        }

        if (DataContext is null)
        {
            return null;
        }

        object? value = DataContext.GetType().GetProperty("Header")?.GetValue(DataContext);
        return value?.ToString();
    }

    private void DeleteClick(object? sender, RoutedEventArgs e)
    {
        DeleteRequested?.Invoke(this, EventArgs.Empty);
    }
}
