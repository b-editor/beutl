using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Api;
using Beutl.Api.Services;
using Beutl.Language;
using Beutl.Services;
using Beutl.Services.StartupTasks;

namespace Beutl.HeadlessUITests;

[TestFixture]
[NonParallelizable]
public sealed class AuthenticationTaskTests
{
    [Test]
    public async Task A_saved_key_the_system_does_not_give_back_offers_to_sign_in_and_keeps_the_file()
    {
        using var notifications = new NotificationCapture();
        await using var scope = new AccountTestSupport.ApiScope(signIn: false);
        string file = Path.Combine(Helper.AppRoot, BeutlApiApplication.UserFileName);
        string saved = new JsonObject
        {
            ["token"] = "access",
            ["refresh_token"] = "refresh",
            // Encrypted on another system.
            ["dpop_private_key"] = "elsewhere:AAAA",
            ["expiration"] = DateTime.UtcNow.AddMinutes(10),
            ["profile"] = JsonSerializer.SerializeToNode(
                AccountTestSupport.CreateUser(scope.Clients).Profile.Response.Value
            ),
        }.ToJsonString();
        await File.WriteAllTextAsync(file, saved);
        try
        {
            await new AuthenticationTask(scope.Clients, notifications).Task;

            Notification shown = notifications.Single();
            Assert.Multiple(() =>
            {
                Assert.That(shown.Message, Is.EqualTo(MessageStrings.SigninInvalid));
                Assert.That(shown.Actions?.Select(action => action.Text), Is.EqualTo(new[] { SettingsStrings.SignIn }));
                Assert.That(scope.Clients.AuthenticatedUser.Value, Is.Null);
                Assert.That(File.ReadAllText(file), Is.EqualTo(saved));
            });
        }
        finally
        {
            File.Delete(file);
        }
    }
}
