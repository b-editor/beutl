using Avalonia.Input;
using Avalonia.Threading;
using Beutl.Api.Services;
using Beutl.Controls.Navigation;
using Beutl.Controls.PropertyEditors;
using Reactive.Bindings;

namespace Beutl.ViewModels.SettingsPages;

public class KeyMapSettingsGroup(int order, string title, KeyMapSettingsItem[] items)
{
    // An extension can be called like one of Beutl's groups, so the title alone does not tell which one this is.
    internal (int Order, string Title) Key => (order, Title);

    public string Title { get; } = title;

    public KeyMapSettingsItem[] Items { get; } = items;

    public ReactivePropertySlim<bool> IsExpanded { get; init; } = new(false);
}

// A command, with each of its keys.
public class KeyMapSettingsItem
{
    private readonly ContextCommandManager _commandManager;

    public KeyMapSettingsItem(ContextCommandEntry command, ContextCommandManager commandManager)
    {
        _commandManager = commandManager;
        Command = command;
        int slots = Math.Max(1, ContextCommandManager.CurrentGestures(command).Count());
        Keys =
        [
            .. Enumerable.Range(0, slots)
                .Where(index => ContextCommandManager.IsListed(command, ContextCommandManager.CurrentPlatform, index))
                .Select(index => new KeyMapSettingsKey(this, index)),
        ];
    }

    public ContextCommandEntry Command { get; }

    // What the rest of the app calls it.
    internal string CommandName => Command.Definition.DisplayName ?? Command.Definition.Id;

    public string DisplayName => Command.Definition.ShortName ?? CommandName;

    public KeyMapSettingsKey[] Keys { get; }

    public string? ConflictMessage { get; internal set; }

    public ReactivePropertySlim<bool> ShowReset { get; } = new(false);

    public void Reset() => _commandManager.ResetKeyGestures(Command, ContextCommandManager.CurrentPlatform);

    internal void SetKeyGesture(int gestureIndex, KeyGesture? gesture)
        => _commandManager.ChangeKeyGesture(Command, gesture, ContextCommandManager.CurrentPlatform, gestureIndex);
}

// One key of a command. Remapping it leaves the command's others, such as Escape beside V, as they are.
public class KeyMapSettingsKey
{
    internal KeyMapSettingsKey(KeyMapSettingsItem item, int gestureIndex)
    {
        Item = item;
        GestureIndex = gestureIndex;
        KeyGesture = new ReactiveProperty<KeyGesture?>(ContextCommandManager.CurrentGestures(item.Command).ElementAtOrDefault(gestureIndex));
    }

    public KeyMapSettingsItem Item { get; }

    // Its place among the command's keys on this platform.
    public int GestureIndex { get; }

    public ReactiveProperty<KeyGesture?> KeyGesture { get; }

    public void SetKeyGesture(KeyGesture? gesture)
    {
        // Persist before updating the UI so a throwing ChangeKeyGesture leaves the displayed binding untouched.
        Item.SetKeyGesture(GestureIndex, gesture);
        KeyGesture.Value = gesture;
    }
}

public class KeyMapSettingsPageViewModel : PageContext, IDisposable
{
    private readonly ContextCommandManager _commandManager;
    private readonly ExtensionProvider _extensionProvider;
    private readonly IDisposable _searchSubscription;
    private KeyMapSettingsGroup[] _allGroups = [];
    private bool _disposed;

    public KeyMapSettingsPageViewModel(ContextCommandManager commandManager, ExtensionProvider extensionProvider)
    {
        _commandManager = commandManager;
        _extensionProvider = extensionProvider;
        _searchSubscription = SearchText.Subscribe(_ => FilterGroups());
        _commandManager.GesturesChanged += OnGesturesChanged;
        Refresh();
    }

    public ReactivePropertySlim<string?> SearchText { get; } = new();

    public KeyMapSettingsGroup[] Group => _allGroups;

    public ReactivePropertySlim<KeyMapSettingsGroup[]> VisibleGroups { get; } = new([]);

    public ReactivePropertySlim<bool> HasResults { get; } = new();

    private void OnGesturesChanged(object? sender, EventArgs e)
        => Dispatcher.UIThread.Post(Refresh);

