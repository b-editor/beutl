using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Beutl.Api.Services;
using Beutl.Editor;
using Beutl.Editor.Components;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.VersionControl.Views;
using Beutl.Editor.Services;
using Beutl.Editor.VersionControl;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.ViewModels;
using Beutl.ViewModels.Dialogs;
using Beutl.Views.Dialogs;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings.Extensions;

namespace Beutl.Views;

public partial class MainView
{
    private readonly CaptionTemplateChooser _captionTemplateChooser = new();

    private void InitializeCommands(MainViewModel viewModel)
    {
        viewModel.VersionControl.RequestIdentityAsync = RequestGitIdentityAsync;
        viewModel.MenuBar.CreateNewProject.Subscribe(async () =>
        {
            var dialog = new CreateNewProject();
            dialog.DataContext = new CreateNewProjectViewModel(
                viewModel.ProjectService,
                viewModel.VersionControl, viewModel.Configuration,
                templateLibrary: ProjectTemplateLibrary.CreateDefault());
            await ShowMainDialogAsync(dialog);
        }).AddTo(_disposables);

        viewModel.MenuBar.OpenProject.Subscribe(OnOpenProject).AddTo(_disposables);
        viewModel.MenuBar.CloneRepository.Subscribe(async () =>
        {
            if (TopLevel.GetTopLevel(this) is not Window owner)
                return;
            try
            {
                await viewModel.RepositoryClone.OpenAsync(owner);
            }
            catch (Exception ex)
            {
                await ex.Handle(Notifications);
            }
        }).AddTo(_disposables);
        viewModel.MenuBar.OpenFile.Subscribe(OnOpenFile).AddTo(_disposables);
        viewModel.MenuBar.ImportMedia.Subscribe(OnImportMedia).AddTo(_disposables);
        viewModel.MenuBar.ExportSubtitles.Subscribe(OnExportSubtitles).AddTo(_disposables);
        viewModel.MenuBar.EnableVersionControl.Subscribe(
            () => EnableVersionControlAsync(viewModel)).AddTo(_disposables);
        viewModel.MenuBar.CommitVersion.Subscribe(
            () => CommitVersionAsync(viewModel)).AddTo(_disposables);

        viewModel.MenuBar.RemoveFromProject.Subscribe(OnRemoveFromProject).AddTo(_disposables);

        viewModel.MenuBar.NewScene.Subscribe(async () =>
        {
            var dialog = new CreateNewScene();
            dialog.DataContext = new CreateNewSceneViewModel(viewModel.ProjectService, viewModel.EditorService);
            await ShowMainDialogAsync(dialog);
        }).AddTo(_disposables);

        viewModel.MenuBar.Exit.Subscribe(() =>
        {
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime applicationLifetime)
            {
                // A forced Shutdown() raises Exit before the asynchronous project close
                // can finish; the request form lets MainViewModel drain it first.
                viewModel.RequestExit(applicationLifetime);
            }
        }).AddTo(_disposables);

