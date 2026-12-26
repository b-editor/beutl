using Avalonia.Threading;
using Beutl.Agents;

namespace Beutl.Editor.Components.AgentTab.ViewModels;

internal sealed partial class AgentTabViewModel
{
    // Counts down to a reset, and notices it.
    private readonly DispatcherTimer _usageTimer = new(DispatcherPriority.Background, Dispatcher.UIThread)
    {
        Interval = TimeSpan.FromSeconds(10),
    };

    // The limits of the provider's plan. They belong to the account, so every thread and tab of the provider shows the same.
    public IReadOnlyList<AgentUsageLimitRow> UsageLimits { get; private set; } = [];
    public bool HasUsageLimits => UsageLimits.Count > 0;
    public AgentUsageNotice? UsageNotice { get; private set; }
    public bool HasUsageNotice => UsageNotice is not null;
    private bool HasMessageToSend => CanSubmitPrompt && !HasContextCommand;

    private void OnUsageLimitsChanged(string providerId) =>
        Post(() =>
        {
            if (providerId == SelectedProvider?.Descriptor.Id)
                UpdateUsage();
        });

    // Asks for the limits when they matter: as the user writes, or looks for them.
    internal async Task RequestUsageLimitsAsync()
    {
        if (_disposed || SelectedProvider is not { IsAvailable: true } provider)
            return;
        var ct = _lifetime.Token;
        Guid? threadId = _selectedThread?.ProviderId == provider.Descriptor.Id ? _selectedThread.Id : null;
        try
        {
            await _host.Runtime.RequestUsageLimitsAsync(provider.Descriptor, threadId, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private void UpdateUsage()
    {
        if (_disposed)
            return;
        var now = DateTimeOffset.UtcNow;
        // One that has reset since says nothing any more.
        AgentUsageLimit[] limits =
            SelectedProvider is { } provider && _host.Runtime.GetUsageLimits(provider.Descriptor.Id) is { } plan
                ? [.. plan.Limits.Where(limit => !(limit.ResetsAt <= now))]
                : [];
        _usageTimer.IsEnabled = limits.Any(limit => limit.ResetsAt is not null);

        AgentUsageLimitRow[] rows =
        [
            .. limits.Select(limit => new AgentUsageLimitRow(
                AgentUsageFormat.Name(limit),
                limit.ResetsAt is { } resetsAt
                    ? $"{AgentUsageFormat.Percent(limit.UsedPercent)} · {FormatReset(resetsAt)}"
                    : AgentUsageFormat.Percent(limit.UsedPercent),
                limit.UsedPercent
            )),
        ];
        if (!rows.SequenceEqual(UsageLimits))
        {
            UsageLimits = rows;
            Notify(nameof(UsageLimits), nameof(HasUsageLimits));
            NotifyContextMeter();
        }

        var notice = CreateUsageNotice(limits, now);
        if (notice is not null && _host.ThreadSessions.IsUsageNoticeClosed(notice.Key))
            notice = null;
        if (notice != UsageNotice)
        {
            UsageNotice = notice;
            Notify(nameof(UsageNotice), nameof(HasUsageNotice));
        }
    }

    private AgentUsageNotice? CreateUsageNotice(AgentUsageLimit[] limits, DateTimeOffset now)
    {
        var culture = CultureInfo.CurrentCulture;
        var stoppedTurn = Transcript.LimitedTurnId;
        bool canAct = CanConfigure && ShowComposer;
        AgentUsageLimit[] applying = [.. limits.Where(AppliesToModel)];
        // The one that resets last holds requests back for the longest.
        if (applying.Where(limit => limit.IsReached).MaxBy(limit => limit.ResetsAt) is { } reached)
        {
            bool canSend =
                canAct
                && reached.ResetsAt is not null
                && (HasMessageToSend || (stoppedTurn is not null && _controller?.HasScheduledMessages != true));
            return new(
                AgentUsageNoticeKind.Reached,
                stoppedTurn?.ToString() ?? CreateKey(reached),
                string.Format(culture, AgentStrings.UsageLimitReached, ProviderName, AgentUsageFormat.Name(reached)),
                reached.ResetsAt is { } resetsAt
                    ? string.Format(
                        culture,
                        AgentStrings.UsageLimitResetsIn,
                        AgentUsageFormat.Time(resetsAt),
                        AgentUsageFormat.Remaining(resetsAt - now)
                    )
                    : null,
                canSend
                    ? string.Format(
                        culture,
                        AgentStrings.UsageLimitSendAt,
                        AgentUsageFormat.Time(reached.ResetsAt!.Value)
                    )
                    : null,
                reached.ResetsAt,
                canAct
            );
        }
        if (stoppedTurn is { } turnId)
        {
            // Nothing is left to do about one that is about to go on by itself.
            return _controller?.HasScheduledMessages == true
                ? null
                : new(
                    AgentUsageNoticeKind.Stopped,
                    turnId.ToString(),
                    AgentStrings.UsageLimitStopped,
                    SendLabel: canAct ? AgentStrings.UsageLimitSendAgain : null
                );
        }
        return
            applying
                .Where(limit => limit.UsedPercent >= AgentUsageFormat.WarningPercent)
                .MaxBy(limit => limit.UsedPercent)
                is { } nearly
            ? new(
                AgentUsageNoticeKind.Warning,
                CreateKey(nearly),
                string.Format(
                    culture,
                    AgentStrings.UsageLimitUsed,
                    AgentUsageFormat.Name(nearly),
                    AgentUsageFormat.Percent(nearly.UsedPercent)
                ),
                nearly.ResetsAt is { } nextReset ? FormatReset(nextReset) : null
            )
            : null;
    }

    // The same notice until the limit resets, which the provider can report a moment apart, and another one once it is reached.
    private string CreateKey(AgentUsageLimit limit) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{SelectedProvider?.Descriptor.Id}/{limit.WindowMinutes}/{limit.Model}/{limit.IsReached}/{limit.ResetsAt?.AddMinutes(5).UtcDateTime:yyyyMMddHH}"
        );

    private static string FormatReset(DateTimeOffset time) =>
        string.Format(CultureInfo.CurrentCulture, AgentStrings.UsageLimitResets, AgentUsageFormat.Time(time));

    // A plan can limit a model by itself, which it names as people do: "Opus" for claude-opus-5-6.
    private bool AppliesToModel(AgentUsageLimit limit)
    {
        if (limit.Model is not { } name)
            return true;
        var model = CurrentModel();
        return new[] { EffectiveModel.Id, model?.Id, model?.ResolvedModelId, model?.DisplayName }.Any(id =>
            id is not null && Letters(id).Contains(Letters(name), StringComparison.OrdinalIgnoreCase)
        );

        static string Letters(string text) => string.Concat(text.Where(char.IsLetterOrDigit));
    }

    public void CloseUsageNotice()
    {
        if (UsageNotice is { } notice)
            _host.ThreadSessions.CloseUsageNotice(notice.Key);
    }

    // Sends what the limit keeps back: the message in the composer, or else the one that it stopped.
    public Task SendLimitedAsync()
    {
        if (UsageNotice is not { CanSend: true } notice)
            return Task.CompletedTask;
        return notice.IsReached && HasMessageToSend
            ? SendOnceNotesArriveAsync(() => HasMessageToSend, () => SubmitAsync(steer: false, notice.SendAt))
            : ResendStoppedAsync(notice.SendAt);
    }

    private Task ResendStoppedAsync(DateTimeOffset? sendAt)
    {
        if (
            !CanActOnMessages
            || Transcript.LimitedTurnId is not { } turnId
            || _controller is not { } controller
            || SelectedProvider is not { IsAvailable: true } provider
        )
            return Task.CompletedTask;

        AgentUserItem[] asked = [.. _timeline.OfType<AgentUserItem>().Where(item => item.TurnId == turnId)];
        // What the agent did before the limit stopped it is in the conversation and in the scene, so it goes on from there.
        bool goesOn =
            asked.Length == 0
            || _timeline.Any(item =>
                item.TurnId == turnId
                && item
                    is AgentAssistantItem
                        or AgentToolItem
                        or AgentToolGroupItem
                        or AgentSurfaceItem
                        or AgentHistoryItem
            );
        return ManageAsync(async ct =>
        {
            AgentQueuedMessage message = goesOn
                ? new(_editor, provider.Descriptor, AgentStrings.UsageLimitContinue, IncludeSceneContext, [], [], null)
                : BuildRetryMessage(provider.Descriptor, asked);
            message.SendAt = sendAt;
            if (goesOn)
                _ = controller.SubmitAsync(message);
            else
                await controller.RewindTurnAsync(turnId, ct, message);
        });
    }
}
