using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Metadata;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.VisualTree;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Components.FileBrowserTab.ViewModels;

namespace Beutl.Editor.Components.FileBrowserTab.Views;

// A file or a folder: a tile, a row, or a row of the places, as its theme says. What a click, a key or a drag does is up to
// the tab, which finds the entry below the pointer.
[TemplatePart("PART_AddButton", typeof(Button))]
[TemplatePart("PART_ListenButton", typeof(Button))]
[TemplatePart("PART_Bars", typeof(SoundBars))]
[TemplatePart("PART_ScrubArea", typeof(Control))]
[TemplatePart("PART_ScrubLine", typeof(Control))]
[TemplatePart("PART_Range", typeof(FileRangeLine))]
[PseudoClasses(":selected", ":addable", ":used", ":missing", ":sound", ":heard", ":scrubbed")]
internal sealed partial class FileEntryControl : TemplatedControl
{
    public static readonly RoutedEvent<RoutedEventArgs> AddRequestedEvent =
        RoutedEvent.Register<FileEntryControl, RoutedEventArgs>(nameof(AddRequested), RoutingStrategies.Bubble);

    private Button? _addButton;
    private Button? _listenButton;
    private SoundBars? _bars;
    // Only a tile has these: in a row the picture is too small to go through.
    private Control? _scrubArea;
    private Control? _scrubLine;
    private FileRangeLine? _range;
    private FileBrowserTabViewModel? _scrubbed;
    private ISoundFilePlayback? _playback;
    private bool _followsPlayback;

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
        _listenButton?.Click -= OnListenClick;
        _listenButton = e.NameScope.Find<Button>("PART_ListenButton");
        _listenButton?.Click += OnListenClick;
        _bars = e.NameScope.Find<SoundBars>("PART_Bars");
        _scrubArea = e.NameScope.Find<Control>("PART_ScrubArea");
        _scrubLine = e.NameScope.Find<Control>("PART_ScrubLine");
        _range = e.NameScope.Find<FileRangeLine>("PART_Range");
        if (_range != null && Item is { } shown)
            _range.Range = Browser?.GetVideoRange(shown);
        ShowPlayback();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        StopScrubbing();
        if (this.IsAttachedToVisualTree())
            ShowItem();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ShowItem();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        StopScrubbing();
    }

    private void ShowItem()
    {
        if (Item is not { } item) return;

        item.ShowDetails();
        AutomationProperties.SetName(this, item.Name.Value);
        IsSelected = Browser?.SelectedItems.Contains(item) == true;
        ShowUse();
        ShowPlayback();
    }

    // Whether the project uses the file, and whether the file is there, which both can change while it is shown.
    internal void ShowUse()
    {
        if (Item is not { } item) return;

        FileBrowserTabViewModel? browser = Browser;
        bool isMissing = item.IsMissing.Value;
        bool isUsed = browser?.IsUsed(item) == true;
        PseudoClasses.Set(":addable", browser?.CanAdd(item) == true);
        PseudoClasses.Set(":sound", browser?.CanListen(item) == true);
        PseudoClasses.Set(":missing", isMissing);
        PseudoClasses.Set(":used", isUsed);
        _range?.Range = browser?.GetVideoRange(item);
        AutomationProperties.SetItemStatus(this, isMissing ? MissingMediaStrings.Missing : isUsed ? Strings.FileBrowser_InUse : null);
    }

    // Whether the file is heard, and how much of it has been.
    internal void ShowPlayback()
    {
        _playback = Item is { } item ? Browser?.GetPlayback(item) : null;
        PseudoClasses.Set(":heard", _playback != null);
        string action = _playback != null ? Strings.Stop : Strings.FileBrowser_Listen;
        if (_listenButton is { } button)
        {
            AutomationProperties.SetName(button, action);
            ToolTip.SetTip(button, action);
        }

        _bars?.Progress = _playback?.Progress;
        FollowPlayback();
    }

    private void FollowPlayback()
    {
        if (_followsPlayback || _playback is null || TopLevel.GetTopLevel(this) is not { } topLevel) return;

        _followsPlayback = true;
        topLevel.RequestAnimationFrame(_ =>
        {
            _followsPlayback = false;
            _bars?.Progress = _playback?.Progress;
            FollowPlayback();
        });
    }

    private void OnListenClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (Item is { } item)
            Browser?.ToggleListening(item);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_scrubArea is not { } area || _scrubLine is not { } line || Item is not { IsFile: true, Kind: FileKind.Video } item) return;

        // Neither while the file is dragged, nor by a finger, which does not go over anything without a press.
        Point point = e.GetPosition(area);
        if (e.Pointer.Type == PointerType.Touch || e.GetCurrentPoint(this).Properties.IsLeftButtonPressed
            || !new Rect(area.Bounds.Size).Contains(point))
        {
            StopScrubbing();
            return;
        }

        line.RenderTransform = new TranslateTransform(Math.Clamp(point.X - 0.5, 0, area.Bounds.Width - 1), 0);
        PseudoClasses.Set(":scrubbed", true);
        _scrubbed = Browser;
        _scrubbed?.Scrub(item, point.X / area.Bounds.Width);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        StopScrubbing();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        StopScrubbing();
    }

    private void StopScrubbing()
    {
        PseudoClasses.Set(":scrubbed", false);
        _scrubbed?.StopScrubbing();
        _scrubbed = null;
    }

    private void OnAddClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        RaiseEvent(new RoutedEventArgs(AddRequestedEvent));
    }
}