    private void Refresh()
    {
        if (_disposed) return;

        var expanded = _allGroups.ToDictionary(group => group.Key, group => group.IsExpanded);
        var listed = new List<((int Order, string Title) Group, KeyMapSettingsItem Item)>();
        foreach (IGrouping<Type, ContextCommandEntry> entries in _commandManager.GetDefinitions()
                     .Where(entry => entry.Definition.RunsFromKeys)
                     .GroupBy(entry => entry.ExtensionType))
        {
            if (_extensionProvider.AllExtensions.FirstOrDefault(extension => extension.GetType() == entries.Key) is not { } extension)
                continue;

            KeyMapSettingsItem[] items = [.. entries.Select(entry => new KeyMapSettingsItem(entry, _commandManager))];
            MarkConflicts(items);
            listed.AddRange(items.Select(item => (KeyMapGroups.Find(item.Command, extension), item)));
        }

        _allGroups =
        [
            .. listed.GroupBy(entry => entry.Group, entry => entry.Item)
                .OrderBy(group => group.Key.Order)
                .Select(group => new KeyMapSettingsGroup(group.Key.Order, group.Key.Title, [.. group.OrderByDescending(item => KeyMapGroups.IsFirst(item.Command))])
                {
                    IsExpanded = expanded.GetValueOrDefault(group.Key) ?? new(false)
                }),
        ];

        FilterGroups();
    }

    private static void MarkConflicts(KeyMapSettingsItem[] items)
    {
        // Two bindings only compete on the same extension and command context. Use Matches
        // for equivalences such as the keypad Add key and OemPlus.
        var boundKeys = items
            .SelectMany(item => ContextCommandManager.CurrentGestures(item.Command).OfType<KeyGesture>(), (item, gesture) => (Item: item, Gesture: gesture))
            .GroupBy(key => (key.Item.Command.Definition.KeyboardContextType, key.Gesture.KeyModifiers));

        var conflicts = new Dictionary<KeyMapSettingsItem, HashSet<string>>();
        foreach (var scope in boundKeys)
        {
            foreach ((KeyMapSettingsItem item, KeyGesture gesture) in scope)
            {
                var input = new KeyEventArgs { Key = gesture.Key, KeyModifiers = gesture.KeyModifiers };
                string? exclusiveGroup = item.Command.Definition.ExclusiveKeyboardGroup;
                string[] others = [.. scope
                    .Where(other => other.Item != item && other.Gesture.Matches(input)
                        && (exclusiveGroup is null || other.Item.Command.Definition.ExclusiveKeyboardGroup != exclusiveGroup))
                    .Select(other => other.Item.CommandName)];
                if (others.Length == 0) continue;

                if (!conflicts.TryGetValue(item, out HashSet<string>? names)) conflicts[item] = names = [];
                names.UnionWith(others);
            }
        }

        foreach ((KeyMapSettingsItem item, HashSet<string> names) in conflicts)
            item.ConflictMessage = string.Format(SettingsStrings.Keymap_Conflict, string.Join(", ", names));
    }

    private static KeyMapSettingsItem[] FindItems(KeyMapSettingsGroup group, SearchWords words)
        => words.Match(group.Title)
            ? group.Items
            : [.. group.Items.Where(item => words.Match(
            [
                group.Title, item.DisplayName, item.CommandName, item.Command.Definition.Id, item.Command.Definition.Description,
                .. ContextCommandManager.CurrentGestures(item.Command).SelectMany(gesture => new[] { gesture?.ToString(), gesture?.ToString("p", null) }),
            ]))];

    // Whether a search for the text would show a command.
    internal bool HasMatch(string? text)
    {
        SearchWords words = SearchWords.Parse(text);
        return Array.Exists(_allGroups, group => FindItems(group, words).Length > 0);
    }

    private void FilterGroups()
    {
        SearchWords words = SearchWords.Parse(SearchText.Value);
        var visible = new List<KeyMapSettingsGroup>();
        foreach (KeyMapSettingsGroup group in _allGroups)
        {
            KeyMapSettingsGroup result = group;
            if (!words.IsEmpty)
            {
                KeyMapSettingsItem[] matches = FindItems(group, words);
                if (matches.Length == 0) continue;

                result = new KeyMapSettingsGroup(group.Key.Order, group.Title, matches) { IsExpanded = new(true) };
            }

            foreach (KeyMapSettingsItem item in result.Items)
                item.ShowReset.Value = _commandManager.HasCustomKeyGestures(item.Command, ContextCommandManager.CurrentPlatform);
            visible.Add(result);
        }

        VisibleGroups.Value = [.. visible];
        HasResults.Value = visible.Count > 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _commandManager.GesturesChanged -= OnGesturesChanged;
        _searchSubscription.Dispose();
        SearchText.Dispose();
        VisibleGroups.Dispose();
        HasResults.Dispose();
    }
}
