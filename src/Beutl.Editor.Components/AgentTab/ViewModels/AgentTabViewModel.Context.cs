using Beutl.Agents;

namespace Beutl.Editor.Components.AgentTab.ViewModels;

internal sealed partial class AgentTabViewModel
{
    public bool CanManageContext => CanManageSelected && _controller?.CanConfigure == true;

    // A new thread shows it for the limits of the provider's plan, once they are known.
    public bool ShowContextMeter => Transcript.ContextUsage is not null || HasUsageLimits;
    public bool ShowContextMeterLabel => Transcript.ContextUsage is not null || ShowEmptyState;
    public double ContextMeterProgress =>
        UsedTokens is { } used && ContextWindow is > 0 ? Math.Clamp((double)used / ContextWindow.Value, 0, 1) : 0;
    public bool IsContextCritical => ContextMeterProgress >= .95;
    public bool IsContextWarning => ContextMeterProgress is >= .80 and < .95;
    public string ContextMeterLabel =>
        UsedTokens switch
        {
            0 => 0d.ToString("P0", CultureInfo.CurrentCulture),
            not null when ContextWindow is > 0 => ContextMeterProgress.ToString("P0", CultureInfo.CurrentCulture),
            _ => "—",
        };

    public string ContextMeterSummary =>
        string.Format(
            CultureInfo.CurrentCulture,
            AgentStrings.ContextMeterSummary,
            FormatTokenCount(UsedTokens),
            FormatTokenCount(ContextWindow),
            ContextMeterLabel
        );
    public string ContextMeterInput =>
        FormatMeterLine(AgentStrings.TurnInputTokens, Transcript.ContextUsage?.InputTokens);
    public string ContextMeterOutput =>
        FormatMeterLine(AgentStrings.TurnOutputTokens, Transcript.ContextUsage?.OutputTokens);
    public string ContextMeterCache =>
        FormatMeterLine(AgentStrings.TurnCachedInputTokens, Transcript.ContextUsage?.CachedInputTokens);

    private long? UsedTokens =>
        Transcript.ContextUsage is { } usage ? usage.UsedTokens
        : ShowEmptyState ? 0
        : null;
    private long? ContextWindow => Transcript.ContextUsage?.ContextWindowTokens ?? CurrentModel()?.ContextWindowTokens;

    public Task ClearContextAsync() => ConfigureThreadAsync((controller, ct) => controller.ClearContextAsync(ct));

    public Task CompactContextAsync() =>
        SelectedProvider is { } provider
            ? ConfigureThreadAsync((controller, ct) => controller.CompactContextAsync(provider.Descriptor, ct))
            : Task.CompletedTask;

    private static string? ContextCommand(string? prompt) =>
        prompt?.Trim().ToLowerInvariant() switch
        {
            "/clear" => "/clear",
            "/compact" => "/compact",
            _ => null,
        };

    private static string FormatTokenCount(long? count) => count?.ToString("N0", CultureInfo.CurrentCulture) ?? "—";

    private static string FormatMeterLine(string format, long? count) =>
        string.Format(CultureInfo.CurrentCulture, format, FormatTokenCount(count));

    private void NotifyContextMeter() =>
        Notify(
            nameof(ShowContextMeter),
            nameof(ShowContextMeterLabel),
            nameof(ContextMeterProgress),
            nameof(ContextMeterLabel),
            nameof(IsContextCritical),
            nameof(IsContextWarning),
            nameof(ContextMeterSummary),
            nameof(ContextMeterInput),
            nameof(ContextMeterOutput),
            nameof(ContextMeterCache)
        );
}
