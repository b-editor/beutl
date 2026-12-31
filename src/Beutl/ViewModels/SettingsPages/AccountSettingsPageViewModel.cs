using Beutl.Api;
using Beutl.Api.Clients;
using Beutl.Api.Services;
using Beutl.Api.Services.SettingsSync;
using Beutl.Editor.Components.Helpers;
using Beutl.Logging;
using Beutl.Services;
using Beutl.ViewModels.ExtensionsPages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Refit;

namespace Beutl.ViewModels.SettingsPages;

public sealed class AccountSettingsPageViewModel : BasePageViewModel
{
    private readonly INotificationService _notifications;

    private readonly ILogger _logger = Log.CreateLogger<AccountSettingsPageViewModel>();
    private readonly CompositeDisposable _disposables = [];
    private readonly LifetimeCancellationSource _lifetimeCts = new();
    private readonly BeutlApiApplication _clients;
    private readonly ReactivePropertySlim<CancellationTokenSource?> _cts = new();
    private bool _disposed;

    public AccountSettingsPageViewModel(INotificationService notifications, BeutlApiApplication clients)
        : this(notifications, clients, null)
    {
    }

    // settingsSync is null when the home's sync files cannot be used; the section then says so.
    // openUri replaces the browser in tests.
    internal AccountSettingsPageViewModel(INotificationService notifications,
        BeutlApiApplication clients,
        SettingsSyncService? settingsSync,
        RemoteControlService? remoteControl = null,
        Action<Uri>? openUri = null)
    {
        _notifications = notifications;
        _clients = clients ?? throw new ArgumentNullException(nameof(clients));
        openUri ??= OpenWithShell;

        SigningIn = _cts.Select(x => x != null)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        SignIn = new(SigningIn.Select(x => !x));
        SignInWithGoogle = new(SigningIn.Select(x => !x));
        SignInWithGitHub = new(SigningIn.Select(x => !x));

        SignIn.Subscribe(async () => await SignInCore(null))
            .DisposeWith(_disposables);
        SignInWithGoogle.Subscribe(async () => await SignInCore("Google"))
            .DisposeWith(_disposables);
        SignInWithGitHub.Subscribe(async () => await SignInCore("GitHub"))
            .DisposeWith(_disposables);

        Cancel = new(SigningIn);
        Cancel.Subscribe(() => _cts.Value!.Cancel());

        SignedIn = clients.AuthenticatedUser.Select(x => x != null)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        SettingsSync = new SettingsSyncSectionViewModel(settingsSync, SignedIn).DisposeWith(_disposables);
        RemoteControl = new RemoteControlSectionViewModel(remoteControl, SignedIn).DisposeWith(_disposables);
        OtherComputers = new OtherComputersSectionViewModel(remoteControl, SignedIn).DisposeWith(_disposables);

        // Switch follows only the signed-in user's profile, so a previous account's updates stop reaching the page.
        ProfileImage = _clients.AuthenticatedUser
            .Select(x => x?.Profile?.AvatarUrl ?? Observable.ReturnThenNever<string?>(null))
            .Switch()
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        Name = _clients.AuthenticatedUser
            .Select(x => x?.Profile?.Name)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        DisplayName = _clients.AuthenticatedUser
            .Select(x => x?.Profile?.DisplayName ?? Observable.ReturnThenNever<string?>(null))
            .Switch()
            .CombineLatest(Name, (x, y) => string.IsNullOrEmpty(x) ? y : x)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        SignOut = new ReactiveCommand(SignedIn);
        SignOut.Subscribe(() => _clients.SignOut()).DisposeWith(_disposables);

        OpenAccountSettings = new();
        // The site this client talks to, so a build pointed at a local server opens that server's page.
        OpenAccountSettings.Subscribe(() => openUri(
                new Uri(new Uri(BeutlApiApplication.BaseUrl, UriKind.Absolute), "account/manage")))
            .DisposeWith(_disposables);

        Refresh = new AsyncReactiveCommand(IsLoading.Select(x => !x));
        Refresh.Subscribe(async () =>
        {
            using (Activity? activity = Telemetry.StartActivity("AccountSettingsPage.Refresh"))
            {
                try
                {
                    IsLoading.Value = true;
                    if (_clients.AuthenticatedUser.Value is { } user)
                    {
                        using (await user.Lock.LockAsync(_lifetimeCts.Token))
                        {
                            activity?.AddEvent(new("Entered_AsyncLock"));

                            await user.RefreshAsync(_lifetimeCts.Token);
                            await user.Profile.RefreshAsync(_lifetimeCts.Token);
                        }
                    }
                }
                catch (AuthenticationRequiredException ex)
                {
                    // The handler logs it. An ended sign-in is no error of the page.
                    await ex.Handle(_notifications);
                }
                catch (Exception ex)
                {
                    activity?.SetStatus(ActivityStatusCode.Error);
                    await ex.Handle(_notifications);
                    _logger.LogError(ex, "An unexpected error has occurred.");
                }
                finally
                {
                    IsLoading.Value = false;
                }
            }
        });
    }

    public AsyncReactiveCommand SignIn { get; }

    public AsyncReactiveCommand SignInWithGoogle { get; }

    public AsyncReactiveCommand SignInWithGitHub { get; }

    public ReactiveCommand Cancel { get; }

    public ReadOnlyReactivePropertySlim<bool> SigningIn { get; }

    public ReactivePropertySlim<string> Error { get; } = new();

    public ReadOnlyReactivePropertySlim<bool> SignedIn { get; }

    public ReadOnlyReactivePropertySlim<string?> ProfileImage { get; }

    public ReadOnlyReactivePropertySlim<string?> Name { get; }

    public ReadOnlyReactivePropertySlim<string?> DisplayName { get; }

    public ReactiveCommand SignOut { get; }

    public ReactiveCommand OpenAccountSettings { get; }

    internal SettingsSyncSectionViewModel SettingsSync { get; }

    public RemoteControlSectionViewModel RemoteControl { get; }

    internal OtherComputersSectionViewModel OtherComputers { get; }

    public ReactivePropertySlim<bool> IsLoading { get; } = new();

    public AsyncReactiveCommand Refresh { get; }

    public override void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _lifetimeCts.Cancel();
        _disposables.Dispose();
        _lifetimeCts.Dispose();
    }

    private async Task SignInCore(string? provider = null)
    {
        using (Activity? activity = Telemetry.StartActivity("AccountSettingsPage.SignInCore"))
        {
            try
            {
                _cts.Value = new CancellationTokenSource();
                Error.Value = "";
                _ = provider switch
                {
                    "Google" => await _clients.SignInWithGoogleAsync(_cts.Value.Token),
                    "GitHub" => await _clients.SignInWithGitHubAsync(_cts.Value.Token),
                    _ => await _clients.SignInAsync(_cts.Value.Token),
                };
            }
            catch (ApiException apiex)
            {
                activity?.SetStatus(ActivityStatusCode.Error);
                _logger.LogError(apiex, "An unexpected error has occurred.");
                Error.Value = MessageStrings.ApiErrorOccurred;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                activity?.SetStatus(ActivityStatusCode.Error);
                _logger.LogError(ex, "An unexpected error has occurred.");
                Error.Value = MessageStrings.UnexpectedError;
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                _cts.Value = null;
            }
        }
    }

    private static void OpenWithShell(Uri uri)
    {
        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true, Verb = "open" });
    }
}
