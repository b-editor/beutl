using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.ViewModels;

public class TitleBreadcrumbBarViewModel
{
    private readonly MainViewModel _viewModel;
    private readonly EditorService _editorService;
    internal INotificationService Notifications => _editorService.AppServices.GetRequiredService<INotificationService>();

    public TitleBreadcrumbBarViewModel(MainViewModel viewModel, EditorService editorService)
    {
        _viewModel = viewModel;
        _editorService = editorService;
        FileName = _editorService.SelectedTabItem
            .Select(i =>
                i?.FileName ?? IsProjectOpened.Select(b => b ? MessageStrings.FileNotSelected : null))
            .Switch()
            .ToReadOnlyReactivePropertySlim();
        SceneWindowsVersion = _editorService.DetachedScenesChanged
            .Merge(_editorService.SelectedTabItem.Select(static _ => Unit.Default))
            .Scan(0, static (version, _) => version + 1)
            .ToReadOnlyReactivePropertySlim();
    }

    // Changes whenever a row's scene can go to a window of its own, or has gone, may have changed.
    public IReadOnlyReactiveProperty<int> SceneWindowsVersion { get; }

    internal bool CanOpenInOwnWindow(EditorTabItem tab) => _editorService.CanDetach(tab);

    internal bool IsInOwnWindow(EditorTabItem tab) => _editorService.IsDetached(tab);

    internal void OpenInOwnWindow(EditorTabItem tab) => _editorService.Detach(tab);

    // A scene picked in the list shows in the main window, or brings the window of its own to the front.
    internal void Show(EditorTabItem tab)
    {
        if (!_editorService.ShowDetached(tab))
            SelectedTabItem.Value = tab;
    }

    public IReadOnlyReactiveProperty<bool> IsProjectOpened => _viewModel.IsProjectOpened;

    internal IReadOnlyReactiveProperty<OtherProjectViewModel?> OtherProject => _viewModel.OtherProject;

    public ReadOnlyReactivePropertySlim<string?> ProjectName => _viewModel.NameOfOpenProject;

    public ReadOnlyReactivePropertySlim<string?> FileName { get; }

    public ICoreList<EditorTabItem> TabItems => _editorService.TabItems;

    public IReactiveProperty<EditorTabItem?> SelectedTabItem => _editorService.SelectedTabItem;

    public AsyncReactiveCommand OpenFile => _viewModel.MenuBar.OpenFile;

    public AsyncReactiveCommand NewScene => _viewModel.MenuBar.NewScene;

    public ReactiveCommandSlim<EditorTabItem> CloseOrRemoveFile => _viewModel.MenuBar.CloseFileCore;

    internal Task RenameProjectAsync() => _viewModel.RenameCurrentProjectAsync();

    internal Task RenameSceneAsync(EditorTabItem item) => _viewModel.RenameSceneTabAsync(item);
}
