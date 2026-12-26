using Avalonia.Threading;
using Beutl.Editor.VersionControl;
using Beutl.Services;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

internal partial class VersionControlCoordinator
{
    // The coordinator follows its own project: it claims the first project without a coordinator that becomes active
    // or is loaded in the background, keeps tracking it while it is not shown, and lets go of it once it closes. A
    // change to any other project concerns it not at all.
    private void OnTransitionCommitted(ProjectService.ProjectTransitionCommit commit)
    {
        if (_disposed)
        {
            return;
        }

        switch (commit.Change)
        {
            case ProjectService.ProjectSessionChange.Activated:
                if (_workspace is null)
                {
                    if (_reservedForNewProject && !IsProjectCreationTransition(_projectService.CurrentTransition))
                        break;

                    if (TryClaim(commit.Session))
                        OnProjectChanged(commit.Project);
                }
                else if (
                    TracksSession(commit.Session)
                    && (IsInternalVersionControlTransition() || _state.OwnedService is null && _activation is null)
                )
                {
                    // The project this coordinator closed for an operation came back, or a project whose tracking
                    // ended (a failed activation, say) was activated again and is tracked afresh. A project that was
                    // only deactivated is still tracked as it was.
                    OnProjectChanged(commit.Project);
                }

                break;

            case ProjectService.ProjectSessionChange.Loaded:
                // A project loaded without being shown, as an agent loads the one it works on, is claimed at once, so
                // its saves and commits reach its repository while the editor shows another project.
                if (_workspace is null && !_reservedForNewProject && TryClaim(commit.Session))
                    OnProjectChanged(commit.Project);

                break;

            case ProjectService.ProjectSessionChange.Closed
            or ProjectService.ProjectSessionChange.Discarded:
                if (TracksSession(commit.Session))
                {
                    OnProjectChanged(null);
                    // An operation of this coordinator closes the project only to reopen it.
                    if (!IsInternalVersionControlTransition())
                        ReleaseProject();
                }

                break;
        }
    }

    internal void OnProjectChanged(Project? project)
    {
        // The transition is read where it is committed, since it can be over by the time a call from
        // another thread reaches the UI thread.
        ProjectTransitionContext? transition = _projectService.CurrentTransition;
        if (_dispatcher.CheckAccess())
        {
            OnProjectChanged(project, transition);
        }
        else
        {
            _dispatcher.Post(() => OnProjectChanged(project, transition), DispatcherPriority.Normal);
        }
    }

    private void OnProjectChanged(Project? project, ProjectTransitionContext? transition)
    {
        if (_disposed)
        {
            return;
        }

        _rediscoveryRequested = false;
        AdvanceProjectServiceEpoch();
        if (IsInternalVersionControlTransition(transition))
        {
            ShowProjectAfterInternalTransition(project);
            return;
        }

        _repositoryHygieneConfigurationDirty = false;
        bool newProject = project is not null && IsProjectCreationTransition(transition);
        ActivateProject(
            project,
            newProject,
            newProject ? TakePreparedNewProject(project!, transition) : null,
            CancellationToken.None
        );
    }

