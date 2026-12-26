using System.Reactive.Linq;
using Beutl.Configuration;
using Beutl.Models;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Services;

public sealed partial class EditorService
{
    private readonly object _frameCacheBudgetLock = new();
    private FrameCacheBudget? _frameCacheBudget;

    // The runtime's budget when this service belongs to a main window. A service made without a runtime,
    // as by an extension or a test, gets a budget of its own from the same setting.
    internal FrameCacheBudget FrameCacheBudget
    {
        get
        {
            if (_frameCacheBudget is { } budget)
                return budget;

            lock (_frameCacheBudgetLock)
            {
                return _frameCacheBudget ??= CreateFallbackFrameCacheBudget();
            }
        }
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            lock (_frameCacheBudgetLock)
                _frameCacheBudget = value;
        }
    }

    internal void ClearAllEditorCaches() => FrameCacheBudget.ClearAllEditorCaches();

    private FrameCacheBudget CreateFallbackFrameCacheBudget()
    {
        if (AppServices.GetService<GlobalConfiguration>() is { } configuration)
        {
            return new FrameCacheBudget(
                configuration
                    .EditorConfig.FrameCacheMaxSize.GetObservable()
                    .Select(value => (long)(value * 1024 * 1024))
            );
        }

        return new FrameCacheBudget(long.MaxValue);
    }
}
