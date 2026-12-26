using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Api.Clients;
using Beutl.Api.Objects;
using Beutl.Api.Services;
using Activity = System.Diagnostics.Activity;

namespace Beutl.Api;

public partial class BeutlApiApplication
{
    private static string UserFilePath => Path.Combine(Helper.AppRoot, UserFileName);

    // Signing out deletes user.json, which every Beutl process of this home shares. A session that has read or saved the
    // file and finds it gone was signed out by another process: it ends too, as writing the file again would undo that
    // sign-out. Callers hold user.json.lock. Without it, the file can be missing for a moment while another process
    // replaces it.
    private bool EndIfSignedOutElsewhere(AuthenticatedUser user)
    {
        if (!user.HasSavedFile || File.Exists(UserFilePath))
            return false;

        // Set first: a restore that fails on the ended session reads it.
        user.SignedOutElsewhere = true;
        SignOutIfCurrent(user);
        return true;
    }

    private void SaveUser(AuthenticatedUser user)
    {
        lock (_authenticationGate)
        {
            if (_disposed || !ReferenceEquals(_authenticatedUser.Value, user))
                return;

            // The exchange with the server can take seconds, and SignOut does not take user.json.lock.
            if (EndIfSignedOutElsewhere(user))
                throw new AuthenticationRequiredException();

            _persistAuthenticatedUser(user);
        }
    }

    // Saves the user of a restore. Another process may have refreshed the token since this one read the
    // file. Its token is taken over here: saving the one read at startup would replace it with a token the server
    // no longer accepts.
    private async Task SaveRestoredUserAsync(AuthenticatedUser user, CancellationToken token)
    {
        using FileStream userFileLock = await PackageFileLock
            .AcquireAsync(UserFilePath + ".lock", token)
            .ConfigureAwait(false);
        (AuthResponse response, DateTime writeTime) = user.GetAuthenticationState();
        (AuthResponse saved, DateTime savedTime) = await ReconcileWithUserFileAsync(user, response, writeTime, token)
            .ConfigureAwait(false);
        lock (_authenticationGate)
        {
            if (_disposed || !ReferenceEquals(_authenticatedUser.Value, user))
                return;

            if (EndIfSignedOutElsewhere(user))
                return;

            if (savedTime != writeTime)
            {
                user.CommitAuthenticationState(saved, savedTime);
                SetAuthorization(saved);
            }

            _persistAuthenticatedUser(user);
        }
    }

    private void PersistAuthenticatedUser(AuthenticatedUser user)
    {
        (AuthResponse response, DateTime _) = user.GetAuthenticationState();
        string fileName = UserFilePath;
        string directory = Path.GetDirectoryName(fileName)!;
        Directory.CreateDirectory(directory);
        string temporaryPath = Path.Combine(directory, $".{Path.GetFileName(fileName)}.{Guid.NewGuid():N}.tmp");
        try
        {
            var obj = new JsonObject
            {
                ["token"] = response.Token,
                ["refresh_token"] = response.RefreshToken,
                ["dpop_private_key"] = response.DpopPrivateKey is { } key ? _deviceKeys.Protect(key) : null,
                ["expiration"] = response.Expiration,
                ["profile"] = JsonSerializer.SerializeToNode(user.Profile.Response.Value),
            };
            var streamOptions = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = 4096,
                Options = FileOptions.WriteThrough,
            };
            if (!OperatingSystem.IsWindows())
            {
                streamOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }
            using (var stream = new FileStream(temporaryPath, streamOptions))
            {
                using (var writer = new Utf8JsonWriter(stream))
                {
                    obj.WriteTo(writer);
                    writer.Flush();
                }
                stream.Flush(true);
            }
            PrivateDurableFile.MoveOverOpenFile(temporaryPath, fileName);
        }
        finally
        {
            File.Delete(temporaryPath);
        }

        user.SetWriteTime(File.GetLastWriteTimeUtc(fileName));
        user.HasSavedFile = true;
    }

    public async Task RestoreUserAsync(Activity? activity, CancellationToken cancellationToken)
    {
        using CancellationTokenSource lifetimeCts = CreateLifetimeLinkedTokenSource(cancellationToken);
        CancellationToken token = lifetimeCts.Token;
        using (await Lock.LockAsync(token))
        {
            long authenticationAttempt = BeginAuthenticationAttempt();
            activity?.AddEvent(new("Entered_AsyncLock"));

            AuthenticatedUser? user = await ReadUserAsync(token);
            if (user != null)
            {
                CommitAuthenticatedUser(user, authenticationAttempt, persist: false, token);
                try
                {
                    // Before the server is needed, so that a key which an earlier version saved unencrypted does not stay
                    // so until a start with a connection.
                    await SaveRestoredUserAsync(user, token);
                    await user.RefreshAsync(token);
                    await user.Profile.RefreshAsync(token, self: true);
                    token.ThrowIfCancellationRequested();
                    await SaveRestoredUserAsync(user, token);
                }
                // Signed out by another process while this one started: as at a start after that sign-out, nobody is
                // signed in and nothing has failed.
                catch (AuthenticationRequiredException) when (user.SignedOutElsewhere) { }
                catch
                {
                    SignOutIfCurrent(user);
                    throw;
                }
            }
        }
    }

    // Null when nobody is saved. Throws DeviceKeyUnavailableException when the system does not give the saved key back.
    public async ValueTask<AuthenticatedUser?> ReadUserAsync(CancellationToken cancellationToken)
    {
        using CancellationTokenSource lifetimeCts = CreateLifetimeLinkedTokenSource(cancellationToken);
        CancellationToken token = lifetimeCts.Token;
        token.ThrowIfCancellationRequested();
        string fileName = UserFilePath;
        if (File.Exists(fileName))
        {
            // First the time: when another process saves in between, the file then looks changed and is read again.
            DateTime lastWriteTime = File.GetLastWriteTimeUtc(fileName);
            JsonNode? node;
            // Share delete too: without it, Windows refuses this read during a save, and the save while this reads.
            // Read as text, which follows a byte order mark: from the stream, the parser takes UTF-8 only.
            using (
                var reader = new StreamReader(
                    new FileStream(
                        fileName,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.Read | FileShare.Delete,
                        bufferSize: 4096,
                        FileOptions.Asynchronous
                    )
                )
            )
            {
                node = JsonNode.Parse(await reader.ReadToEndAsync(token));
            }

            token.ThrowIfCancellationRequested();

            if (node != null)
            {
                ProfileResponse? profile = JsonSerializer.Deserialize<ProfileResponse>(node["profile"]);
                string? persistedToken = (string?)node["token"];
                string? refreshToken = (string?)node["refresh_token"];
                string? savedKey = (string?)node["dpop_private_key"];
                var expiration = (DateTime?)node["expiration"];

                if (profile != null && persistedToken != null && refreshToken != null && expiration.HasValue)
                {
                    // On another thread, and without waiting for it at shutdown, as the system may be asking the user.
                    string? privateKey = savedKey is null
                        ? null
                        : await Task.Run(() => _deviceKeys.Unprotect(savedKey), token).WaitAsync(token);
                    return new AuthenticatedUser(
                        new Profile(profile, this),
                        new AuthResponse
                        {
                            Expiration = expiration.Value,
                            RefreshToken = refreshToken,
                            Token = persistedToken,
                            DpopPrivateKey = privateKey,
                        },
                        this,
                        lastWriteTime
                    )
                    {
                        HasSavedFile = true,
                    };
                }
            }
        }

        return null;
    }
}