    // A version-control operation closed and reopened the project, and the backend it ran with goes on
    // tracking the project it reopened.
    private void ShowProjectAfterInternalTransition(Project? project)
    {
        if (project is null)
        {
            SetVisibleService(null);
            return;
        }

        try
        {
            if (
                _state.OwnedService is { Repository: { } repository } preservedService
                && PathsEqual(repository.ProjectRoot, GetProjectRoot(project))
            )
            {
                SetVisibleService(preservedService);
                // An LFS setting changed while the operation ran applies to the backend it kept.
                StartConfigurationActivation();
                return;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to activate version control for the open project.");
            ClearProjectState();
            return;
        }

        ActivateProject(project, newProject: false, preparedNewProject: null, CancellationToken.None);
    }

    // Starts deciding afresh how the project is tracked: an untracked backend shows the project at once,
    // and the activation looks for its repository in the background. A backend that preparedNewProject
    // carries already initialized the new project's repository, and the activation adopts it in place of
    // a fresh untracked backend. Returns null when no activation starts.
    private ActivationContext? ActivateProject(
        Project? project,
        bool newProject,
        PreparedNewProject? preparedNewProject,
        CancellationToken cancellationToken
    )
    {
        IProjectVersionControlBackend? preparedService = preparedNewProject?.Service;
        try
        {
            if (_disposed)
            {
                return null;
            }

            if (project is null)
            {
                ClearProjectState();
                return null;
            }

            if (!ReferenceEquals(TrackedProject, project))
            {
                return null;
            }

            string projectRoot = GetProjectRoot(project);
            string projectFile = GetProjectFile(project);
            IProjectVersionControlBackend service = preparedService
                ?? _serviceFactory?.Invoke(null)
                ?? new GitCliVersionControlService(
                    _installationLocator,
                    repository: null,
                    () => TrackedProject is null,
                    PresentPolicyNoticeAsync
                );
            preparedService = null;
            var activation = new ActivationContext(
                projectRoot,
                projectFile,
                service,
                newProject,
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeCancellation.Token)
            )
            {
                InterruptedNewProjectRepository = preparedNewProject?.InterruptedRepository,
            };
            ActivationContext? previousActivation = _activation;
            _activation = activation;
            TransitionOwnedService(service, service, projectRoot, previousActivation);
            WarnIfRepositoryIsNotWatched(service);
            CancelActivation(previousActivation);
            _ = ActivateRepositoryAsync(activation);
            return activation;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to activate version control for the open project.");
            ClearProjectState();
            return null;
        }
        finally
        {
            if (preparedService is not null)
            {
                DiscardNewProjectBackend(preparedService);
            }
        }
    }

    private async Task ActivateRepositoryAsync(ActivationContext activation)
    {
        using RunningWork work = BeginWork();
        try
        {
            RepositoryInfo? repository = await DiscoverActivationRepositoryAsync(activation);
            if (
                repository is null
                || !await IsActivationRepositoryAcceptedAsync(activation, repository)
                || !IsCurrentActivation(activation)
            )
            {
                return;
            }

            IProjectVersionControlBackend trackedService = _serviceFactory?.Invoke(repository)
                ?? new GitCliVersionControlService(
                    _installationLocator,
                    repository,
                    () => TrackedProject is null,
                    PresentPolicyNoticeAsync,
                    RequestIdentityForSnapshotAsync
                );
            activation.Candidate = trackedService;
            try
            {
                await trackedService.EnsureRepositoryHygieneAsync(activation.CancellationToken);
            }
            catch (Exception ex)
                when (ex is VersionControlConflictedException or DetachedHeadNotSupportedException
                    && !activation.CancellationToken.IsCancellationRequested
                )
            {
                // Git keeps working in these states, so the project stays tracked and the tab explains
                // what to resolve outside Beutl. The backend refuses every write until then and
                // finishes the skipped hygiene before its next commit.
                _logger.LogInformation(
                    ex,
                    "Opened a repository that needs attention in an external Git tool before Beutl can update it."
                );
            }
            catch (Exception ex)
            {
                if (IsCurrentActivation(activation))
                {
                    // The project stays open untracked, unless the factory handed out one backend for both
                    // roles, which cannot go on as the untracked one.
                    if (ReferenceEquals(trackedService, activation.Service))
                    {
                        ClearProjectState();
                    }

                    // The warning carries the reason (for example a project path the repository ignores,
                    // or Git's own error) instead of leaving it only in the log.
                    PublishNotification(() =>
                        _notifications.ShowWarning(
                            Strings.VersionControl,
                            string.Format(Strings.VersionControl_ActivationFailedFormat, GetErrorText(ex))
                        )
                    );
                }

                throw;
            }

            if (IsCurrentActivation(activation))
            {
                TransitionOwnedService(trackedService, trackedService, activation.ProjectRoot, activation);
                WarnIfRepositoryIsNotWatched(trackedService);
            }
        }
        catch (OperationCanceledException) when (activation.CancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to discover version control for the open project.");
        }
        finally
        {
            if (ReferenceEquals(_activation, activation))
            {
                _activation = null;
            }

            IProjectVersionControlBackend? candidate = activation.Candidate;
            activation.Finish();
            // The untracked backend leaves through the state like any owned backend; a tracked backend
            // the state never took is retired here.
            if (candidate is not null && !ReferenceEquals(candidate, activation.Service))
            {
                RetireIfUnused(candidate);
            }
        }
    }

