using Beutl.Agents;
using FluentIcons.Common;

namespace Beutl.Editor.Components.AgentTab.ViewModels;

// A limit of the provider's plan, in the details of the context meter.
internal sealed record AgentUsageLimitRow(string Label, string Detail, double UsedPercent)
{
    public bool IsWarning => UsedPercent >= AgentUsageFormat.WarningPercent;
}

// Reached: the provider takes no more requests. Stopped: it does again, or another provider was chosen, and the message that
// the limit stopped is still unanswered.
internal enum AgentUsageNoticeKind
{
    Warning,
    Reached,
    Stopped,
}

// What stands above the composer about the limits. Key tells a notice that the user has closed from the next one. SendLabel is
// null when there is nothing to send, and SendAt when it would be sent at once.
internal sealed record AgentUsageNotice(
    AgentUsageNoticeKind Kind,
    string Key,
    string Title,
    string? Detail = null,
    string? SendLabel = null,
    DateTimeOffset? SendAt = null,
    bool CanChooseModel = false
)
{
    public bool IsWarning => Kind == AgentUsageNoticeKind.Warning;
    public bool IsReached => Kind == AgentUsageNoticeKind.Reached;
    public Icon Icon => Kind == AgentUsageNoticeKind.Warning ? Icon.Gauge : Icon.Clock;
    public bool HasDetail => Detail is not null;
    public bool HasActions => CanSend || CanChooseModel;
    public bool CanSend => SendLabel is not null;
}

internal static class AgentUsageFormat
{
    public const double WarningPercent = 80;

    public static string Name(AgentUsageLimit limit)
    {
        var culture = CultureInfo.CurrentCulture;
        // A window can come out a minute short.
        int hours = (int)Math.Round((limit.WindowMinutes ?? 0) / 60d);
        int days = (int)Math.Round(hours / 24d);
        string name = hours switch
        {
            <= 0 => AgentStrings.UsageLimit,
            < 24 => string.Format(culture, AgentStrings.UsageLimitHours, hours),
            _ when days == 7 => AgentStrings.UsageLimitWeek,
            _ => string.Format(culture, AgentStrings.UsageLimitDays, days),
        };
        return limit.Model is { } model ? $"{name} ({model})" : name;
    }

    public static string Percent(double percent) =>
        (Math.Floor(percent) / 100).ToString("P0", CultureInfo.CurrentCulture);

    // With the day, unless it is today.
    public static string Time(DateTimeOffset time)
    {
        var culture = CultureInfo.CurrentCulture;
        var local = time.ToLocalTime();
        string clock = local.ToString("t", culture);
        return local.Date == DateTimeOffset.Now.Date ? clock : $"{local.ToString("M", culture)} {clock}";
    }

    public static string Remaining(TimeSpan time)
    {
        var culture = CultureInfo.CurrentCulture;
        int minutes = Math.Max(1, (int)Math.Ceiling(time.TotalMinutes));
        return minutes switch
        {
            < 60 => string.Format(culture, AgentStrings.RemainingMinutes, minutes),
            < 24 * 60 => string.Format(culture, AgentStrings.RemainingHours, minutes / 60, minutes % 60),
            _ => string.Format(culture, AgentStrings.RemainingDays, minutes / (24 * 60), minutes / 60 % 24),
        };
    }
}
