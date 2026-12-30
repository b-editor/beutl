using System.Collections.ObjectModel;
using System.Reactive;
using System.Reactive.Subjects;
using Beutl.Editor.Components.MissingMediaTab;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.FileBrowserTab.ViewModels;

// Which files the project uses, and those that it uses from elsewhere or that are gone.
public sealed partial class FileBrowserTabViewModel
{
    private static readonly TimeSpan s_useDelay = TimeSpan.FromMilliseconds(300);
    private static readonly StringComparer s_paths = StringComparer.FromComparison(PathBoundary.Comparison);

    private readonly Subject<Unit> _useChanged = new();
    private IProjectMediaUse? _mediaUse;
    // What the project used when it was looked at last, and those files by the paths that they can be listed with: a file is
    // also used by the one that a link leads to.
    private string[]? _askedFiles;
    private ILookup<string, string> _usedFiles = Array.Empty<string>().ToLookup(file => file);
    private int _useRequest;
    // Whether _usedFiles has been found once.
    private bool _isUseKnown;

    // The files that the project uses and that are not in its folder, or nowhere.
    internal ObservableCollection<FileSystemItemViewModel> OtherUsedItems { get; } = [];

    internal ReactivePropertySlim<bool> ShowsUnusedOnly { get; } = new();

    // Whether it can be told what the project uses.
    internal bool KnowsUse => _mediaUse != null;

    // Raised when other files are used than before.
    internal event Action? UsedFilesChanged;

    internal bool IsUsed(FileSystemItemViewModel item) => !item.IsDirectory && _usedFiles.Contains(item.FullPath);

    private void InitializeUse()
    {
        _mediaUse = _editorContext.GetService<IProjectMediaUse>();
        _isUseKnown = _mediaUse == null;
        if (_mediaUse == null) return;

        _mediaUse.Changed += OnUseChanged;
        // A drag of a value edits the scene many times a second.
        _useChanged.Throttle(s_useDelay).ObserveOnUIDispatcher().Subscribe(_ => RefreshUse(rescan: false)).AddTo(_disposables);
        ShowsUnusedOnly.Skip(1).Subscribe(_ => UpdateGroups()).AddTo(_disposables);
    }

    private void OnUseChanged() => _useChanged.OnNext(Unit.Default);

    private void DisposeUse()
    {
        _mediaUse?.Changed -= OnUseChanged;
        FileSystemEnumerator.DisposeAndClear(OtherUsedItems);
        FileSystemEnumerator.DisposeAndClear(SceneItems);
    }

    // rescan looks for the files again, also when the project uses the same ones as before.
    private async void RefreshUse(bool rescan)
    {
        if (_disposed || _mediaUse is not { } use) return;

        int request = 0;
        try
        {
            RefreshScenes();
            QueueGroups();
            string[] files = [.. use.GetUses().Select(item => item.Path).Distinct(s_paths)];
            if (!rescan && _askedFiles?.SequenceEqual(files) == true) return;

            _askedFiles = files;
            request = ++_useRequest;
            string? directory = _projectDirectory;
            // A file can be on a drive that is asleep, or in a network that is gone.
            (ILookup<string, string> used, List<FileEntry> others) = await Task.Run(() => FindUsedFiles(files, directory));
            if (_disposed || request != _useRequest) return;

            _usedFiles = used;
            FileSystemEnumerator.RefreshCollection(_thumbnails, OtherUsedItems, others, includeChildren: false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to look for the files that the project uses.");
        }

        if (_disposed || request != _useRequest) return;

        _isUseKnown = true;
        QueueGroups();
        UsedFilesChanged?.Invoke();
    }

    private (ILookup<string, string> Used, List<FileEntry> Others) FindUsedFiles(string[] files, string? projectDirectory)
    {
        var used = new List<(string Listed, string File)>();
        var others = new List<FileEntry>();
        FilePathComparison.ResolutionContext paths = FilePathComparison.CreateResolutionContext();
        string? project = projectDirectory != null ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectDirectory)) : null;
        string? canonicalProject = project != null ? Resolve(project) : null;
        foreach (string file in files)
        {
            // The rest, such as a model, does not come from this tab.
            if (FileKinds.Find(_thumbnails, file) == null) continue;

            string canonical = Resolve(file);
            used.Add((file, file));
            if (!s_paths.Equals(file, canonical))
                used.Add((canonical, file));
            var info = new FileInfo(file);
            if (!info.Exists)
                others.Add(new FileEntry(file, false) { IsMissing = true });
            else if (!IsBelow(project, file) && !IsBelow(canonicalProject, canonical))
                others.Add(FileEntry.From(info));
        }

        return (used.ToLookup(item => item.Listed, item => item.File, s_paths), others);

        static bool IsBelow(string? folder, string file)
            => folder != null && file.StartsWith(folder + Path.DirectorySeparatorChar, PathBoundary.Comparison);

        string Resolve(string path)
        {
            try
            {
                return paths.ResolveCanonicalPath(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return path;
            }
        }
    }

    // Selects the elements that use a file, and shows the first of them. Those of the scene that is open come first.
    internal void ShowUsers(FileSystemItemViewModel item)
    {
        if (_disposed || _mediaUse is not { } use || _editorContext.GetService<ISceneLocator>() is not { } locator) return;

        MediaUse[] users = FindUsers(use, item);
        var scene = _editorContext.GetService<Scene>();
        Element[] here = [.. users.Where(user => user.Scene == scene).Select(user => user.Element).OfType<Element>().Distinct()];
        if (here.Length > 0)
        {
            _editorContext.GetRequiredService<IEditorSelection>().SelectedElements.Replace(here);
            locator.Locate(new SceneLocation { Scene = scene!, Element = here.MinBy(element => element.Start.Value) }, SceneLocateOptions.None);
        }
        else if (users.Length > 0)
        {
            // An input of a scene has no element, and leads to the scene.
            MediaUse user = users.FirstOrDefault(user => user.Element != null, users[0]);
            locator.Locate(new SceneLocation { Scene = user.Scene, Element = user.Element }, SceneLocateOptions.None);
        }
    }

    private MediaUse[] FindUsers(IProjectMediaUse use, FileSystemItemViewModel item)
    {
        var files = _usedFiles[item.FullPath].ToHashSet(s_paths);
        return [.. use.GetUses().Where(user => files.Contains(user.Path))];
    }

    internal bool CanRelink => _editorContext.GetService<IMediaRepairHost>() != null;

    // Opens the tab that finds the files that are gone. It looks only at the scene of its editor, so a file that another scene
    // uses leads to that scene, whose editor says that the file is gone.
    internal async Task RelinkAsync(FileSystemItemViewModel item)
    {
        if (_disposed || _editorContext.GetService<IMediaRepairHost>() is not { } host) return;

        var scene = _editorContext.GetService<Scene>();
        if (_mediaUse is { } use && FindUsers(use, item) is { Length: > 0 } users && !users.Any(user => user.Scene == scene))
            ShowUsers(item);
        else
            await host.RefreshMissingMediaAsync();
    }
}