    // Null when Git is missing, a new project's own decision stands, Git cannot inspect the folder, or
    // there is no repository with a checked-out commit to track.
    private async Task<RepositoryInfo?> DiscoverActivationRepositoryAsync(ActivationContext activation)
    {
        GitAvailability availability = await activation.Service.GetAvailabilityAsync(activation.CancellationToken);
        // A project created in this session keeps the backend its creation left, as the new-project
        // dialog already decided. Discovery only looks again at a repository that initialization
        // created or attached before it stopped.
        if (
            availability.State != GitAvailabilityState.Installed
            || activation.IsNewProject && activation.InterruptedNewProjectRepository is null
        )
        {
            return null;
        }

        RepositoryInfo? repository;
        try
        {
            repository = await activation.Service.DiscoverRepositoryAsync(
                activation.ProjectRoot,
                activation.CancellationToken
            );
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            // Git refused the folder itself (for example dubious ownership on a shared or
            // removable volume), or discovery cannot pass its path to Git (control characters).
            // The project stays open without version control and says why.
            _logger.LogWarning(
                ex,
                "Opened {ProjectFile} without version control because repository discovery failed.",
                activation.ProjectFile
            );
            if (IsCurrentActivation(activation))
            {
                PublishNotification(() =>
                    _notifications.ShowWarning(
                        Strings.VersionControl,
                        string.Format(Strings.VersionControl_OpenedWithoutVersionControlFormat, GetErrorText(ex))
                    )
                );
            }

            return null;
        }

        if (repository is null)
        {
            return null;
        }

        // Hygiene needs a checked-out commit, so a branch with none yet, such as a bare
        // `git init`, can neither resume nor adopt tracking. Leaving the project untracked
        // offers initialization instead, which accepts the unborn branch.
        if (!await activation.Service.HasCheckedOutCommitAsync(repository, activation.CancellationToken))
        {
            return null;
        }

        return repository;
    }

    private async Task<bool> IsActivationRepositoryAcceptedAsync(
        ActivationContext activation,
        RepositoryInfo repository
    )
    {
        if (activation.InterruptedNewProjectRepository is { } interruptedRepository)
        {
            // The dialog chose tracking and consented to the repository initialization reached, so once it
            // has a checked-out commit it resumes tracking without asking again, but only if discovery
            // still finds that same repository.
            if (!RepositoriesEqual(interruptedRepository, repository))
            {
                return false;
            }
        }
        else if (repository.IsNestedInForeignRepo)
        {
            if (
                !await ConfirmUseEnclosingRepositoryIfNeededAsync(
                    activation.Service,
                    repository,
                    activation.CancellationToken
                )
            )
            {
                return false;
            }
        }
        else if (
            !await ConfirmAdoptRepositoryIfNeededAsync(activation.Service, repository, activation.CancellationToken)
        )
        {
            return false;
        }

        return true;
    }

    // Tracking is opt-in per project: a repository that records an earlier opt-in resumes without
    // asking, and any other asks only the first time. Asking on every open would turn a dismissed
    // prompt into a session with no snapshots at all.
    private async Task<bool> ConfirmUseEnclosingRepositoryIfNeededAsync(
        IProjectVersionControlBackend service,
        RepositoryInfo repository,
        CancellationToken cancellationToken
    )
    {
        return await service.HasVersionTrackingOptInAsync(repository, cancellationToken)
            || await ConfirmUseEnclosingRepositoryAsync(repository, cancellationToken);
    }

    private async Task<bool> ConfirmAdoptRepositoryIfNeededAsync(
        IProjectVersionControlBackend service,
        RepositoryInfo repository,
        CancellationToken cancellationToken
    )
    {
        return await service.HasVersionTrackingOptInAsync(repository, cancellationToken)
            || await ConfirmAdoptExistingRepositoryAsync(repository, cancellationToken);
    }

    private void WarnIfRepositoryIsNotWatched(IProjectVersionControlBackend service)
    {
        if (service.RepositoryWatcherFailure is { } failure)
        {
            PublishNotification(() =>
                _notifications.ShowWarning(
                    Strings.VersionControl,
                    string.Format(Strings.VersionControl_RepositoryNotWatchedFormat, GetErrorText(failure))
                )
            );
        }
    }
}
