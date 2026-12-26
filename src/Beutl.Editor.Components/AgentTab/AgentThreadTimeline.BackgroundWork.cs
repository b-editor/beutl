using System.Collections.ObjectModel;
using System.ComponentModel;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab.ViewModels;
using FluentIcons.Common;

namespace Beutl.Editor.Components.AgentTab;

internal sealed partial class AgentThreadTimeline
{
    private Guid? _backgroundWorkTurnId;

    // The commands that go on in the background, whichever turn started them.
    private HashSet<(Guid? TurnId, string ToolCallId)> _inBackground = [];

    public AgentBackgroundWorkGroup BackgroundCommands { get; } =
        new(AgentStrings.BackgroundCommands, Icon.WindowConsole);
    public AgentBackgroundWorkGroup Subagents { get; } = new(AgentStrings.Subagents, Icon.People);
    public bool HasSubagents => Subagents.HasItems;
    public bool HasBackgroundWork
    {
        get;
        private set => Set(ref field, value);
    }
    public string BackgroundWorkCount =>
        (BackgroundCommands.Items.Count + Subagents.Items.Count).ToString(CultureInfo.CurrentCulture);

    public bool IsInBackground(AgentToolItem tool) => _inBackground.Contains((tool.TurnId, tool.ToolCallId));

    private void ApplyBackgroundWork(IReadOnlyList<AgentBackgroundCall> running)
    {
        var previous = _inBackground;
        SetInBackground(running);
        foreach (var key in previous.Union(_inBackground))
        {
            if (!_tools.TryGetValue(key, out var tool))
                continue;
            // A command that ends says how before this, but for one that its provider's crash took with it.
            if (!_inBackground.Contains(key))
                tool.FinishIfRunning(AgentToolStatus.Cancelled);
            UpdateStopAction(tool);
            UpdateGrouping(tool);
        }
    }

    private void SetInBackground(IReadOnlyList<AgentBackgroundCall>? running) =>
        _inBackground = [.. (running ?? []).Select(call => ((Guid?)call.TurnId, call.ToolCallId))];

    // A turn's work can be stopped while it runs, and a command in the background as long as it goes on.
    private void UpdateStopAction(AgentToolItem tool) =>
        tool.StopAction =
            (_stopWorkTurn.HasValue && tool.TurnId == _stopWorkTurn) || IsInBackground(tool) ? _stopWork : null;

    private void ResetBackgroundWork(Guid? turnId)
    {
        if (turnId == _backgroundWorkTurnId)
            return;

        _backgroundWorkTurnId = turnId;
        // The bar closes with what it shows, so it has to know before that goes.
        HasBackgroundWork = BackgroundCommands.Items.Any(IsInBackground);
        BackgroundCommands.Keep(IsInBackground);
        Subagents.Clear();
        NotifyBackgroundWork();
    }

    private void TrackBackgroundWork(AgentToolItem item)
    {
        if (item.IsBackgroundWork && item.Group is not null)
            UpdateGrouping(item);
        if (item.TurnId is null || (item.TurnId != _backgroundWorkTurnId && _backgroundWorkTurnId is not null))
            return;

        _backgroundWorkTurnId ??= item.TurnId;
        bool commandsChanged = BackgroundCommands.Track(item, item.IsBackground && !item.IsSubagent);
        bool subagentsChanged = Subagents.Track(item, item.IsSubagent);
        if (!commandsChanged && !subagentsChanged)
            return;
        HasBackgroundWork = BackgroundCommands.HasItems || HasSubagents;
        NotifyBackgroundWork();
    }

    private void NotifyBackgroundWork() => Notify(nameof(HasSubagents), nameof(BackgroundWorkCount));
}

internal sealed class AgentBackgroundWorkGroup(string label, Icon icon) : AgentBindable
{
    private readonly ObservableCollection<AgentToolItem> _items = [];

    public IReadOnlyList<AgentToolItem> Items => _items;
    public string Label => label;
    public Icon Icon => icon;
    public bool HasItems => _items.Count > 0;
    public bool IsRunning => _items.Any(item => item.IsInProgress);
    public string Counter
    {
        get
        {
            if (!HasItems)
                return "";
            int running = _items.Count(item => item.IsInProgress);
            int count = running > 0 ? running : _items.Count(item => item.IsSuccessful);
            return $"{count}/{_items.Count}";
        }
    }
    public string? Summary =>
        (_items.LastOrDefault(item => item.IsInProgress) ?? _items.LastOrDefault()) is { } current
            ? $"{current.Status} · {current.Title}"
            : null;

    public bool Track(AgentToolItem item, bool include)
    {
        bool contains = _items.Contains(item);
        if (contains == include)
            return false;

        if (include)
        {
            _items.Add(item);
            item.PropertyChanged += OnItemChanged;
        }
        else
        {
            item.PropertyChanged -= OnItemChanged;
            _items.Remove(item);
        }
        Notify(nameof(HasItems));
        NotifySummary();
        return true;
    }

    public void Clear() => Keep(static _ => false);

    public void Keep(Func<AgentToolItem, bool> keeps)
    {
        for (int i = _items.Count - 1; i >= 0; i--)
        {
            if (keeps(_items[i]))
                continue;
            _items[i].PropertyChanged -= OnItemChanged;
            _items.RemoveAt(i);
        }
        Notify(nameof(HasItems));
        NotifySummary();
    }

    private void OnItemChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(AgentToolItem.Status) or nameof(AgentToolItem.Title))
            NotifySummary();
    }

    private void NotifySummary() => Notify(nameof(IsRunning), nameof(Counter), nameof(Summary));
}
