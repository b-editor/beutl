using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Api;
using Beutl.Api.Clients;
using Beutl.Api.Objects;
using Beutl.Api.Services;
using Beutl.Api.Services.KeyProtection;
using Beutl.UnitTests.TestInfrastructure;
using Refit;

namespace Beutl.UnitTests.Api;

[TestFixture]
public class NativeOAuthTests
{
    private static byte[] Decode(string value) =>
        Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/').PadRight((value.Length + 3) / 4 * 4, '='));

    [Test]
    public void Authorization_UsesS256AndPublicNativeClientWithoutASecret()
    {
        NativeAuthorization authorization = NativeOAuthClient.CreateAuthorization(
            "https://example.test",
            "http://127.0.0.1:42000/__/auth/handler/"
        );
        var query = System.Web.HttpUtility.ParseQueryString(authorization.Uri.Query);
        Assert.Multiple(() =>
        {
            Assert.That(query["client_id"], Is.EqualTo("beutl-desktop"));
            Assert.That(query["client_secret"], Is.Null);
            Assert.That(query["code_challenge_method"], Is.EqualTo("S256"));
            Assert.That(query["code_challenge"], Is.EqualTo(NativeProofKey.Hash(authorization.Verifier)));
            Assert.That(query["dpop_jkt"], Is.EqualTo(NativeProofKey.Thumbprint(authorization.PrivateKey)));
            Assert.That(query["state"], Is.EqualTo(authorization.State));
            Assert.That(
                authorization.State,
                Is.Not.EqualTo(
                    NativeOAuthClient
                        .CreateAuthorization("https://example.test", "http://127.0.0.1:42000/__/auth/handler/")
                        .State
                )
            );
        });
    }

