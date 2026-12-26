using System.Reactive.Disposables;
using Beutl.Api;
using Beutl.Api.Clients;
using Beutl.Api.Objects;
using Beutl.Api.Services;
using Beutl.Controls.PropertyEditors;
using Beutl.Language;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.VersionControl.ViewModels;

internal sealed class HostedRepositoryPickerViewModel : IDisposable
{
    private readonly BeutlApiApplication? _api;
    private readonly Guid? _preferredId;
    private readonly CancellationTokenSource _lifetime;
    private readonly CompositeDisposable _disposables = [];
    private CancellationTokenSource? _load;
    private IReadOnlyList<GitRepositorySummary> _all = [];
    private string? _requestError;
    private bool _active;
    private bool _loaded;
    private bool _disposed;

    public HostedRepositoryPickerViewModel(
        BeutlApiApplication? api,
        CancellationToken cancellationToken,
        Guid? preferredId = null
    )
    {
        _api = api;
        _preferredId = preferredId;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Service = api?.GetResource<HostedGitRepositoryService>();
        NeedsSignIn = new ReactivePropertySlim<bool>(User is null).DisposeWith(_disposables);
        CanSignIn = new ReactivePropertySlim<bool>(api is not null).DisposeWith(_disposables);
        Repositories = new ReactivePropertySlim<IReadOnlyList<GitRepositorySummary>>([]).DisposeWith(_disposables);
        SelectedRepository = new ReactivePropertySlim<GitRepositorySummary?>().DisposeWith(_disposables);
        Search = new ReactivePropertySlim<string>(string.Empty).DisposeWith(_disposables);
        Status = new ReactivePropertySlim<string>().DisposeWith(_disposables);
        IsLoading = new ReactivePropertySlim<bool>().DisposeWith(_disposables);
        Search.Subscribe(_ => UpdateFilter()).DisposeWith(_disposables);
        if (api is not null)
        {
            api.AuthenticatedUser.Subscribe(_ => VersionControlUiThread.Post(OnAccountChanged))
                .DisposeWith(_disposables);
        }
    }

    public HostedGitRepositoryService? Service { get; }
    public AuthenticatedUser? User => _api?.AuthenticatedUser.Value;
    public AuthenticatedUser? RepositoryListUser { get; private set; }
    public ReactivePropertySlim<bool> NeedsSignIn { get; }
    public ReactivePropertySlim<bool> CanSignIn { get; }
    public ReactivePropertySlim<IReadOnlyList<GitRepositorySummary>> Repositories { get; }
    public ReactivePropertySlim<GitRepositorySummary?> SelectedRepository { get; }
    public ReactivePropertySlim<string> Search { get; }
    public ReactivePropertySlim<string> Status { get; }
    public ReactivePropertySlim<bool> IsLoading { get; }

    public void SetActive(bool active)
    {
        _active = active;
        if (active && !_loaded && _load is null)
            _ = RefreshAsync();
    }

    public async Task SignInAsync()
    {
        if (_api is null || _disposed || !CanSignIn.Value)
            return;

        CanSignIn.Value = false;
        SetRequestError(null);
        try
        {
            await _api.SignInAsync(_lifetime.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (!_disposed)
                SetRequestError(Strings.HostedGit_SignInFailed);
        }
        finally
        {
            if (!_disposed)
                CanSignIn.Value = true;
        }
    }

    public async Task RefreshAsync()
    {
        if (_disposed || User is not { } user || Service is null)
            return;

        using var load = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _load?.Cancel();
        _load = load;
        IsLoading.Value = true;
        SetRequestError(null);
        try
        {
            var repositories = await Service.ListAsync(load.Token, user);
            if (_disposed || load.IsCancellationRequested || !ReferenceEquals(User, user))
                return;

            _loaded = true;
            RepositoryListUser = user;
            _all = repositories;
            NeedsSignIn.Value = false;
            UpdateFilter();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_disposed && !load.IsCancellationRequested && ReferenceEquals(User, user))
                ShowError(ex);
        }
        finally
        {
            if (ReferenceEquals(_load, load))
            {
                _load = null;
                if (!_disposed)
                    IsLoading.Value = false;
            }
        }
    }

    public async Task DeleteAsync(Guid repositoryId, AuthenticatedUser expectedUser)
    {
        if (_disposed || Service is null)
            return;

        try
        {
            await Service.DeleteAsync(repositoryId, _lifetime.Token, expectedUser);
        }
        catch (HostedGitApiException ex) when (ex.Error == HostedGitError.NotFound)
        {
            // The repository may already have been deleted from another client.
        }

        if (_disposed || !ReferenceEquals(User, expectedUser) || !ReferenceEquals(RepositoryListUser, expectedUser))
            return;

        _load?.Cancel();
        string id = repositoryId.ToString("D");
        _all = _all.Where(repo => !string.Equals(repo.Id, id, StringComparison.OrdinalIgnoreCase)).ToArray();
        UpdateFilter();
    }

    public void ShowError(Exception exception)
    {
        if (exception is HostedGitApiException { Error: HostedGitError.AuthenticationRequired })
        {
            NeedsSignIn.Value = true;
            SetRequestError(null);
        }
        else
        {
            SetRequestError(exception is HostedGitApiException ? exception.Message : Strings.HostedGit_RequestFailed);
        }
    }

    private void OnAccountChanged()
    {
        if (_disposed)
            return;

        _load?.Cancel();
        _load = null;
        IsLoading.Value = false;
        _loaded = false;
        RepositoryListUser = null;
        _all = [];
        _requestError = null;
        NeedsSignIn.Value = User is null;
        SelectedRepository.Value = null;
        UpdateFilter();
        if (_active)
            _ = RefreshAsync();
    }

    private void UpdateFilter()
    {
        string? selectionId = SelectedRepository.Value?.Id ?? _preferredId?.ToString("D");
        SearchWords words = SearchWords.Parse(Search.Value);
        IReadOnlyList<GitRepositorySummary> filtered = words.IsEmpty
            ? _all
            : _all.Where(repo => words.Match(repo.Name)).ToArray();
        Repositories.Value = filtered;
        SelectedRepository.Value = filtered.FirstOrDefault(repo => repo.Id == selectionId);

        Status.Value = _requestError
            ?? (
                !_loaded ? string.Empty
                : selectionId is not null && _all.All(repo => repo.Id != selectionId) && _preferredId is not null
                    ? Strings.HostedGit_NotFound
                : filtered.Count != 0 ? string.Empty
                : _all.Count == 0 ? Strings.HostedGit_NoRepositories
                : Strings.HostedGit_NoSearchResults
            );
    }

    private void SetRequestError(string? error)
    {
        _requestError = error;
        Status.Value = error ?? string.Empty;
    }

    public void Dispose()
    {
        _disposed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
        _disposables.Dispose();
    }
}
