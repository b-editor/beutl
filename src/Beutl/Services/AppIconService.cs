using Avalonia;
using Avalonia.Styling;
using Avalonia.Threading;
using Beutl.Configuration;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

// Shows the app icon that the View settings choose (#5454). Follow theme resolves against the application's actual
// theme variant, so with a theme that follows the system the system's appearance decides. The icon goes into the
// application's resources, which every window, the title bars and the Information page read, and to each OS
// integration. It applies again whenever the setting or the theme variant changes.
internal sealed class AppIconService : IDisposable
{
    private static readonly ILogger s_logger = Log.CreateLogger<AppIconService>();

    private readonly Application _application;
    private readonly ViewConfig _viewConfig;
    private readonly IReadOnlyList<IAppIconPlatformIntegration> _integrations;
    private IDisposable? _settingSubscription;
    private AppIconVariant? _handedOut;
    private int _applyQueued;
    private bool _disposed;

    public AppIconService(
        Application application,
        ViewConfig viewConfig,
        IReadOnlyList<IAppIconPlatformIntegration> integrations
    )
    {
        _application = application;
        _viewConfig = viewConfig;
        _integrations = integrations;
    }

    // The integrations that run on a background thread, chained so that they run one at a time and in order.
    internal Task BackgroundWork { get; private set; } = Task.CompletedTask;

    // On the UI thread, before the first window opens: the resources get the icon at once, so no window starts
    // without one. The integrations wait for the posted apply. It runs after ThemeService's first apply, which is
    // posted at a higher priority, so Follow theme hands them the theme's variant rather than the one before it.
    public void Start()
    {
        Dispatcher.UIThread.VerifyAccess();
        _application.ActualThemeVariantChanged += OnActualThemeVariantChanged;
        _settingSubscription = _viewConfig.AppIcon.GetObservable().Subscribe(_ => ScheduleApply());
        AppIconAssets.Apply(_application.Resources, Resolve());
    }

    // Light, or Follow theme with a light variant, gives the light icon. Anything else gives the dark one, a value
    // that a newer build wrote included.
    internal static AppIconVariant Resolve(AppIconMode mode, ThemeVariant? actualVariant) =>
        mode switch
        {
            AppIconMode.Light => AppIconVariant.Light,
            AppIconMode.FollowTheme when IsLight(actualVariant) => AppIconVariant.Light,
            _ => AppIconVariant.Dark,
        };

    // Light, or a variant made from it. FluentAvalonia's high contrast variant is one, so it gives the light icon.
    private static bool IsLight(ThemeVariant? variant)
    {
        for (; variant is not null; variant = variant.InheritVariant)
        {
            if (variant == ThemeVariant.Light)
                return true;
        }

        return false;
    }

    private AppIconVariant Resolve() => Resolve(_viewConfig.AppIcon.Value, _application.ActualThemeVariant);

    private void OnActualThemeVariantChanged(object? sender, EventArgs e) => ScheduleApply();

    // A sync can change the setting on another thread, so the work is posted, and the setting and the variant are
    // read when it runs. A burst of triggers collapses into one job.
    private void ScheduleApply()
    {
        if (Interlocked.Exchange(ref _applyQueued, 1) != 0)
            return;

        Dispatcher.UIThread.Post(Apply);
    }

    private void Apply()
    {
        Interlocked.Exchange(ref _applyQueued, 0);

        // A job posted before Dispose can still run after it.
        if (_disposed)
            return;

        AppIconVariant icon = Resolve();
        AppIconAssets.Apply(_application.Resources, icon);
        if (_handedOut == icon)
            return;

        _handedOut = icon;
        foreach (IAppIconPlatformIntegration integration in _integrations)
        {
            if (integration.RunsOnUIThread)
            {
                ApplySafely(integration, icon);
            }
            else
            {
                BackgroundWork = BackgroundWork.ContinueWith(
                    _ => ApplySafely(integration, icon),
                    CancellationToken.None,
                    TaskContinuationOptions.None,
                    TaskScheduler.Default
                );
            }
        }
    }

    private static void ApplySafely(IAppIconPlatformIntegration integration, AppIconVariant icon)
    {
        try
        {
            integration.Apply(icon);
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(
                ex,
                "{Integration} could not show the {Icon} app icon.",
                integration.GetType().Name,
                icon
            );
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _settingSubscription?.Dispose();
        _application.ActualThemeVariantChanged -= OnActualThemeVariantChanged;
    }
}