        viewModel.MenuBar.ExportProject.Subscribe(OnExportProject).AddTo(_disposables);
        viewModel.MenuBar.SaveAsProjectTemplate.Subscribe(OnSaveAsProjectTemplate).AddTo(_disposables);
        viewModel.MenuBar.ImportProject.Subscribe(OnImportProject).AddTo(_disposables);
        viewModel.MenuBar.ShowSettings.Subscribe(OpenSettingsDialog).AddTo(_disposables);
        viewModel.MenuBar.OpenToolWindow.Subscribe(OpenToolWindow).AddTo(_disposables);
        viewModel.MenuBar.ShowTutorials.Subscribe(OpenTutorialsDialog).AddTo(_disposables);
        viewModel.MenuBar.ShowInformation.Subscribe(GoToInformationPage).AddTo(_disposables);
        viewModel.MenuBar.CollectGarbage.Subscribe(RunGcCollect).AddTo(_disposables);
        viewModel.MenuBar.MonitorKeyModifiers.Subscribe(OpenKeyModifierMonitor).AddTo(_disposables);
        viewModel.MenuBar.ThrowUnhandledException.Subscribe(ThrowDebugException).AddTo(_disposables);
        viewModel.MenuBar.StartWindowCapture.Subscribe(StartWindowCapture).AddTo(_disposables);
        viewModel.MenuBar.StopWindowCapture.Subscribe(StopWindowCapture).AddTo(_disposables);
        viewModel.MenuBar.CloseTab.Subscribe(() => CloseTab(viewModel)).AddTo(_disposables);
        viewModel.MenuBar.MinimizeWindow.Subscribe(MinimizeWindow).AddTo(_disposables);
        viewModel.MenuBar.ZoomWindow.Subscribe(ToggleZoom).AddTo(_disposables);
        viewModel.MenuBar.ToggleFullScreen.Subscribe(ToggleFullScreen).AddTo(_disposables);
    }

    private async Task EnableVersionControlAsync(MainViewModel viewModel)
    {
        try
        {
            GitAvailability availability = await viewModel.VersionControl.GetAvailabilityAsync();
            if (availability.State != GitAvailabilityState.Installed)
            {
                return;
            }

            Project project = viewModel.ProjectService.CurrentProject.Value
                              ?? throw new InvalidOperationException("No project is open.");
            await viewModel.VersionControl.InitializeCurrentProjectAsync(project);
        }
        catch (Exception ex)
        {
            await ex.Handle(Notifications);
        }
    }

    private async Task<GitIdentity?> RequestGitIdentityAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var viewModel = new GitIdentityDialogViewModel();
        var flyout = new VersionControlPickerFlyout();
        VersionControlIdentityInput? input = await flyout.ShowIdentityAsync(
            GetVersionControlFlyoutAnchor(),
            Strings.VersionControl_IdentityTitle,
            Strings.VersionControl_IdentityName,
            Strings.VersionControl_IdentityEmail,
            viewModel.Name.Value,
            viewModel.Email.Value,
            cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (input is not { } identity)
        {
            return null;
        }

        viewModel.Name.Value = identity.Name;
        viewModel.Email.Value = identity.Email;
        return viewModel.CreateIdentity();
    }

    private async Task CommitVersionAsync(MainViewModel viewModel)
    {
        Project? expectedProject = viewModel.ProjectService.CurrentProject.Value;
        IProjectVersionControlService? expectedService =
            viewModel.VersionControl.CurrentService;
        if (expectedProject is null || expectedService is null)
        {
            return;
        }

        var flyout = new VersionControlPickerFlyout();
        string? message = await flyout.ShowTextInputAsync(
            GetVersionControlFlyoutAnchor(),
            Strings.VersionControl_Commit,
            Strings.VersionControl_CommitMessage,
            initialText: null);
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        await viewModel.Commands.CommitVersionAsync(expectedProject, expectedService, message);
    }

    private Control GetVersionControlFlyoutAnchor()
    {
        Control? focused =
            TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Control;
        return focused is not MenuItem && focused?.IsAttachedToVisualTree() == true
            ? focused
            : this;
    }

    private async void OnRemoveFromProject(EditorTabItem? item)
    {
        if (DataContext is not MainViewModel mv) return;
        Project? project = mv.ProjectService.CurrentProject.Value;
        EditorTabItem? selectedTabItem = item ?? mv.EditorService.SelectedTabItem.Value;

        if (project != null && selectedTabItem != null)
        {
            string filePath = selectedTabItem.FilePath.Value;
            ProjectItem? projItem = project.Items.FirstOrDefault(i => i == selectedTabItem.Context.Value.Object);
            if (projItem == null)
                return;

            var dialog = new FAContentDialog
            {
                CloseButtonText = Strings.Cancel,
                PrimaryButtonText = Strings.OK,
                DefaultButton = FAContentDialogButton.Primary,
                Content = MessageStrings.ConfirmExcludeItem + "\n" + filePath
            };

            if (await ShowMainDialogAsync(dialog) == FAContentDialogResult.Primary)
            {
                try
                {
                    if (projItem is Scene scene)
                    {
                        SceneRemovalResult result = await mv.EditorService.RemoveSceneFromProjectAsync(
                            mv.ProjectService, project, scene, CancellationToken.None);
                        if (result is SceneRemovalResult.LastScene or SceneRemovalResult.UnsavedChanges)
                        {
                            Notifications.ShowWarning(Strings.RemoveFromProjectMenu, result == SceneRemovalResult.LastScene
                                ? MessageStrings.CannotRemoveLastScene
                                : MessageStrings.SaveSceneBeforeRemoving);
                        }
                    }
                    else
                    {
                        ProjectPersistence.RemoveItemAndPersist(project, projItem);
                    }
                }
                catch (Exception ex)
                {
                    // Surface the failed persist; RemoveItemAndPersist has already re-inserted the
                    // item.
                    await ex.Handle(Notifications);
                }
            }
        }
    }

    private async Task OnOpenFile()
    {
        if (TopLevel.GetTopLevel(this) is not Window window || DataContext is not MainViewModel viewModel)
        {
            return;
        }

        var options = new FilePickerOpenOptions
        {
            AllowMultiple = true,
            FileTypeFilter = [.. viewModel.ExtensionProvider.GetExtensions<EditorExtension>()
                .Select(e => e.GetFilePickerFileType())]
        };

        IReadOnlyList<IStorageFile> files = await window.StorageProvider.OpenFilePickerAsync(options);
        foreach (IStorageFile file in files)
        {
            if (file.TryGetLocalPath() is { } path)
            {
                viewModel.MenuBar.OpenFileCore(path);
            }
        }
    }

    private async Task OnImportMedia()
    {
        if (TopLevel.GetTopLevel(this) is not Window window
            || DataContext is not MainViewModel viewModel
            || viewModel.EditorService.SelectedTabItem.Value?.Context.Value is not EditViewModel { IsEnabled.Value: true } editor) // Suspended editors take no edits, as with drag and drop.
        {
            return;
        }

        try
        {
            IReadOnlyList<IStorageFile> files = await window.StorageProvider.OpenFilePickerAsync(
                new FilePickerOpenOptions { AllowMultiple = true });
            using IDisposable fileOwnership = SharedFilePickerOptions.OwnStorageFiles(files);
            // A scene can be closed or switched, or its editor suspended by a pull, while the picker is open.
            if (DataContext != viewModel || TopLevel.GetTopLevel(this) != window
                || viewModel.EditorService.SelectedTabItem.Value?.Context.Value != editor || !editor.IsEnabled.Value
                || SceneFileDrop.GetLocalPaths(files) is not { Length: > 0 } paths)
            {
                return;
            }

            Scene scene = editor.Scene;
            (MediaTime start, int layer) = PlayheadPlacement.Find(editor, scene);
            await SceneFileDrop.AddAsync(editor, scene, paths, start, layer, this, _captionTemplateChooser,
                editor.FindToolTab<TimelineTabViewModel>());
        }
        catch (Exception ex)
        {
            await ex.Handle(Notifications);
        }
    }

    private async Task OnOpenProject()
    {
        if (TopLevel.GetTopLevel(this) is Window window)
        {
            var options = new FilePickerOpenOptions
            {
                FileTypeFilter =
                [
                    new FilePickerFileType(Strings.ProjectFile)
                    {
                        Patterns = [$"*.{EditorConstants.ProjectFileExtension}"]
                    }
                ]
            };

            IReadOnlyList<IStorageFile> result = await window.StorageProvider.OpenFilePickerAsync(options);
            if (result.Count > 0
                && result[0].TryGetLocalPath() is string localPath)
            {
                if (DataContext is MainViewModel mv) await mv.ProjectService.OpenProject(localPath);
            }
        }
    }

    private async Task OnExportProject()
    {
        if (TopLevel.GetTopLevel(this) is not Window window)
        {
            return;
        }

        if (DataContext is not MainViewModel exportVm) return;
        Project? project = exportVm.ProjectService.CurrentProject.Value;
        if (project?.Uri == null)
        {
            return;
        }

        string defaultFileName = Path.GetFileNameWithoutExtension(project.Uri.LocalPath);
        var options = new FilePickerSaveOptions
        {
            SuggestedFileName = defaultFileName,
            DefaultExtension = EditorConstants.ProjectPackageExtension,
            FileTypeChoices =
            [
                ProjectPackageFileType()
            ]
        };

        IStorageFile? file = await window.StorageProvider.SaveFilePickerAsync(options);
        if (file?.TryGetLocalPath() is string outputPath)
        {
            try
            {
                ExportResult result = await exportVm.ExportProjectAsync(project, outputPath);

                ReportExportResult(result);
            }
            catch (OperationCanceledException)
            {
                // User-initiated cancellation is not a failure.
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unhandled exception while exporting project to {OutputPath}", outputPath);
                _ = ex.Handle(Notifications);
                Notifications.ShowError(Strings.ExportProject, MessageStrings.OperationFailed);
            }
        }
    }

    // Exports the project into the project templates under its own name, or a numbered one when a template has it.
    private async Task OnSaveAsProjectTemplate()
    {
        if (DataContext is not MainViewModel viewModel
            || viewModel.ProjectService.CurrentProject.Value is not { Uri: { IsFile: true } projectUri } project)
        {
            return;
        }

        ProjectTemplateLibrary library = ProjectTemplateLibrary.CreateDefault();
        string name = library.UniqueName(Path.GetFileNameWithoutExtension(projectUri.LocalPath));
        string outputPath = library.GetPackagePath(name);
        try
        {
            Directory.CreateDirectory(library.DirectoryPath);
            ExportResult result = await viewModel.ExportProjectAsync(project, outputPath);
            if (!result.Success)
            {
                Notifications.ShowError(Strings.SaveAsTemplate, MessageStrings.OperationFailed);
            }
            else if (result.FailedResources.Count > 0)
            {
                Notifications.ShowWarning(
                    Strings.SaveAsTemplate,
                    string.Format(MessageStrings.ExportProjectPartialFailure, result.FailedResources.Count));
            }
            else
            {
                Notifications.ShowSuccess(Strings.SaveAsTemplate, string.Format(MessageStrings.ProjectTemplateSaved, name));
            }
        }
        catch (OperationCanceledException)
        {
            // User-initiated cancellation is not a failure.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled exception while saving the project as a template to {OutputPath}", outputPath);
            _ = ex.Handle(Notifications);
            Notifications.ShowError(Strings.SaveAsTemplate, MessageStrings.OperationFailed);
        }
    }

    private void ReportExportResult(ExportResult result)
    {
        if (!result.Success)
        {
            _logger.LogWarning(
                "Project export failed; partial failures collected before abort: [{Resources}]",
                string.Join(", ", result.FailedResources));
            Notifications.ShowError(Strings.ExportProject, MessageStrings.OperationFailed);
        }
        else if (result.FailedResources.Count > 0)
        {
            _logger.LogWarning(
                "Project exported with partial failures: [{Resources}]",
                string.Join(", ", result.FailedResources));
            Notifications.ShowWarning(
                Strings.ExportProject,
                string.Format(MessageStrings.ExportProjectPartialFailure, result.FailedResources.Count));
        }
        else
        {
            Notifications.ShowSuccess(Strings.ExportProject, MessageStrings.OperationCompletedSuccessfully);
        }
    }

    private static FilePickerFileType ProjectPackageFileType()
    {
        return new FilePickerFileType(Strings.ProjectPackage)
        {
            Patterns = [$"*.{EditorConstants.ProjectPackageExtension}"]
        };
    }

    private async Task OnImportProject()
    {
        if (TopLevel.GetTopLevel(this) is not Window window)
        {
            return;
        }

        var openOptions = new FilePickerOpenOptions
        {
            FileTypeFilter =
            [
                ProjectPackageFileType()
            ]
        };

        IReadOnlyList<IStorageFile> files = await window.StorageProvider.OpenFilePickerAsync(openOptions);
        if (files.Count == 0 || files[0].TryGetLocalPath() is not string packagePath)
        {
            return;
        }

        var folderOptions = new FolderPickerOpenOptions
        {
            Title = Strings.SelectDestinationFolder
        };

        IReadOnlyList<IStorageFolder> folders = await window.StorageProvider.OpenFolderPickerAsync(folderOptions);
        if (folders.Count == 0 || folders[0].TryGetLocalPath() is not string destinationDir)
        {
            return;
        }

        try
        {
            Project? project = await ProjectPackageService.Current.ImportAsync(packagePath, destinationDir);

            if (project?.Uri != null)
            {
                if (DataContext is MainViewModel importVm) await importVm.ProjectService.OpenProject(project.Uri.LocalPath);
                Notifications.ShowSuccess(Strings.ImportProject, MessageStrings.OperationCompletedSuccessfully);
            }
            else
            {
                Notifications.ShowError(Strings.ImportProject, MessageStrings.OperationFailed);
            }
        }
        catch (OperationCanceledException)
        {
            // User-initiated cancellation is not a failure.
        }
        catch (UnsupportedFileVersionException ex)
        {
            Notifications.ShowError(
                Strings.ImportProject,
                string.Format(MessageStrings.ProjectVersionMismatch_Content, ex.RequiredVersion));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled exception while importing project from {PackagePath}", packagePath);
            _ = ex.Handle(Notifications);
            Notifications.ShowError(Strings.ImportProject, MessageStrings.OperationFailed);
        }
    }
}
