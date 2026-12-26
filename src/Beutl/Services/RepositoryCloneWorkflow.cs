using Avalonia.Controls;
using Beutl.Api;
using Beutl.Configuration;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.VersionControl;
using Beutl.Logging;
using Beutl.ViewModels.Dialogs;
using Beutl.Views.Dialogs;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

internal sealed class RepositoryCloneWorkflow(
    BeutlApiApplication api,
    ProjectService projects,
    VersionControlCoordinators versionControl,
    GlobalConfiguration configuration
)
{
    private static readonly ILogger s_logger = Log.CreateLogger<RepositoryCloneWorkflow>();
    private readonly GitInstallationLocator _installation = new(configuration.VersionControlConfig);
    private readonly SemaphoreSlim _dialogGate = new(1, 1);

    public async Task OpenAsync(
        Window owner,
        RepositoryOpenRequest? request = null,
        CancellationToken cancellationToken = default
    )
    {
        await _dialogGate.WaitAsync(cancellationToken);
        try
        {
            if (request is not null && await TryOpenExistingProjectAsync(owner, request, cancellationToken))
                return;

            await CloneAndOpenAsync(owner, request, cancellationToken);
        }
        finally
        {
            _dialogGate.Release();
        }
    }

    private async Task<bool> TryOpenExistingProjectAsync(
        Window owner,
        RepositoryOpenRequest request,
        CancellationToken token
    )
    {
        var locator = new LocalRepositoryLocator(_installation, api);
        // A loaded project of the repository is shown without asking, the active one first: the active one is already
        // open, and one in the background becomes active as selecting it in the project list does. One that another
        // window has is shown by that window, which comes after those of this one.
        ProjectSession? activeSession = projects.Sessions.ActiveSession.Value;
        string[] loaded = projects
            .Sessions.Ledger.Sessions.OrderByDescending(session => ReferenceEquals(session, activeSession))
            .ThenByDescending(session => projects.Sessions.Sessions.Contains(session))
            .Select(session => session.FilePath)
            .OfType<string>()
            .ToArray();
        if (
            loaded.Length > 0
            && await locator.FindProjectAsync(loaded, request.RepositoryId, token, request.Revision) is { } loadedPath
        )
        {
            token.ThrowIfCancellationRequested();
            if (projects.Sessions.FindElsewhere(loadedPath) is not null)
            {
                await projects.OpenProject(loadedPath);
                return true;
            }

            owner.Activate();
            // Looked up again after the search, which the user can outlast by switching projects.
            if (projects.Sessions.ActiveSession.Value?.IsAt(loadedPath) == true)
            {
                projects.Notifications.ShowInformation(Strings.Project, Strings.HostedGit_ProjectAlreadyOpen);
                return true;
            }

            if (projects.Sessions.Find(loadedPath) is not null)
            {
                await projects.OpenProject(loadedPath);
                return true;
            }
        }

        string? path = await locator.FindProjectAsync(
            configuration.ViewConfig.RecentProjects.ToArray(),
            request.RepositoryId,
            token,
            request.Revision
        );
        if (path is null)
            return false;

        var dialog = new RepositoryCloneResultDialog
        {
            Title = Strings.HostedGit_ExistingCloneFound,
            Content = new SelectableTextBlock
            {
                Text = path,
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                MaxWidth = 430,
            },
            PrimaryButtonText = Strings.HostedGit_OpenLocalProject,
            SecondaryButtonText = Strings.HostedGit_CloneNewCopy,
            CloseButtonText = Strings.Cancel,
            DefaultButton = FAContentDialogButton.Primary,
        };
        var result = await ShowDialogAsync(dialog, owner, token);
        if (result == FAContentDialogResult.Primary)
        {
            if (
                request.Revision is not null
                && await locator.FindProjectAsync([path], request.RepositoryId, token, request.Revision) is null
            )
                return false;
            token.ThrowIfCancellationRequested();
            await projects.OpenProject(path);
        }

        return result != FAContentDialogResult.Secondary;
    }

    private async Task CloneAndOpenAsync(Window owner, RepositoryOpenRequest? request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var model = new CloneRepositoryDialogViewModel(
            api,
            configuration,
            new GitRepositoryCloner(_installation),
            request,
            token
        );
        var dialog = new CloneRepositoryDialog { DataContext = model };
        _ = model.CheckGitAsync();
        if (
            await ShowDialogAsync(dialog, owner, token) != FAContentDialogResult.Primary
            || model.ClonedPath is not { } destination
        )
            return;

        string[] files = await Task.Run(
            () => GitRepositoryCloner.FindProjectFiles(destination, token).ToArray(),
            token
        );
        token.ThrowIfCancellationRequested();
        if (files.Length == 1)
        {
            await projects.OpenProject(files[0]);
        }
        else if (files.Length > 1)
        {
            await PickProjectAsync(owner, destination, files, token);
        }
        else
        {
            await ShowEmptyRepositoryActionsAsync(owner, destination, token);
        }
    }

    private async Task PickProjectAsync(Window owner, string destination, string[] files, CancellationToken token)
    {
        var list = new ListBox
        {
            MinWidth = 280,
            MaxHeight = 260,
            ItemsSource = files.Select(file => Path.GetRelativePath(destination, file)).ToArray(),
            SelectedIndex = 0,
        };
        var dialog = new FAContentDialog
        {
            Title = Strings.HostedGit_ChooseClonedProject,
            Content = list,
            PrimaryButtonText = Strings.Open,
            CloseButtonText = Strings.Cancel,
            DefaultButton = FAContentDialogButton.Primary,
        };
        if (
            await ShowDialogAsync(dialog, owner, token) == FAContentDialogResult.Primary
            && list.SelectedIndex >= 0
            && list.SelectedIndex < files.Length
        )
            await projects.OpenProject(files[list.SelectedIndex]);
    }

    private async Task ShowEmptyRepositoryActionsAsync(Window owner, string destination, CancellationToken token)
    {
        var dialog = new RepositoryCloneResultDialog
        {
            Title = Strings.HostedGit_CloneRepository,
            Content = new TextBlock
            {
                Text = Strings.HostedGit_NoProjectFound,
                MaxWidth = 420,
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            },
            PrimaryButtonText = Strings.CreateNew,
            SecondaryButtonText = Strings.HostedGit_OpenFolder,
            CloseButtonText = Strings.Close,
            DefaultButton = FAContentDialogButton.Primary,
        };

        switch (await ShowDialogAsync(dialog, owner, token))
        {
            case FAContentDialogResult.Primary:
                await ShowDialogAsync(
                    new CreateNewProject
                    {
                        DataContext = new CreateNewProjectViewModel(
                            projects,
                            versionControl,
                            configuration,
                            destination,
                            ProjectTemplateLibrary.CreateDefault(),
                            windowWidth: owner.ClientSize.Width
                        ),
                    },
                    owner,
                    token
                );
                break;
            case FAContentDialogResult.Secondary:
                await FileManagerLauncher.RevealAsync(
                    projects.Notifications,
                    destination,
                    isDirectory: true,
                    FileManagerLauncher.LaunchAsync,
                    s_logger
                );
                break;
        }
    }

    internal static async Task<FAContentDialogResult> ShowDialogAsync(
        FAContentDialog dialog,
        Window owner,
        CancellationToken token
    )
    {
        token.ThrowIfCancellationRequested();
        Task<FAContentDialogResult> shown = dialog.ShowAsync(owner);
        using CancellationTokenRegistration registration = dialog.HideWhenCanceled(token);
        FAContentDialogResult result = await shown;
        token.ThrowIfCancellationRequested();
        return result;
    }
}
