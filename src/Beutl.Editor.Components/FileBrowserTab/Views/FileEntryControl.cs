using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Metadata;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Beutl.Editor.Components.FileBrowserTab.ViewModels;

namespace Beutl.Editor.Components.FileBrowserTab.Views;

// A file or a folder: a tile, a row, or a row of the places, as its theme says. What a click, a key or a drag does is up to
// the tab, which finds the entry below the pointer.
[TemplatePart("PART_AddButton", typeof(Button))]
[PseudoClasses(":selected", ":addable")]
internal sealed partial class FileEntryControl : TemplatedControl
{
    public static readonly RoutedEvent<RoutedEventArgs> AddRequestedEvent =
        RoutedEvent.Register<FileEntryControl, RoutedEventArgs>(nameof(AddRequested), RoutingStrategies.Bubble);

    private Button? _addButton;

    static FileEntryControl()
    {
        FocusableProperty.OverrideDefaultValue<FileEntryControl>(true);
        IsSelectedProperty.Changed.AddClassHandler<FileEntryControl>(
            (control, _) => control.PseudoClasses.Set(":selected", control.IsSelected));
    }

    // Raised by the button on the entry.
    public event EventHandler<RoutedEventArgs> AddRequested
    {
        add => AddHandler(AddRequestedEvent, value);
        remove => RemoveHandler(AddRequestedEvent, value);
    }

    [GeneratedStyledProperty]
    public partial bool IsSelected { get; set; }

    // How much room the icon of a folder has in a row. Without any it is not there.
    [GeneratedStyledProperty]
    public partial double IconWidth { get; set; }

    public FileSystemItemViewModel? Item => DataContext as FileSystemItemViewModel;

    private FileBrowserTabViewModel? Browser
        => this.FindLogicalAncestorOfType<FileBrowserTabView>()?.DataContext as FileBrowserTabViewModel;

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _addButton?.Click -= OnAddClick;
        _addButton = e.NameScope.Find<Button>("PART_AddButton");
        _addButton?.Click += OnAddClick;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (this.IsAttachedToVisualTree())
            ShowItem();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ShowItem();
    }

    private void ShowItem()
    {
        if (Item is not { } item) return;

        item.ShowDetails();
        AutomationProperties.SetName(this, item.Name.Value);
        FileBrowserTabViewModel? browser = Browser;
        IsSelected = browser?.SelectedItems.Contains(item) == true;
        PseudoClasses.Set(":addable", browser?.CanAdd(item) == true);
    }

    private void OnAddClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        RaiseEvent(new RoutedEventArgs(AddRequestedEvent));
    }
}
