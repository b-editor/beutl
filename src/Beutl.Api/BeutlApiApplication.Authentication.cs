using System.Diagnostics;
using System.Net.Http.Headers;
using Beutl.Api.Clients;
using Beutl.Api.Objects;
using Beutl.Api.Services;
using Microsoft.Extensions.Logging;
using Refit;
using Activity = System.Diagnostics.Activity;

namespace Beutl.Api;

public partial class BeutlApiApplication
{
    // Raised when the server rejects the saved refresh token. The user is signed out by then.
    internal event EventHandler? SignInRejected;

    private void HandleAuthenticatedUserChanged(AuthenticatedUser? user)
    {
        CancellationTokenSource? previousSession;
        lock (_authenticationGate)
        {
            previousSession = _authenticationSessionCts;
            _authenticationSessionCts = user is null ? null : new CancellationTokenSource();
            _authenticationGeneration++;
            _authenticationAttemptVersion++;
            if (user is null)
            {
                ClearAuthorization();
            }
            else
            {
                SetAuthorization(user.GetAuthenticationState().Response);
            }
        }

        previousSession?.Cancel();
        previousSession?.Dispose();
    }

    private long BeginAuthenticationAttempt()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_authenticationGate)
            return ++_authenticationAttemptVersion;
    }

    private void CommitAuthenticatedUser(
        AuthenticatedUser user,
        long authenticationAttempt,
        bool persist,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_authenticationGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_authenticationAttemptVersion != authenticationAttempt)
                throw new AuthenticationRequiredException();

            if (persist)
                _persistAuthenticatedUser(user);
            _authenticatedUser.Value = user;
        }
    }

    private void SetAuthorization(AuthResponse response)
        => _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(response.AuthorizationScheme, response.Token);

    private void ClearAuthorization()
        => _httpClient.DefaultRequestHeaders.Authorization = null;

    // Callers hold _authenticationGate.
    private void ClearAuthenticatedUser_NoLock()
    {
        _authenticationAttemptVersion++;
        _authenticatedUser.Value = null;
    }

    private bool IsAuthenticationSessionCurrent(AuthenticatedUser user, long generation)
    {
        return !_disposed
            && generation == _authenticationGeneration
            && _authenticationSessionCts is not null
            && ReferenceEquals(_authenticatedUser.Value, user);
    }

    internal async Task<AuthenticatedApiResult<T>> SendAuthenticatedAsync<T>(
        Func<string, CancellationToken, Task<T>> send,
        CancellationToken cancellationToken,
        AuthenticatedUser? expectedUser = null)
    {
        ArgumentNullException.ThrowIfNull(send);
        cancellationToken.ThrowIfCancellationRequested();
        expectedUser ??= AiAuthenticatedRequestScope.Current;

        using AuthenticatedSessionContext context = await CreateAuthenticatedSessionAsync(
                expectedUser,
                cancellationToken)
            .ConfigureAwait(false);
        using IDisposable proofScope = NativeProofHandler.EnterAuthenticationScope(context.Authentication);
        try
        {
            T value = await send(context.Authorization, context.CancellationToken).ConfigureAwait(false);
            try
            {
                EnsureAuthenticationSessionCurrent(context, cancellationToken);
            }
            catch (AuthenticationRequiredException ex)
            {
                // The endpoint already returned. Its job may have been reserved even though the
                // authentication generation changed before the caller could observe the result.
                throw new AuthenticationRequiredException(
                    currentAttemptReservationIsKnownAbsent: false,
                    ex);
            }
            return new AuthenticatedApiResult<T>(value, context.User);
        }
        catch (OperationCanceledException) when (
            context.AuthenticationToken.IsCancellationRequested
            && !context.ApplicationToken.IsCancellationRequested
            && !cancellationToken.IsCancellationRequested)
        {
            // Cancellation can race with the server accepting the request. Keep any idempotency
            // key until an authoritative endpoint response says that no job was reserved.
            throw new AuthenticationRequiredException(
                currentAttemptReservationIsKnownAbsent: false);
        }
    }

    private async ValueTask<AuthenticatedSessionContext> CreateAuthenticatedSessionAsync(
        AuthenticatedUser? expectedUser,
        CancellationToken cancellationToken)
    {
        using CancellationTokenSource lifetimeCts = CreateLifetimeLinkedTokenSource(cancellationToken);
        CancellationToken token = lifetimeCts.Token;
        AuthenticatedUser user;
        lock (_authenticationGate)
        {
            user = _authenticatedUser.Value ?? throw new AuthenticationRequiredException();
            if (expectedUser is not null && !ReferenceEquals(user, expectedUser))
                throw new AuthenticationRequiredException();
        }

        await user.RefreshAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();

        lock (_disposeGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            lock (_authenticationGate)
            {
                if (!ReferenceEquals(_authenticatedUser.Value, user)
                    || _authenticationSessionCts is null)
                {
                    throw new AuthenticationRequiredException();
                }

                long generation = _authenticationGeneration;
                CancellationToken authenticationToken = _authenticationSessionCts.Token;
                CancellationToken applicationToken = _lifetimeCts.Token;
                var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken,
                    applicationToken,
                    authenticationToken);
                return new AuthenticatedSessionContext(
                    user,
                    generation,
                    user.GetAuthenticationState().Response,
                    authenticationToken,
                    applicationToken,
                    linkedCancellation);
            }
        }
    }

    private void EnsureAuthenticationSessionCurrent(
        AuthenticatedSessionContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        context.ApplicationToken.ThrowIfCancellationRequested();
        lock (_authenticationGate)
        {
            if (!IsAuthenticationSessionCurrent(context.User, context.Generation))
                throw new AuthenticationRequiredException();
        }
    }

    internal void CommitForAuthenticatedUser(
        AuthenticatedUser user,
        Action commit,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(commit);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_authenticationGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!ReferenceEquals(_authenticatedUser.Value, user)
                || _authenticationSessionCts is null)
            {
                throw new AuthenticationRequiredException();
            }

            cancellationToken.ThrowIfCancellationRequested();
            commit();
        }
    }

    public void SignOut(bool deleteFile = true)
    {
        lock (_authenticationGate)
        {
            ClearAuthenticatedUser_NoLock();
        }
        if (deleteFile)
        {
            string fileName = UserFilePath;
            if (File.Exists(fileName))
            {
                File.Delete(fileName);
            }
        }
    }

    internal async ValueTask RefreshAuthenticatedUserAsync(
        AuthenticatedUser user,
        bool force,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        cancellationToken.ThrowIfCancellationRequested();
        using CancellationTokenSource lifetimeCts = CreateLifetimeLinkedTokenSource(cancellationToken);
        CancellationToken applicationToken = lifetimeCts.Token;
        long authenticationGeneration;
        CancellationToken sessionToken;
        CancellationTokenSource linkedCts;
        lock (_authenticationGate)
        {
            authenticationGeneration = _authenticationGeneration;
            if (_disposed
                || !ReferenceEquals(_authenticatedUser.Value, user)
                || _authenticationSessionCts is null)
            {
                throw new AuthenticationRequiredException();
            }

            sessionToken = _authenticationSessionCts.Token;
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                applicationToken,
                sessionToken);
        }

        using (linkedCts)
        {
            CancellationToken token = linkedCts.Token;
            bool gateEntered = false;
            try
            {
                await _authenticationRefreshGate.WaitAsync(token).ConfigureAwait(false);
                gateEntered = true;
                token.ThrowIfCancellationRequested();
                lock (_authenticationGate)
                {
                    if (!IsAuthenticationSessionCurrent(user, authenticationGeneration))
                        throw new AuthenticationRequiredException();
                }

                await RefreshUnderGateAsync(user, force, authenticationGeneration, sessionToken, token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (
                sessionToken.IsCancellationRequested
                && !applicationToken.IsCancellationRequested
                && !cancellationToken.IsCancellationRequested)
            {
                throw new AuthenticationRequiredException();
            }
            finally
            {
                if (gateEntered)
                {
                    _authenticationRefreshGate.Release();
                }
            }
        }
    }

    // Another process may have saved a newer token for this account since it was read; that token wins. A
    // different account in the file means this session has been replaced.
    private async ValueTask<(AuthResponse Response, DateTime WriteTime)> ReconcileWithUserFileAsync(
        AuthenticatedUser user,
        AuthResponse response,
        DateTime writeTime,
        CancellationToken token)
    {
        string fileName = UserFilePath;
        if (File.Exists(fileName))
        {
            DateTime lastWriteTime = File.GetLastWriteTimeUtc(fileName);
            if (writeTime < lastWriteTime)
            {
                AuthenticatedUser? fileUser = await ReadUserAsync(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (fileUser?.Profile.Id == user.Profile.Id)
                {
                    (response, writeTime) = fileUser.GetAuthenticationState();
                }
                else if (fileUser is not null)
                {
                    SignOutIfCurrent(user);
                    throw new InvalidOperationException(
                        "The user may have been changed in another process.");
                }
            }
        }

        return (response, writeTime);
    }

    // Runs with _authenticationRefreshGate held. token is canceled by the caller, by shutdown and by the end of the
    // session; sessionToken only by the end of the session.
    private async Task RefreshUnderGateAsync(
        AuthenticatedUser user,
        bool force,
        long authenticationGeneration,
        CancellationToken sessionToken,
        CancellationToken token)
    {
        using Activity? activity = ActivitySource.StartActivity(
            "AuthenticatedUser.Refresh",
            ActivityKind.Client);
        (AuthResponse response, DateTime writeTime) = user.GetAuthenticationState();
        (response, writeTime) = await ReconcileWithUserFileAsync(user, response, writeTime, token)
            .ConfigureAwait(false);
        bool isExpired = response.Expiration < DateTime.UtcNow;
        activity?.SetTag("force", force);
        activity?.SetTag("is_expired", isExpired);
        if (!force && !isExpired)
        {
            CommitRefreshedState(user, authenticationGeneration, response, writeTime, token);
            return;
        }

        // The server accepts a refresh token once, and ends the sign-in on every device when one is sent again. Every
        // Beutl process of this home holds the same saved token, so one of them sends it while the others wait here and
        // then read the token it saved.
        using FileStream userFileLock = await PackageFileLock.AcquireAsync(UserFilePath + ".lock", token)
            .ConfigureAwait(false);
        (response, writeTime) = await ReconcileWithUserFileAsync(user, response, writeTime, token)
            .ConfigureAwait(false);
        if (!force && response.Expiration >= DateTime.UtcNow)
        {
            CommitRefreshedState(user, authenticationGeneration, response, writeTime, token);
            return;
        }

        token.ThrowIfCancellationRequested();
        // For the same reason, a request that is sent is carried through to the saved file: a caller that gives up
        // must not discard the new token. Only shutdown and the end of the session stop it.
        using CancellationTokenSource exchangeCts = CreateLifetimeLinkedTokenSource(sessionToken);
        try
        {
            response = await RequestNewTokensAsync(response, exchangeCts.Token).ConfigureAwait(false);
        }
        catch (ApiException ex)
        {
            if (await IsInvalidRefreshTokenAsync(ex).ConfigureAwait(false))
                EndRejectedSignIn(user, writeTime);
            throw;
        }

        activity?.AddEvent(new("Refreshed"));
        CommitRefreshedState(user, authenticationGeneration, response, writeTime, exchangeCts.Token);
        SaveUser(user);
        activity?.AddEvent(new("Saved"));
        token.ThrowIfCancellationRequested();
    }

    private Task<AuthResponse> RequestNewTokensAsync(AuthResponse response, CancellationToken token)
    {
        return response.DpopPrivateKey is not null
            ? NativeOAuthClient.RefreshAsync(_httpClient, response, token)
            : Account.Refresh(
                new RefreshTokenRequest
                {
                    RefreshToken = response.RefreshToken,
                    Token = response.Token,
                },
                token);
    }

    private static async ValueTask<bool> IsInvalidRefreshTokenAsync(ApiException exception)
    {
        try
        {
            ApiErrorResponse? error = await exception.GetContentAsAsync<ApiErrorResponse>().ConfigureAwait(false);
            return error?.ErrorCode == ApiErrorCode.InvalidRefreshToken;
        }
        catch (Exception ex)
        {
            // An error that cannot be read is not evidence that the saved sign-in is invalid.
            s_logger.LogWarning(ex, "Could not read the error of a failed token refresh.");
            return false;
        }
    }

    // No later request can succeed with a refresh token the server has rejected. End the sign-in here, once, instead
    // of letting each request fail on the same token, and let the application offer to sign in again.
    private void EndRejectedSignIn(AuthenticatedUser user, DateTime writeTime)
    {
        if (!SignOutIfCurrent(user))
            return;

        try
        {
            // A file written since belongs to a sign-in another process completed.
            string fileName = UserFilePath;
            if (File.Exists(fileName) && File.GetLastWriteTimeUtc(fileName) <= writeTime)
                File.Delete(fileName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            s_logger.LogWarning(ex, "Could not delete the rejected sign-in.");
        }

        SignInRejected?.Invoke(this, EventArgs.Empty);
    }

    private void CommitRefreshedState(
        AuthenticatedUser user,
        long authenticationGeneration,
        AuthResponse response,
        DateTime writeTime,
        CancellationToken token)
    {
        lock (_authenticationGate)
        {
            token.ThrowIfCancellationRequested();
            if (!IsAuthenticationSessionCurrent(user, authenticationGeneration))
                throw new AuthenticationRequiredException();

            user.CommitAuthenticationState(response, writeTime);
            SetAuthorization(response);
        }
    }

    private bool SignOutIfCurrent(AuthenticatedUser user)
    {
        lock (_authenticationGate)
        {
            if (!ReferenceEquals(_authenticatedUser.Value, user))
                return false;

            ClearAuthenticatedUser_NoLock();
            return true;
        }
    }
}
