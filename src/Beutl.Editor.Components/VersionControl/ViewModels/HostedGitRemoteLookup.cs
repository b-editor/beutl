using Beutl.Api;
using Beutl.Api.Objects;
using Beutl.Editor.VersionControl;

namespace Beutl.Editor.Components.VersionControl.ViewModels;

internal sealed class HostedGitRemoteLookup
{
    private Request? _request;

    // What the last lookup found, until the next one or Reset.
    public HostedGitRemoteUrl? Current { get; private set; }

    public void Reset()
    {
        _request = null;
        Current = null;
    }

    // The page of the repository at reference, a branch or a commit; null while no hosted remote is known.
    public Uri? GetWebUri(string? reference) => Current?.GetRepositoryUri(reference);

    // The branch whose page the editor opens: none while the head is detached.
    public static string? WebRefOf(WorkspaceStatus status) => status.IsDetachedHead ? null : status.Branch;

    public void Update(
        string? origin,
        BeutlApiApplication? api,
        CancellationToken lifetime,
        Action<Action> postToUi,
        Action<HostedGitRemoteUrl?> apply
    )
    {
        var request = new Request(origin, api?.AuthenticatedUser.Value, lifetime);
        if (_request == request)
            return;

        _request = request;
        HostedGitRemoteUrl.TryParse(origin, out HostedGitRemoteUrl? localMatch);
        Publish(localMatch, apply);
        if (
            localMatch is null
            && origin is not null
            && api is not null
            && request.Owner is not null
            && !lifetime.IsCancellationRequested
        )
        {
            _ = ResolveAndPublishAsync(request, api, postToUi, apply);
        }
    }

    private async Task ResolveAndPublishAsync(
        Request request,
        BeutlApiApplication api,
        Action<Action> postToUi,
        Action<HostedGitRemoteUrl?> apply
    )
    {
        try
        {
            var (remote, retry) = await HostedGitRemoteUrl
                .ResolveAsync(request.Origin, api, request.Lifetime)
                .ConfigureAwait(false);
            if (remote is null && !retry)
                return;

            postToUi(() =>
            {
                if (
                    ReferenceEquals(_request, request)
                    && !request.Lifetime.IsCancellationRequested
                    && ReferenceEquals(request.Owner, api.AuthenticatedUser.Value)
                )
                {
                    if (retry)
                        _request = null;
                    else
                        Publish(remote, apply);
                }
            });
        }
        catch (OperationCanceledException) when (request.Lifetime.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (request.Lifetime.IsCancellationRequested) { }
    }

    private void Publish(HostedGitRemoteUrl? remote, Action<HostedGitRemoteUrl?> apply)
    {
        Current = remote;
        apply(remote);
    }

    private sealed record Request(string? Origin, AuthenticatedUser? Owner, CancellationToken Lifetime);
}
