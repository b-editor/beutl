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

    // Null for a service made without a runtime, whose rendered frames stay in memory.
    internal Func<FrameStore>? FrameStoreFactory { get; set; }

    internal void ClearAllEditorCaches() => FrameCacheBudget.ClearAllEditorCaches();

    private FrameCacheBudget CreateFallbackFrameCacheBudget()
    {
        return AppServices.GetService<GlobalConfiguration>() is { } configuration
            ? new FrameCacheBudget(configuration.EditorConfig)
            : new FrameCacheBudget(long.MaxValue);
    }
}