    [Test]
    public void Proof_IsVerifiableWithOnlyThePublicKeyAndBindsTheToken()
    {
        string key = NativeProofKey.Create();
        string[] parts = NativeProofKey
            .Sign(key, HttpMethod.Get, new Uri("https://example.test/api/v3/user?x=1#fragment"), "access-token")
            .Split('.');
        using var header = JsonDocument.Parse(Decode(parts[0]));
        using var claims = JsonDocument.Parse(Decode(parts[1]));
        JsonElement jwk = header.RootElement.GetProperty("jwk");
        using var publicKey = ECDsa.Create(
            new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint
                {
                    X = Decode(jwk.GetProperty("x").GetString()!),
                    Y = Decode(jwk.GetProperty("y").GetString()!),
                },
            }
        );
        Assert.Multiple(() =>
        {
            Assert.That(
                publicKey.VerifyData(
                    Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"),
                    Decode(parts[2]),
                    HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation
                ),
                Is.True
            );
            Assert.That(jwk.TryGetProperty("d", out _), Is.False);
            Assert.That(header.RootElement.GetProperty("typ").GetString(), Is.EqualTo("dpop+jwt"));
            Assert.That(
                claims.RootElement.GetProperty("htu").GetString(),
                Is.EqualTo("https://example.test/api/v3/user")
            );
            Assert.That(
                claims.RootElement.GetProperty("ath").GetString(),
                Is.EqualTo(NativeProofKey.Hash("access-token"))
            );
            Assert.That(claims.RootElement.GetProperty("htm").GetString(), Is.EqualTo("GET"));
        });
    }

    [Test]
    public async Task Transport_SignsEveryRequestWithoutDisposingItsUpload()
    {
        var proofs = new List<string>();
        using var transport = new HttpClient(
            new CallbackHandler(async request =>
            {
                proofs.Add(request.Headers.GetValues("DPoP").Single());
                Assert.That(await request.Content!.ReadAsStringAsync(), Is.EqualTo("upload"));
                return new HttpResponseMessage(HttpStatusCode.OK);
            })
        );
        var auth = new AuthResponse
        {
            Token = "access-token",
            RefreshToken = "refresh-token",
            Expiration = DateTime.UtcNow.AddMinutes(5),
            DpopPrivateKey = NativeProofKey.Create(),
        };
        using var client = new HttpClient(
            new NativeProofHandler(transport, () => auth, new Uri("https://example.test"))
        );
        for (int i = 0; i < 2; i++)
        {
            using var content = new StringContent("upload");
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://example.test/api/upload")
            {
                Content = content,
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("DPoP", auth.Token);
            using var response = await client.SendAsync(request);
            Assert.That(await content.ReadAsStringAsync(), Is.EqualTo("upload"));
        }
        Assert.That(proofs[0], Is.Not.EqualTo(proofs[1]));
    }

    [Test]
    public async Task CodeExchange_DoesNotSendThePreviousAccountsAuthorization()
    {
        NativeAuthorization authorization = NativeOAuthClient.CreateAuthorization(
            "https://example.test",
            "http://127.0.0.1:42000/__/auth/handler/"
        );
        using var transport = new HttpClient(
            new CallbackHandler(async request =>
            {
                Assert.That(request.Headers.Authorization, Is.Null);
                var form = System.Web.HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync());
                Assert.That(form["code_verifier"], Is.EqualTo(authorization.Verifier));
                using var claims = JsonDocument.Parse(Decode(request.Headers.GetValues("DPoP").Single().Split('.')[1]));
                Assert.That(claims.RootElement.TryGetProperty("ath", out _), Is.False);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"access_token":"new-access","refresh_token":"new-refresh","token_type":"DPoP","expires_in":900}"""
                    ),
                };
            })
        );
        using var client = new HttpClient(
            new NativeProofHandler(transport, () => null, new Uri("https://example.test"))
        )
        {
            BaseAddress = new Uri("https://example.test"),
        };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "old-account-token");
        var response = await NativeOAuthClient.ExchangeAsync(client, authorization, "code", CancellationToken.None);
        Assert.That(response.DpopPrivateKey, Is.EqualTo(authorization.PrivateKey));
        Assert.That(response.AuthorizationScheme, Is.EqualTo("DPoP"));
    }

    [Test]
    public async Task Loopback_RejectsWrongStateOrIssuerAndWaitsForTheMatchingCallback()
    {
        string uri = $"http://127.0.0.1:{LoopbackAuthorizationListener.GetRandomUnusedPort()}/__/auth/handler/";
        using var listener = LoopbackAuthorizationListener.StartListener(uri);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task<string> code = LoopbackAuthorizationListener.GetResponseFromListener(
            listener,
            "expected",
            "https://example.test/api/auth",
            timeout.Token
        );
        using var client = new HttpClient();
        using var invalidState = await client.GetAsync(
            $"{uri}?state=wrong&iss=https%3A%2F%2Fexample.test%2Fapi%2Fauth&code=stolen",
            timeout.Token
        );
        Assert.That(invalidState.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        using var invalidIssuer = await client.GetAsync(
            $"{uri}?state=expected&iss=https%3A%2F%2Fother.test&code=stolen",
            timeout.Token
        );
        Assert.That(invalidIssuer.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        using var valid = await client.GetAsync(
            $"{uri}?state=expected&iss=https%3A%2F%2Fexample.test%2Fapi%2Fauth&code=valid",
            timeout.Token
        );
        Assert.That(await code, Is.EqualTo("valid"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task AuthenticatedRequests_KeepTheirCapturedTokenAndKeyWhenTheSessionIsUpdated(bool replaceKey)
    {
        var original = new AuthResponse
        {
            Token = "original-access",
            RefreshToken = "original-refresh",
            Expiration = DateTime.UtcNow.AddHours(1),
            DpopPrivateKey = NativeProofKey.Create(),
        };
        var updated = new AuthResponse
        {
            Token = "updated-access",
            RefreshToken = "updated-refresh",
            Expiration = DateTime.UtcNow.AddHours(1),
            DpopPrivateKey = replaceKey ? NativeProofKey.Create() : original.DpopPrivateKey,
        };
        var sent = new List<string>();
        using var transport = new HttpClient(
            new CallbackHandler(request =>
            {
                string token = request.Headers.Authorization!.Parameter!;
                AuthResponse expected = token == original.Token ? original : updated;
                string[] proof = request.Headers.GetValues("DPoP").Single().Split('.');
                using var header = JsonDocument.Parse(Decode(proof[0]));
                using var claims = JsonDocument.Parse(Decode(proof[1]));
                Assert.That(
                    NativeProofKey.Hash(header.RootElement.GetProperty("jwk").GetRawText()),
                    Is.EqualTo(NativeProofKey.Thumbprint(expected.DpopPrivateKey!))
                );
                Assert.That(claims.RootElement.GetProperty("ath").GetString(), Is.EqualTo(NativeProofKey.Hash(token)));
                sent.Add(token);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            })
        );
        await using var app = new BeutlApiApplication(
            transport,
            new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()),
            new Beutl.Configuration.ViewConfig(),
            new Beutl.Configuration.UpdateConfig()
        );
        var user = new AuthenticatedUser(
            new Profile(ApiTestAuthentication.CreateProfileResponse(), app),
            original,
            app,
            DateTime.MaxValue
        );
        ApiTestAuthentication.SignIn(app, user);
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        async Task<HttpStatusCode> Send(string authorization, CancellationToken token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v3/user");
            request.Headers.Authorization = AuthenticationHeaderValue.Parse(authorization);
            using var response = await app.HttpClient.SendAsync(request, token);
            return response.StatusCode;
        }
        var pending = app.SendAuthenticatedAsync(
            async (authorization, token) =>
            {
                captured.TrySetResult();
                await release.Task.WaitAsync(token);
                return await Send(authorization, token);
            },
            timeout.Token
        );
        await captured.Task.WaitAsync(timeout.Token);
        user.CommitAuthenticationState(updated, DateTime.MaxValue);
        try
        {
            await app.SendAuthenticatedAsync(Send, timeout.Token);
        }
        finally
        {
            release.TrySetResult();
        }
        await pending;
        Assert.That(sent, Is.EqualTo(new[] { updated.Token, original.Token }));
    }

    [Test]
    public async Task Transport_RejectsDeviceCredentialsForAnotherOrigin()
    {
        bool sent = false;
        using var transport = new HttpClient(
            new CallbackHandler(_ =>
            {
                sent = true;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            })
        );
        var auth = new AuthResponse
        {
            Token = "access",
            RefreshToken = "refresh",
            Expiration = DateTime.UtcNow.AddHours(1),
            DpopPrivateKey = NativeProofKey.Create(),
        };
        using var client = new HttpClient(
            new NativeProofHandler(transport, () => auth, new Uri("https://example.test"))
        );
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://other.test/private");
        request.Headers.Authorization = new AuthenticationHeaderValue("DPoP", auth.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SendAsync(request));
        Assert.That(sent, Is.False);
    }

    [TestCase("DPoP")]
    [TestCase("Bearer")]
    public async Task Refresh_UsesTheRefreshGrantAndRequiresBoundTokens(string tokenType)
    {
        var auth = new AuthResponse
        {
            Token = "access",
            RefreshToken = "refresh",
            Expiration = DateTime.UtcNow.AddHours(1),
            DpopPrivateKey = NativeProofKey.Create(),
        };
        using var transport = new HttpClient(
            new CallbackHandler(async request =>
            {
                var form = System.Web.HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync());
                Assert.That(form["grant_type"], Is.EqualTo("refresh_token"));
                Assert.That(form["refresh_token"], Is.EqualTo(auth.RefreshToken));
                Assert.That(form["client_id"], Is.EqualTo("beutl-desktop"));
                Assert.That(request.Headers.Authorization, Is.Null);
                using var claims = JsonDocument.Parse(Decode(request.Headers.GetValues("DPoP").Single().Split('.')[1]));
                Assert.That(claims.RootElement.TryGetProperty("ath", out _), Is.False);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(
                            new
                            {
                                access_token = "new-access",
                                refresh_token = "new-refresh",
                                token_type = tokenType,
                                expires_in = 900,
                            }
                        )
                    ),
                };
            })
        );
        using var client = new HttpClient(
            new NativeProofHandler(transport, () => auth, new Uri("https://example.test"))
        )
        {
            BaseAddress = new Uri("https://example.test"),
        };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("DPoP", auth.Token);
        if (tokenType == "Bearer")
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                NativeOAuthClient.RefreshAsync(client, auth, CancellationToken.None)
            );
        else
        {
            AuthResponse refreshed = await NativeOAuthClient.RefreshAsync(client, auth, CancellationToken.None);
            Assert.That(refreshed.Token, Is.EqualTo("new-access"));
            Assert.That(refreshed.RefreshToken, Is.EqualTo("new-refresh"));
            Assert.That(refreshed.DpopPrivateKey, Is.EqualTo(auth.DpopPrivateKey));
        }
    }

    [TestCase(HttpStatusCode.BadRequest, "invalid_grant", true)]
    [TestCase(HttpStatusCode.BadRequest, "invalid_dpop_proof", false)]
    [TestCase(HttpStatusCode.ServiceUnavailable, "temporarily_unavailable", false)]
    public async Task Refresh_OnlyInvalidGrantsUseTheExistingSignInRecovery(
        HttpStatusCode status,
        string error,
        bool invalidGrant
    )
    {
        using var client = new HttpClient(
            new CallbackHandler(_ =>
                Task.FromResult(
                    new HttpResponseMessage(status)
                    {
                        Content = new StringContent(
                            JsonSerializer.Serialize(new { error }),
                            Encoding.UTF8,
                            "application/json"
                        ),
                    }
                )
            )
        )
        {
            BaseAddress = new Uri("https://example.test"),
        };
        var auth = new AuthResponse
        {
            Token = "access",
            RefreshToken = "refresh",
            Expiration = DateTime.UtcNow.AddHours(1),
            DpopPrivateKey = NativeProofKey.Create(),
        };
        if (invalidGrant)
        {
            var failure = await Assert.ThrowsAsync<ApiException>(() =>
                NativeOAuthClient.RefreshAsync(client, auth, CancellationToken.None)
            );
            Assert.That(
                (await failure!.GetContentAsAsync<ApiErrorResponse>())?.ErrorCode,
                Is.EqualTo(ApiErrorCode.InvalidRefreshToken)
            );
        }
        else
            await Assert.ThrowsAsync<HttpRequestException>(() =>
                NativeOAuthClient.RefreshAsync(client, auth, CancellationToken.None)
            );
    }

    [Test]
    [NonParallelizable]
    public async Task Refresh_KeepsTheNewTokensWhenItsCallerGivesUp()
    {
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var respond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int requests = 0;
        using var transport = new HttpClient(
            new CallbackHandler(async _ =>
            {
                Interlocked.Increment(ref requests);
                sent.TrySetResult();
                await respond.Task;
                return TokenResponse("new");
            })
        );
        var saved = new List<string>();
        await using var app = CreateApp(transport, user =>
            saved.Add(user.GetAuthenticationState().Response.RefreshToken)
        );
        AuthenticatedUser user = SignInExpired(app, DateTime.MaxValue);
        using var caller = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        Task refresh = user.RefreshAsync(caller.Token).AsTask();
        await sent.Task.WaitAsync(timeout.Token);
        caller.Cancel();
        respond.TrySetResult();

        await Assert.CatchAsync<OperationCanceledException>(async () => await refresh);
        Assert.That(user.GetAuthenticationState().Response.RefreshToken, Is.EqualTo("new-refresh"));
        Assert.That(saved, Is.EqualTo(new[] { "new-refresh" }));
        await user.RefreshAsync(timeout.Token);
        Assert.That(requests, Is.EqualTo(1));
    }

    [Test]
    [NonParallelizable]
    public async Task Refresh_EndsTheSignInOnceWhenTheServerRejectsItsToken()
    {
        int requests = 0;
        using var transport = new HttpClient(
            new CallbackHandler(_ =>
            {
                Interlocked.Increment(ref requests);
                return Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent(
                            JsonSerializer.Serialize(
                                new { error = "invalid_grant", error_description = "invalid refresh token" }
                            ),
                            Encoding.UTF8,
                            "application/json"
                        ),
                    }
                );
            })
        );
        await using var app = CreateApp(transport);
        AuthenticatedUser user = SignInExpired(app, DateTime.MaxValue);
        int rejected = 0;
        app.SignInRejected += (_, _) => rejected++;

        await Assert.ThrowsAsync<ApiException>(async () => await user.RefreshAsync(CancellationToken.None));
        await Assert.ThrowsAsync<AuthenticationRequiredException>(async () =>
            await user.RefreshAsync(CancellationToken.None)
        );

        Assert.Multiple(() =>
        {
            Assert.That(rejected, Is.EqualTo(1));
            Assert.That(requests, Is.EqualTo(1));
        });
    }

    [Test]
    [NonParallelizable]
    public async Task Refresh_UsesTheTokensAnotherProcessSavedWhileItWaited()
    {
        int requests = 0;
        using var transport = new HttpClient(
            new CallbackHandler(_ =>
            {
                Interlocked.Increment(ref requests);
                return Task.FromResult(TokenResponse("new"));
            })
        );
        await using var app = CreateApp(transport);
        File.Delete(UserFile);
        try
        {
            AuthenticatedUser user = SignInExpired(app, DateTime.UtcNow.AddMinutes(-1));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Task refresh;
            using (PackageFileLock.Acquire(UserFile + ".lock"))
            {
                refresh = user.RefreshAsync(timeout.Token).AsTask();
                await Task.Delay(200, timeout.Token);
                Assert.That(refresh.IsCompleted, Is.False);
                File.WriteAllText(
                    UserFile,
                    new JsonObject
                    {
                        ["token"] = "other-access",
                        ["refresh_token"] = "other-refresh",
                        ["dpop_private_key"] = user.GetAuthenticationState().Response.DpopPrivateKey,
                        ["expiration"] = DateTime.UtcNow.AddMinutes(10),
                        ["profile"] = JsonSerializer.SerializeToNode(user.Profile.Response.Value),
                    }.ToJsonString()
                );
            }

            await refresh;
            Assert.That(user.GetAuthenticationState().Response.RefreshToken, Is.EqualTo("other-refresh"));
            Assert.That(requests, Is.Zero);
        }
        finally
        {
            File.Delete(UserFile);
        }
    }

    [Test]
    [NonParallelizable]
    public async Task Restore_KeepsTheTokensAnotherProcessSavedWhileItStarted()
    {
        JsonNode profile = JsonSerializer.SerializeToNode(ApiTestAuthentication.CreateProfileResponse())!;
        string key = NativeProofKey.Create();
        JsonObject Saved(string name) =>
            new()
            {
                ["token"] = $"{name}-access",
                ["refresh_token"] = $"{name}-refresh",
                ["dpop_private_key"] = key,
                ["expiration"] = DateTime.UtcNow.AddMinutes(10),
                ["profile"] = profile.DeepClone(),
            };
        // The other process saves its refreshed tokens while this one waits for its profile.
        using var transport = new HttpClient(
            new CallbackHandler(_ =>
            {
                File.WriteAllText(UserFile, Saved("other").ToJsonString());
                File.SetLastWriteTimeUtc(UserFile, DateTime.UtcNow.AddSeconds(5));
                return Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            profile.ToJsonString(),
                            System.Text.Encoding.UTF8,
                            "application/json"
                        ),
                    }
                );
            })
        );
        await using var app = CreateApp(transport);
        try
        {
            File.WriteAllText(UserFile, Saved("old").ToJsonString());
            File.SetLastWriteTimeUtc(UserFile, DateTime.UtcNow.AddMinutes(-1));

            await app.RestoreUserAsync(null, CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(
                    (string?)JsonNode.Parse(File.ReadAllText(UserFile))!["refresh_token"],
                    Is.EqualTo("other-refresh")
                );
                Assert.That(
                    app.AuthenticatedUser.Value!.GetAuthenticationState().Response.RefreshToken,
                    Is.EqualTo("other-refresh")
                );
            });
        }
        finally
        {
            File.Delete(UserFile);
        }
    }

    [Test]
    [NonParallelizable]
    public async Task Restore_EncryptsAKeyThatAnEarlierVersionSavedAsItIs()
    {
        string key = NativeProofKey.Create();
        var signedWith = new List<string>();
        var store = new InMemorySecretStore();
        async Task StartBeutlAsync()
        {
            using var transport = new HttpClient(
                new CallbackHandler(request =>
                {
                    signedWith.Add(ProofThumbprint(request));
                    return Task.FromResult(ProfileResponse());
                })
            );
            await using var app = CreateApp(transport, deviceKeys: store.StartBeutl());
            await app.RestoreUserAsync(null, CancellationToken.None);
        }

        try
        {
            File.WriteAllText(UserFile, SavedUser("old", key).ToJsonString());

            await StartBeutlAsync();
            JsonNode saved = JsonNode.Parse(File.ReadAllText(UserFile))!;
            await StartBeutlAsync();

            Assert.Multiple(() =>
            {
                Assert.That((string?)saved["dpop_private_key"], Does.StartWith("test:"));
                Assert.That((string?)saved["refresh_token"], Is.EqualTo("old-refresh"));
                Assert.That(signedWith, Is.EqualTo(Enumerable.Repeat(NativeProofKey.Thumbprint(key), 2)));
            });
        }
        finally
        {
            File.Delete(UserFile);
        }
    }

    // A file that looks unchanged is not read again, so the time of a newer file beside older tokens would hide that
    // another process has used them.
    [Test]
    [NonParallelizable]
    public async Task Read_NeverPairsSavedTokensWithTheTimeOfANewerFile()
    {
        using var transport = new HttpClient(new CallbackHandler(_ => Task.FromResult(ProfileResponse())));
        await using var app = CreateApp(transport);
        string key = NativeProofKey.Create();
        DateTime start = DateTime.UtcNow.AddDays(-1);
        string[] versions = [.. Enumerable.Range(0, 100).Select(i => SavedUser($"{i}", key).ToJsonString())];
        string temporary = UserFile + ".new";
        void Save(int version)
        {
            File.WriteAllText(temporary, versions[version]);
            File.SetLastWriteTimeUtc(temporary, start.AddSeconds(version));
            PrivateDurableFile.MoveOverOpenFile(temporary, UserFile);
        }

        Task otherProcess = Task.CompletedTask;
        try
        {
            Save(0);
            otherProcess = Task.Run(() =>
            {
                for (int version = 1; version < versions.Length; version++)
                {
                    // The System process of Windows can have the replaced file open for a moment, without any reader of
                    // Beutl, and the save is then refused.
                    try
                    {
                        Save(version);
                    }
                    catch (UnauthorizedAccessException) { }
                }
            });

            do
            {
                AuthenticatedUser? user = await app.ReadUserAsync(CancellationToken.None);
                (AuthResponse saved, DateTime time) = user!.GetAuthenticationState();
                int version = int.Parse(saved.RefreshToken.Split('-')[0]);
                Assert.That(time, Is.LessThanOrEqualTo(start.AddSeconds(version)));
            } while (!otherProcess.IsCompleted);
            await otherProcess;
        }
        finally
        {
            // Waits before deleting, and without throwing, so that the first failure is the one reported.
            await otherProcess.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            File.Delete(UserFile);
            File.Delete(temporary);
        }
    }

    // While a save replaces user.json, the new file already has that name and the saving process has not closed it yet.
    // Its handle has DELETE access, which refuses a reader that does not share deletion.
    [Test]
    [NonParallelizable]
    public async Task Read_WorksWhileAnotherProcessReplacesTheSavedSignIn()
    {
        using var transport = new HttpClient(new CallbackHandler(_ => Task.FromResult(ProfileResponse())));
        await using var app = CreateApp(transport);
        try
        {
            File.WriteAllText(UserFile, SavedUser("saved", NativeProofKey.Create()).ToJsonString());
            // DeleteOnClose asks for that access as well.
            using var replacement = new FileStream(
                UserFile,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                FileOptions.DeleteOnClose
            );

            AuthenticatedUser? user = await app.ReadUserAsync(CancellationToken.None);

            Assert.That(user?.GetAuthenticationState().Response.RefreshToken, Is.EqualTo("saved-refresh"));
        }
        finally
        {
            File.Delete(UserFile);
        }
    }

    // On Windows, File.Move cannot replace a file that another process has open, even one that shares deletion.
    [Test]
    [NonParallelizable]
    public async Task Save_ReplacesTheSavedSignInWhileAnotherProcessReadsIt()
    {
        using var transport = new HttpClient(new CallbackHandler(_ => Task.FromResult(ProfileResponse())));
        await using var app = CreateApp(transport);
        string old = SavedUser("old", NativeProofKey.Create()).ToJsonString();
        try
        {
            File.WriteAllText(UserFile, old);
            using var reader = new StreamReader(
                new FileStream(UserFile, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete)
            );

            await SaveAsync(app, "new");

            string seenByReader = await reader.ReadToEndAsync();
            Assert.Multiple(() =>
            {
                Assert.That(
                    (string?)JsonNode.Parse(File.ReadAllText(UserFile))!["refresh_token"],
                    Is.EqualTo("new-refresh")
                );
                Assert.That(seenByReader, Is.EqualTo(old));
                Assert.That(TemporaryUserFiles(), Is.Empty);
            });
        }
        finally
        {
            File.Delete(UserFile);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    [Platform("Win")]
    [NonParallelizable]
    public async Task Save_IsStillRefusedAndKeepsTheOldFile(bool readOnly)
    {
        using var transport = new HttpClient(new CallbackHandler(_ => Task.FromResult(ProfileResponse())));
        await using var app = CreateApp(transport);
        string old = SavedUser("old", NativeProofKey.Create()).ToJsonString();
        try
        {
            File.WriteAllText(UserFile, old);
            if (readOnly)
                File.SetAttributes(UserFile, FileAttributes.ReadOnly);

            // Without FileShare.Delete, as a reader that does not let the file be replaced.
            using (readOnly ? null : new FileStream(UserFile, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() => SaveAsync(app, "new"));
            }

            Assert.Multiple(() =>
            {
                Assert.That(File.ReadAllText(UserFile), Is.EqualTo(old));
                Assert.That(TemporaryUserFiles(), Is.Empty);
            });
        }
        finally
        {
            if (File.Exists(UserFile))
                File.SetAttributes(UserFile, FileAttributes.Normal);
            File.Delete(UserFile);
        }
    }

    [Test]
    public void MoveOverOpenFile_TakesNamesOutsideAsciiAndADestinationThatIsNotThereYet()
    {
        DirectoryInfo folder = Directory.CreateTempSubdirectory("beutl 保存 ");
        try
        {
            string destination = Path.Combine(folder.FullName, "サインイン ファイル.json");
            string temporary = destination + ".tmp";
            File.WriteAllText(temporary, "first");
            PrivateDurableFile.MoveOverOpenFile(temporary, destination);
            Assert.That(File.ReadAllText(destination), Is.EqualTo("first"));

            // On Windows only the POSIX rename replaces a file that is open, so this shows that it took the names.
            File.WriteAllText(temporary, "second");
            using (new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                PrivateDurableFile.MoveOverOpenFile(temporary, destination);
            }

            Assert.Multiple(() =>
            {
                Assert.That(File.ReadAllText(destination), Is.EqualTo("second"));
                Assert.That(File.Exists(temporary), Is.False);
            });
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    // Null stands for an empty file.
    [TestCase("utf-8")]
    [TestCase("utf-16")]
    [TestCase("utf-32")]
    [TestCase(null)]
    [NonParallelizable]
    public async Task Read_TakesAByteOrderMarkAndRefusesAnEmptyFile(string? encodingName)
    {
        using var transport = new HttpClient(new CallbackHandler(_ => Task.FromResult(ProfileResponse())));
        await using var app = CreateApp(transport);
        byte[] content = [];
        if (encodingName is not null)
        {
            var encoding = Encoding.GetEncoding(encodingName);
            content =
            [
                .. encoding.Preamble,
                .. encoding.GetBytes(SavedUser("saved", NativeProofKey.Create()).ToJsonString()),
            ];
        }

        try
        {
            File.WriteAllBytes(UserFile, content);

            if (encodingName is null)
            {
                await Assert.CatchAsync<JsonException>(async () => await app.ReadUserAsync(CancellationToken.None));
            }
            else
            {
                AuthenticatedUser? user = await app.ReadUserAsync(CancellationToken.None);
                Assert.That(user?.GetAuthenticationState().Response.RefreshToken, Is.EqualTo("saved-refresh"));
            }
        }
        finally
        {
            File.Delete(UserFile);
        }
    }

    [Test]
    [NonParallelizable]
    public async Task Restore_EncryptsTheSavedKeyWithoutAConnectionToo()
    {
        using var transport = new HttpClient(
            new CallbackHandler(_ => throw new HttpRequestException("There is no connection."))
        );
        await using var app = CreateApp(transport, deviceKeys: new InMemorySecretStore().StartBeutl());
        try
        {
            File.WriteAllText(UserFile, SavedUser("old", NativeProofKey.Create()).ToJsonString());

            await Assert.CatchAsync(() => app.RestoreUserAsync(null, CancellationToken.None));

            JsonNode saved = JsonNode.Parse(File.ReadAllText(UserFile))!;
            Assert.Multiple(() =>
            {
                Assert.That((string?)saved["dpop_private_key"], Does.StartWith("test:"));
                Assert.That((string?)saved["refresh_token"], Is.EqualTo("old-refresh"));
            });
        }
        finally
        {
            File.Delete(UserFile);
        }
    }

    [Test]
    [NonParallelizable]
    public async Task Restore_LeavesTheSavedSignInAloneWhenTheSystemDoesNotGiveItsKeyBack()
    {
        int requests = 0;
        using var transport = new HttpClient(
            new CallbackHandler(_ =>
            {
                Interlocked.Increment(ref requests);
                return Task.FromResult(ProfileResponse());
            })
        );
        string protectedKey = new InMemorySecretStore().StartBeutl().Protect(NativeProofKey.Create());
        string saved = SavedUser("old", protectedKey).ToJsonString();
        await using var app = CreateApp(transport, deviceKeys: new InMemorySecretStore().StartBeutl());
        try
        {
            File.WriteAllText(UserFile, saved);

            await Assert.ThrowsAsync<DeviceKeyUnavailableException>(() =>
                app.RestoreUserAsync(null, CancellationToken.None)
            );

            Assert.Multiple(() =>
            {
                Assert.That(app.AuthenticatedUser.Value, Is.Null);
                Assert.That(requests, Is.Zero);
                Assert.That(File.ReadAllText(UserFile), Is.EqualTo(saved));
            });
        }
        finally
        {
            File.Delete(UserFile);
        }
    }

    // The other process has used this session's refresh token by then, and sending it again would end the sign-in on
    // every device.
    [Test]
    [NonParallelizable]
    public async Task Refresh_SignsOutWithoutARequestWhenItCannotReadTheKeyAnotherProcessSaved()
    {
        int requests = 0;
        using var transport = new HttpClient(
            new CallbackHandler(_ =>
            {
                Interlocked.Increment(ref requests);
                return Task.FromResult(TokenResponse("new"));
            })
        );
        await using var app = CreateApp(transport, deviceKeys: new InMemorySecretStore().StartBeutl());
        AuthenticatedUser user = SignInExpired(app, DateTime.UtcNow.AddMinutes(-1));
        string key = user.GetAuthenticationState().Response.DpopPrivateKey!;
        try
        {
            File.WriteAllText(
                UserFile,
                SavedUser("other", new InMemorySecretStore().StartBeutl().Protect(key)).ToJsonString()
            );

            await Assert.ThrowsAsync<DeviceKeyUnavailableException>(async () =>
                await user.RefreshAsync(CancellationToken.None)
            );

            Assert.Multiple(() =>
            {
                Assert.That(app.AuthenticatedUser.Value, Is.Null);
                Assert.That(requests, Is.Zero);
                Assert.That(File.Exists(UserFile), Is.True);
            });
        }
        finally
        {
            File.Delete(UserFile);
        }
    }

    // Every Beutl process of a home shares user.json, so signing out in one deletes it under the sessions of the others.
    [Test]
    [NonParallelizable]
    public async Task Refresh_DoesNotBringBackASignInThatAnotherProcessSignedOut()
    {
        int tokenRequests = 0;
        using var transport = new HttpClient(
            new CallbackHandler(request =>
            {
                if (!IsTokenRequest(request))
                    return Task.FromResult(ProfileResponse());
                Interlocked.Increment(ref tokenRequests);
                return Task.FromResult(TokenResponse("new"));
            })
        );
        await using var first = CreateApp(transport);
        await using var second = CreateApp(transport);
        await using var startedAfter = CreateApp(transport);
        try
        {
            File.WriteAllText(UserFile, SavedUser("old", NativeProofKey.Create()).ToJsonString());
            await first.RestoreUserAsync(null, CancellationToken.None);
            await second.RestoreUserAsync(null, CancellationToken.None);
            AuthenticatedUser user = second.AuthenticatedUser.Value!;

            first.SignOut();

            using (Assert.EnterMultipleScope())
            {
                await Assert.ThrowsAsync<AuthenticationRequiredException>(async () =>
                    await user.RefreshAsync(CancellationToken.None, force: true)
                );
                await startedAfter.RestoreUserAsync(null, CancellationToken.None);

                Assert.That(tokenRequests, Is.Zero);
                Assert.That(second.AuthenticatedUser.Value, Is.Null);
                Assert.That(File.Exists(UserFile), Is.False);
                Assert.That(startedAfter.AuthenticatedUser.Value, Is.Null);
            }
        }
        finally
        {
            File.Delete(UserFile);
        }
    }

    // SignOut does not take user.json.lock, so it can fall while the server is answering.
    [Test]
    [NonParallelizable]
    public async Task Refresh_DropsTheNewTokensWhenAnotherProcessSignsOutWhileTheyAreOnTheWay()
    {
        int tokenRequests = 0;
        using var transport = new HttpClient(
            new CallbackHandler(request =>
            {
                if (!IsTokenRequest(request))
                    return Task.FromResult(ProfileResponse());
                Interlocked.Increment(ref tokenRequests);
                File.Delete(UserFile);
                return Task.FromResult(TokenResponse("new"));
            })
        );
        await using var app = CreateApp(transport);
        try
        {
            File.WriteAllText(UserFile, SavedUser("old", NativeProofKey.Create()).ToJsonString());
            await app.RestoreUserAsync(null, CancellationToken.None);
            AuthenticatedUser user = app.AuthenticatedUser.Value!;

            using (Assert.EnterMultipleScope())
            {
                await Assert.ThrowsAsync<AuthenticationRequiredException>(async () =>
                    await user.RefreshAsync(CancellationToken.None, force: true)
                );

                Assert.That(tokenRequests, Is.EqualTo(1));
                Assert.That(app.AuthenticatedUser.Value, Is.Null);
                Assert.That(app.HttpClient.DefaultRequestHeaders.Authorization, Is.Null);
                Assert.That(File.Exists(UserFile), Is.False);
            }
        }
        finally
        {
            File.Delete(UserFile);
        }
    }

    // The sign-in was made here and not read from the file.
    [Test]
    [NonParallelizable]
    public async Task Refresh_EndsASignInMadeHereWhenAnotherProcessSignsOut()
    {
        int tokenRequests = 0;
        using var transport = new HttpClient(
            new CallbackHandler(_ =>
            {
                Interlocked.Increment(ref tokenRequests);
                return Task.FromResult(TokenResponse("new"));
            })
        );
        await using var app = CreateApp(transport);
        await using var other = CreateApp(transport);
        try
        {
            await SaveAsync(app, "here");
            AuthenticatedUser user = app.AuthenticatedUser.Value!;

            other.SignOut();

            using (Assert.EnterMultipleScope())
            {
                await Assert.ThrowsAsync<AuthenticationRequiredException>(async () =>
                    await user.RefreshAsync(CancellationToken.None, force: true)
                );

                Assert.That(tokenRequests, Is.Zero);
                Assert.That(app.AuthenticatedUser.Value, Is.Null);
                Assert.That(File.Exists(UserFile), Is.False);
            }
        }
        finally
        {
            File.Delete(UserFile);
        }
    }

    [Test]
    [NonParallelizable]
    public async Task Refresh_CreatesTheFileForASessionThatHasNoneSaved()
    {
        using var transport = new HttpClient(new CallbackHandler(_ => Task.FromResult(TokenResponse("new"))));
        await using var app = CreateApp(transport);
        File.Delete(UserFile);
        try
        {
            AuthenticatedUser user = SignInExpired(app, DateTime.UtcNow);

            await user.RefreshAsync(CancellationToken.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    (string?)JsonNode.Parse(File.ReadAllText(UserFile))!["refresh_token"],
                    Is.EqualTo("new-refresh")
                );
                Assert.That(app.AuthenticatedUser.Value, Is.SameAs(user));
            }
        }
        finally
        {
            File.Delete(UserFile);
        }
    }

    [Test]
    [NonParallelizable]
    public async Task Refresh_ThatIsNotDueKeepsTheSessionWhileTheFileIsMissing()
    {
        int tokenRequests = 0;
        using var transport = new HttpClient(
            new CallbackHandler(request =>
            {
                if (IsTokenRequest(request))
                    Interlocked.Increment(ref tokenRequests);
                return Task.FromResult(ProfileResponse());
            })
        );
        await using var app = CreateApp(transport);
        try
        {
            File.WriteAllText(UserFile, SavedUser("old", NativeProofKey.Create()).ToJsonString());
            await app.RestoreUserAsync(null, CancellationToken.None);
            AuthenticatedUser user = app.AuthenticatedUser.Value!;

            File.Delete(UserFile);
            await user.RefreshAsync(CancellationToken.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(app.AuthenticatedUser.Value, Is.SameAs(user));
                Assert.That(tokenRequests, Is.Zero);
            }
        }
        finally
        {
            File.Delete(UserFile);
        }
    }

    // While another process replaces user.json on Windows, the file can be missing for a moment. Refreshes and restores
    // save under user.json.lock, so only a look without the lock can see that.
    [Test]
    [NonParallelizable]
    public async Task Refresh_LooksForASignOutOnlyUnderTheLock()
    {
        int tokenRequests = 0;
        using var transport = new HttpClient(
            new CallbackHandler(request =>
            {
                if (!IsTokenRequest(request))
                    return Task.FromResult(ProfileResponse());
                Interlocked.Increment(ref tokenRequests);
                return Task.FromResult(TokenResponse("new"));
            })
        );
        await using var app = CreateApp(transport);
        try
        {
            File.WriteAllText(UserFile, SavedUser("old", NativeProofKey.Create()).ToJsonString());
            await app.RestoreUserAsync(null, CancellationToken.None);
            AuthenticatedUser user = app.AuthenticatedUser.Value!;
            string saved = File.ReadAllText(UserFile);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Task refresh;
            using (PackageFileLock.Acquire(UserFile + ".lock"))
            {
                File.Delete(UserFile);
                refresh = user.RefreshAsync(timeout.Token, force: true).AsTask();
                await Task.Delay(200, timeout.Token);
                Assert.That(refresh.IsCompleted, Is.False);
                File.WriteAllText(UserFile, saved);
            }

            await refresh;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(app.AuthenticatedUser.Value, Is.SameAs(user));
                Assert.That(tokenRequests, Is.EqualTo(1));
            }
        }
        finally
        {
            File.Delete(UserFile);
        }
    }

    [Test]
    [NonParallelizable]
    public async Task Refresh_GoesOnWithTheTokensOfANewSignInElsewhere()
    {
        var sent = new List<string>();
        using var transport = new HttpClient(
            new CallbackHandler(async request =>
            {
                if (!IsTokenRequest(request))
                    return ProfileResponse();
                var form = System.Web.HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync());
                sent.Add(form["refresh_token"]!);
                return TokenResponse("new");
            })
        );
        await using var first = CreateApp(transport);
        await using var second = CreateApp(transport);
        try
        {
            File.WriteAllText(UserFile, SavedUser("old", NativeProofKey.Create()).ToJsonString());
            await first.RestoreUserAsync(null, CancellationToken.None);
            await second.RestoreUserAsync(null, CancellationToken.None);
            AuthenticatedUser user = second.AuthenticatedUser.Value!;

            first.SignOut();
            await SaveAsync(first, "again");
            // Newer than what the second session has read, however coarse the clock of the file system is.
            File.SetLastWriteTimeUtc(UserFile, DateTime.UtcNow.AddSeconds(5));
            await user.RefreshAsync(CancellationToken.None, force: true);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(sent, Is.EqualTo(new[] { "again-refresh" }));
                Assert.That(second.AuthenticatedUser.Value, Is.SameAs(user));
                Assert.That(
                    (string?)JsonNode.Parse(File.ReadAllText(UserFile))!["refresh_token"],
                    Is.EqualTo("new-refresh")
                );
            }
        }
        finally
        {
            File.Delete(UserFile);
        }
    }

    // The sign-out falls during the token request of an expired sign-in, or else during the profile request.
    [TestCase(false)]
    [TestCase(true)]
    [NonParallelizable]
    public async Task Restore_EndsSignedOutWithoutAnErrorWhenAnotherProcessSignsOutDuringARequest(bool expired)
    {
        int requests = 0;
        using var transport = new HttpClient(
            new CallbackHandler(request =>
            {
                Interlocked.Increment(ref requests);
                bool tokenRequest = IsTokenRequest(request);
                if (tokenRequest == expired)
                    File.Delete(UserFile);
                return Task.FromResult(tokenRequest ? TokenResponse("new") : ProfileResponse());
            })
        );
        await using var app = CreateApp(transport);
        try
        {
            JsonObject saved = SavedUser("old", NativeProofKey.Create());
            if (expired)
                saved["expiration"] = DateTime.UtcNow.AddMinutes(-1);
            File.WriteAllText(UserFile, saved.ToJsonString());

            await app.RestoreUserAsync(null, CancellationToken.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(requests, Is.EqualTo(1));
                Assert.That(app.AuthenticatedUser.Value, Is.Null);
                Assert.That(app.HttpClient.DefaultRequestHeaders.Authorization, Is.Null);
                Assert.That(File.Exists(UserFile), Is.False);
            }
        }
        finally
        {
            File.Delete(UserFile);
        }
    }

    // The restore has read the file and waits to save it when the sign-out comes.
    [Test]
    [NonParallelizable]
    public async Task Restore_DoesNotBringBackASignInSignedOutBeforeItsFirstSave()
    {
        int requests = 0;
        using var transport = new HttpClient(
            new CallbackHandler(_ =>
            {
                Interlocked.Increment(ref requests);
                return Task.FromResult(ProfileResponse());
            })
        );
        await using var app = CreateApp(transport);
        try
        {
            File.WriteAllText(UserFile, SavedUser("old", NativeProofKey.Create()).ToJsonString());
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Task restore;
            using (PackageFileLock.Acquire(UserFile + ".lock"))
            {
                restore = app.RestoreUserAsync(null, timeout.Token);
                await TestWait.UntilAsync(() => app.AuthenticatedUser.Value is not null, TimeSpan.FromSeconds(5));
                File.Delete(UserFile);
            }

            await restore;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(requests, Is.Zero);
                Assert.That(app.AuthenticatedUser.Value, Is.Null);
                Assert.That(File.Exists(UserFile), Is.False);
            }
        }
        finally
        {
            File.Delete(UserFile);
        }
    }

    // Another part of this process refreshes while the restore waits for the profile, and that ends the session, which
    // cancels the profile request.
    [Test]
    [NonParallelizable]
    public async Task Restore_EndsSignedOutWithoutAnErrorWhenAnotherRefreshFindsTheSignOut()
    {
        BeutlApiApplication? restoring = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var transport = new HttpClient(
            new CallbackHandler(async request =>
            {
                if (IsTokenRequest(request))
                    return TokenResponse("new");
                File.Delete(UserFile);
                await Assert.ThrowsAsync<AuthenticationRequiredException>(async () =>
                    await restoring!.AuthenticatedUser.Value!.RefreshAsync(timeout.Token, force: true)
                );
                // What the transport throws for a request that is canceled.
                throw new TaskCanceledException();
            })
        );
        await using var app = CreateApp(transport);
        restoring = app;
        try
        {
            File.WriteAllText(UserFile, SavedUser("old", NativeProofKey.Create()).ToJsonString());

            await app.RestoreUserAsync(null, timeout.Token);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(app.AuthenticatedUser.Value, Is.Null);
                Assert.That(File.Exists(UserFile), Is.False);
            }
        }
        finally
        {
            File.Delete(UserFile);
        }
    }

    [Test]
    [NonParallelizable]
    public async Task SignIn_SavesTheKeyEncrypted()
    {
        using var transport = new HttpClient(new CallbackHandler(_ => Task.FromResult(ProfileResponse())));
        var store = new InMemorySecretStore();
        await using var app = CreateApp(transport, deviceKeys: store.StartBeutl());
        var response = new AuthResponse
        {
            Token = "access",
            RefreshToken = "refresh",
            Expiration = DateTime.UtcNow.AddMinutes(10),
            DpopPrivateKey = NativeProofKey.Create(),
        };
        try
        {
            await app.RunInteractiveAuthenticationAsync(
                _ =>
                    Task.FromResult(
                        new AuthenticatedUser(
                            new Profile(ApiTestAuthentication.CreateProfileResponse(), app),
                            response,
                            app,
                            DateTime.UtcNow
                        )
                    ),
                CancellationToken.None
            );

            string saved = (string)JsonNode.Parse(File.ReadAllText(UserFile))!["dpop_private_key"]!;
            Assert.Multiple(() =>
            {
                Assert.That(saved, Does.StartWith("test:"));
                Assert.That(store.StartBeutl().Unprotect(saved), Is.EqualTo(response.DpopPrivateKey));
            });
        }
        finally
        {
            File.Delete(UserFile);
        }
    }

    // The caller is often the UI thread, and a chip takes its time. Settings sync, for one, takes an HttpRequestException for
    // a server it cannot reach now, and tries again later.
    [Test]
    [NonParallelizable]
    public async Task Transport_SignsOnAnotherThreadAndReportsAFailureAsARequestThatWasNotSent()
    {
        var chip = new InMemoryKeyChip();
        ChipKeys.Default = new ChipKeys(chip);
        int requests = 0;
        try
        {
            using var transport = new HttpClient(
                new CallbackHandler(_ =>
                {
                    Interlocked.Increment(ref requests);
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
                })
            );
            var auth = new AuthResponse
            {
                Token = "access",
                RefreshToken = "refresh",
                Expiration = DateTime.UtcNow.AddMinutes(10),
                DpopPrivateKey = NativeProofKey.Create(),
            };
            using var client = new HttpClient(
                new NativeProofHandler(transport, () => auth, new Uri("https://example.test"))
            );
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("DPoP", auth.Token);
            int caller = Environment.CurrentManagedThreadId;

            using HttpResponseMessage response = await client.GetAsync("https://example.test/api/v3/user");
            int signedOn = chip.LastSigningThread;
            chip.FailedSignatures = int.MaxValue;
            await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("https://example.test/api/v3/user"));

            Assert.Multiple(() =>
            {
                Assert.That(signedOn, Is.Not.EqualTo(caller));
                Assert.That(requests, Is.EqualTo(1));
            });
        }
        finally
        {
            ChipKeys.Default = null;
        }
    }

    [Test]
    [NonParallelizable]
    public async Task Download_SendsNoTokenThatItCannotSign()
    {
        var chip = new InMemoryKeyChip();
        ChipKeys.Default = new ChipKeys(chip);
        HttpRequestMessage? sent = null;
        using var transport = new HttpClient(
            new CallbackHandler(request =>
            {
                sent = request;
                return Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("package") }
                );
            })
        );
        try
        {
            await using var app = CreateApp(transport);
            ApiTestAuthentication.SignIn(
                app,
                new AuthenticatedUser(
                    new Profile(ApiTestAuthentication.CreateProfileResponse(), app),
                    new AuthResponse
                    {
                        Token = "access",
                        RefreshToken = "refresh",
                        Expiration = DateTime.UtcNow.AddMinutes(10),
                        DpopPrivateKey = NativeProofKey.Create(),
                    },
                    app,
                    DateTime.UtcNow
                )
            );
            await using var installer = new PackageInstaller(
                transport,
                ownsHttpClient: false,
                new InstalledPackageRepository(),
                app
            );
            chip.FailedSignatures = int.MaxValue;

            await installer.DownloadPackageFile(
                new PackageInstallContext(
                    "Beutl.Package.Unsigned",
                    "1.0.0",
                    $"{BeutlApiApplication.BaseUrl}/package.nupkg"
                )
            );

            Assert.Multiple(() =>
            {
                Assert.That(sent?.Headers.Authorization, Is.Null);
                Assert.That(sent?.Headers.Contains("DPoP"), Is.False);
            });
        }
        finally
        {
            ChipKeys.Default = null;
        }
    }

    private static string UserFile => Path.Combine(Helper.AppRoot, BeutlApiApplication.UserFileName);

    private static bool IsTokenRequest(HttpRequestMessage request) =>
        request.RequestUri!.AbsolutePath == "/api/auth/oauth2/token";

    private static string[] TemporaryUserFiles() =>
        Directory.GetFiles(Helper.AppRoot, $".{BeutlApiApplication.UserFileName}.*.tmp");

    // Saves as a sign-in does.
    private static Task SaveAsync(BeutlApiApplication app, string name) =>
        app.RunInteractiveAuthenticationAsync(
            _ =>
                Task.FromResult(
                    new AuthenticatedUser(
                        new Profile(ApiTestAuthentication.CreateProfileResponse(), app),
                        new AuthResponse
                        {
                            Token = $"{name}-access",
                            RefreshToken = $"{name}-refresh",
                            Expiration = DateTime.UtcNow.AddMinutes(10),
                            DpopPrivateKey = NativeProofKey.Create(),
                        },
                        app,
                        DateTime.UtcNow
                    )
                ),
            CancellationToken.None
        );

    private static JsonObject SavedUser(string name, string key) =>
        new()
        {
            ["token"] = $"{name}-access",
            ["refresh_token"] = $"{name}-refresh",
            ["dpop_private_key"] = key,
            ["expiration"] = DateTime.UtcNow.AddMinutes(10),
            ["profile"] = JsonSerializer.SerializeToNode(ApiTestAuthentication.CreateProfileResponse()),
        };

    private static HttpResponseMessage ProfileResponse() =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(ApiTestAuthentication.CreateProfileResponse()),
                Encoding.UTF8,
                "application/json"
            ),
        };

    private static string ProofThumbprint(HttpRequestMessage request)
    {
        using var header = JsonDocument.Parse(Decode(request.Headers.GetValues("DPoP").Single().Split('.')[0]));
        return NativeProofKey.Hash(header.RootElement.GetProperty("jwk").GetRawText());
    }

    private static BeutlApiApplication CreateApp(
        HttpClient transport,
        Action<AuthenticatedUser>? persist = null,
        DeviceKeyProtector? deviceKeys = null
    ) =>
        new(
            transport,
            new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()),
            new Beutl.Configuration.ViewConfig(),
            new Beutl.Configuration.UpdateConfig(),
            static () => new HttpClient(),
            persist,
            deviceKeys: deviceKeys
        );

    private static AuthenticatedUser SignInExpired(BeutlApiApplication app, DateTime writeTime)
    {
        var user = new AuthenticatedUser(
            new Profile(ApiTestAuthentication.CreateProfileResponse(), app),
            new AuthResponse
            {
                Token = "old-access",
                RefreshToken = "old-refresh",
                Expiration = DateTime.UtcNow.AddMinutes(-1),
                DpopPrivateKey = NativeProofKey.Create(),
            },
            app,
            writeTime
        );
        return ApiTestAuthentication.SignIn(app, user);
    }

    private static HttpResponseMessage TokenResponse(string name) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(
                    new
                    {
                        access_token = $"{name}-access",
                        refresh_token = $"{name}-refresh",
                        token_type = "DPoP",
                        expires_in = 900,
                    }
                )
            ),
        };

    private sealed class CallbackHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> callback)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => callback(request);
    }
}
