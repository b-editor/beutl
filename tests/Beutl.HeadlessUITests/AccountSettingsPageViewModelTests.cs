using System.Reactive.Linq;
using System.Reflection;
using Avalonia.Headless.NUnit;
using Beutl.Api;
using Beutl.Api.Clients;
using Beutl.Api.Objects;
using Beutl.ViewModels.SettingsPages;
using Reactive.Bindings;
using static Beutl.HeadlessUITests.AccountTestSupport;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class AccountSettingsPageViewModelTests
{
    // A build pointed at a local server has to open that server's account page, not the live site's.
    [AvaloniaTest]
    public async Task OpenAccountSettings_OpensThePageOfTheConfiguredApiOrigin()
    {
        await using var api = new ApiScope();
        var opened = new List<Uri>();
        using var viewModel = new AccountSettingsPageViewModel(
            TestShell.Notifications, api.Clients, settingsSync: null, openUri: opened.Add);

        viewModel.OpenAccountSettings.Execute();

        Assert.That(opened, Is.EqualTo(new[] { new Uri(new Uri(BeutlApiApplication.BaseUrl, UriKind.Absolute), "account/manage") }));
    }

    // The page shows the signed-in account's display name as it changes, and stops following an account once
    // another one signs in.
    [AvaloniaTest]
    public async Task DisplayName_FollowsOnlyTheSignedInAccount()
    {
        await using var api = new ApiScope(signIn: false);
        BeutlApiApplication clients = api.Clients;
        AuthenticatedUser first = CreateUser(clients, "user-a");
        SetUser(clients, first);
        using var viewModel = new AccountSettingsPageViewModel(TestShell.Notifications, clients);

        SetDisplayName(first.Profile, "Alice");
        string renamed = viewModel.DisplayName.Value!;
        SetUser(clients, CreateUser(clients, "user-b"));
        SetDisplayName(first.Profile, "Alice again");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(renamed, Is.EqualTo("Alice"));
            Assert.That(viewModel.DisplayName.Value, Is.EqualTo("user-b"));
        }
    }

    // Declining in the browser reaches the page as a cancellation too.
    [AvaloniaTest]
    public async Task SignIn_CanceledAfterAnEarlierError_ShowsNoError()
    {
        await using var api = new ApiScope(signIn: false);
        using var viewModel = new AccountSettingsPageViewModel(TestShell.Notifications, api.Clients);
        viewModel.Error.Value = "An earlier error";
        // Right at the start, before the browser opens.
        using IDisposable cancel = viewModel.SigningIn.Where(x => x).Subscribe(_ => viewModel.Cancel.Execute());

        await viewModel.SignIn.ExecuteAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.Error.Value, Is.Empty);
            Assert.That(viewModel.SigningIn.Value, Is.False);
        }
    }

    private static void SetUser(BeutlApiApplication clients, AuthenticatedUser user)
    {
        FieldInfo field = typeof(BeutlApiApplication).GetField(
            "_authenticatedUser",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        ((ReactivePropertySlim<AuthenticatedUser?>)field.GetValue(clients)!).Value = user;
    }

    // What a profile refresh does when the account's display name changed on the server.
    private static void SetDisplayName(Profile profile, string displayName)
    {
        FieldInfo field = typeof(Profile).GetField("_response", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var response = (ReactivePropertySlim<ProfileResponse>)field.GetValue(profile)!;
        ProfileResponse current = response.Value;
        response.Value = new ProfileResponse
        {
            Id = current.Id,
            Name = current.Name,
            DisplayName = displayName,
            Bio = current.Bio,
            IconId = current.IconId,
            IconUrl = current.IconUrl,
        };
    }
}
