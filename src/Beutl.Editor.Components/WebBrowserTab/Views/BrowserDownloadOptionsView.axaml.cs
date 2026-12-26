using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using Interaction = Avalonia.Xaml.Interactivity.Interaction;

namespace Beutl.Editor.Components.WebBrowserTab.Views;

internal partial class BrowserDownloadOptionsView : UserControl
{
    private static readonly ILogger s_logger = Log.CreateLogger<BrowserDownloadOptionsView>();

    private string? _customDirectory;
    private int _folderPickRequest;

    public BrowserDownloadOptionsView()
    {
        InitializeComponent();
        CustomDestination.IsCheckedChanged += OnCustomDestinationIsCheckedChanged;
    }

    public BrowserDownloadOptionsView(
        Uri uri,
        string? projectDirectory,
        string materialsDirectory,
        bool canImport,
        string? suggestedName = null
    )
        : this()
    {
        SourceUrl = uri.AbsoluteUri;
        SourceHost = uri.Host;
        FileName = string.IsNullOrWhiteSpace(suggestedName)
            ? Uri.UnescapeDataString(Path.GetFileName(uri.AbsolutePath))
            : suggestedName;
        if (string.IsNullOrWhiteSpace(FileName))
            FileName = uri.Host;
        ProjectDirectory = projectDirectory;
        MaterialsDirectory = materialsDirectory;
        CanImport = canImport;
        _customDirectory = RememberedCustomDirectory;
        DataContext = this;
        UpdateCustomLocationText();
        ProjectDestination.IsChecked = HasProject;
        MaterialsDestination.IsChecked = !HasProject;
        AddToTimelineCheckBox.IsChecked = canImport;
        Interaction
            .GetBehaviors(ConfirmDownloadButton)
            .Add(
                new BrowserDownloadDragBehavior
                {
                    // A custom destination with no folder picked cannot start a drag: there is nowhere to save to yet.
                    CreateDragData = () =>
                        SelectedDirectory is { } directory ? DragDataFactory?.Invoke(directory) : null,
                }
            );
    }

    public string SourceUrl { get; } = string.Empty;
    public string SourceHost { get; } = string.Empty;
    public string FileName { get; } = string.Empty;
    public string? ProjectDirectory { get; }
    public string ProjectLocation => ProjectDirectory ?? "—";
    public string MaterialsDirectory { get; } = string.Empty;
    public bool HasProject => ProjectDirectory != null;
    public bool CanImport { get; }
    public string DestinationGroup { get; } = Guid.NewGuid().ToString("N");

    public string? CustomDirectory
    {
        get => _customDirectory;
        private set
        {
            if (_customDirectory == value)
                return;
            _customDirectory = value;
            UpdateCustomLocationText();
        }
    }

    public string CustomLocation => CustomDirectory ?? Strings.BrowserDownloadCustomNotSelected;

    // Null only while the custom destination is chosen and no folder has been picked for it yet.
    internal string? SelectedDirectory
    {
        get
        {
            if (CustomDestination.IsChecked == true)
                return CustomDirectory;
            return HasProject && ProjectDestination.IsChecked == true ? ProjectDirectory! : MaterialsDirectory;
        }
    }

    // The last folder the user picked for a download. The choice itself is not remembered: a download still
    // defaults to the project or materials destination, and this only avoids picking the same folder again.
    // The remembered folder is process-wide, so tests save and restore it to stay independent of run order.
    internal static string? RememberedCustomDirectory { get; set; }

    internal bool AddToTimeline => CanImport && AddToTimelineCheckBox.IsChecked == true;

    // Returns the pending download to drag, or null when the drag must not start. Set by the browser tab before the
    // options are shown.
    internal Func<string, BrowserDownloadDragData?>? DragDataFactory { get; set; }

    // Replaced by tests to stand in for the platform folder picker.
    internal Func<Task<string?>>? FolderPicker { get; set; }
    internal event Action? Confirmed;
    internal event Action? Canceled;

    private void UpdateCustomLocationText()
    {
        CustomLocationText.Text = CustomLocation;
        ToolTip.SetTip(CustomLocationText, CustomLocation);
    }

    private void OnCustomDestinationIsCheckedChanged(object? sender, RoutedEventArgs e) =>
        BrowseCustomDestinationButton.IsEnabled = CustomDestination.IsChecked == true;

    private async void OnBrowseCustomDestinationClick(object? sender, RoutedEventArgs e)
    {
        CustomDestination.IsChecked = true;
        await PickCustomFolderAsync();
    }

    private async void OnConfirmClick(object? sender, RoutedEventArgs e)
    {
        // Choosing the custom destination without a folder asks for one first; canceling the picker
        // leaves the options open instead of saving anywhere the user did not choose. Only this click's own
        // pick confirms: a folder picked by a Browse click that superseded it does not confirm for it.
        if (SelectedDirectory == null && !await PickCustomFolderAsync())
            return;

        Confirmed?.Invoke();
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Canceled?.Invoke();

    // True only when this request is still the latest and picked a folder; callers that act on a pick
    // (confirmation) must not treat another request's folder, a cancel, or a failure as their own success.
    private async Task<bool> PickCustomFolderAsync()
    {
        // Picker requests can overlap (Browse clicked again while an earlier picker is still opening), and an
        // older request finishing later must not replace the folder a newer request picked.
        int request = ++_folderPickRequest;
        string? picked;
        try
        {
            picked = FolderPicker != null ? await FolderPicker() : await PickFolderAsync(this);
        }
        catch (Exception ex)
        {
            // The storage provider can fail to open the picker; the options stay open with nothing picked.
            if (request == _folderPickRequest)
                s_logger.LogWarning(ex, "Could not open the folder picker for the browser download destination.");
            return false;
        }

        if (request != _folderPickRequest)
            return false;
        if (string.IsNullOrWhiteSpace(picked))
            return false;
        CustomDirectory = picked;
        RememberedCustomDirectory = picked;
        return true;
    }

    // The folder picked on the window that holds host; the browser tab passes itself, as the options sit in a popup.
    internal static async Task<string?> PickFolderAsync(Control host)
    {
        if (TopLevel.GetTopLevel(host)?.StorageProvider is not { } storage)
            return null;

        IReadOnlyList<IStorageFolder> folders = await storage.OpenFolderPickerAsync(
            new FolderPickerOpenOptions { AllowMultiple = false, Title = Strings.BrowserDownloadDestination }
        );
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }
}
