using Beutl.AgentToolkit.Sessions;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.AgentToolkit.Tools;

public static class FontRefreshFilter
{
    // Reads the project's fonts that changed on disk since the last call, so a tool finds one the agent put there right
    // before. The editor's own watcher waits for a file to be complete, and the stdio server has none.
    public static IMcpRequestFilterBuilder AddFontRefreshFilter(this IMcpRequestFilterBuilder filters)
    {
        ArgumentNullException.ThrowIfNull(filters);
        return filters.AddCallToolFilter(next =>
            (context, cancellationToken) =>
            {
                IServiceProvider services = context.Services!;
                (
                    services.GetRequiredService<AgentSessionManager>().PeekSession()?.Fonts
                    ?? services.GetService<IOpenProjectFonts>()?.Fonts
                )?.RefreshOwn();
                return next(context, cancellationToken);
            }
        );
    }
}
