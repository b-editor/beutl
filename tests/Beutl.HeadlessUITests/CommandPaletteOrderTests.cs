using System.Reactive;
using System.Reactive.Subjects;
using Avalonia.Headless.NUnit;
using Beutl.Api.Services;
using Beutl.Configuration;
using Beutl.Extensibility;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using static Beutl.HeadlessUITests.CommandPaletteTestHost;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class CommandPaletteOrderTests
{
    private readonly HashSet<string> _disabled = [];
    private readonly Subject<Unit> _stateChanged = new();
    private string[] _recentBefore = [];

    private static ViewConfig ViewConfig => TestShell.Configuration.ViewConfig;

    [SetUp]
    public void SetUp()
    {
        _recentBefore = [.. ViewConfig.RecentCommands];
        ViewConfig.RecentCommands.Clear();
        _disabled.Clear();
    }

    [TearDown]
    public void TearDown() => ViewConfig.RecentCommands.Replace(_recentBefore);

    [AvaloniaTest]
    public void Opened_palette_lists_recent_commands_then_the_declared_order_and_disabled_ones_last()
    {
        ViewConfig.RecentCommands.Replace(["test.trim", "removed.command", "test.paste", "test.save"]);
        _disabled.UnionWith(["test.open", "test.paste"]);
        using CommandPaletteViewModel palette = CreatePalette();

        palette.Open();

        Assert.That(Ids(palette), Is.EqualTo(new[]
        {
            "test.trim", "test.save",
            "test.zoom", "test.saveAll", "test.autoSave", "test.export",
            "test.paste", "test.open"
        }));
        Assert.That(palette.SelectedCommand.Value!.Command.Id, Is.EqualTo("test.trim"));
    }

    [AvaloniaTest]
    public async Task Search_ranks_the_whole_name_then_names_then_descriptions_then_categories()
    {
        using CommandPaletteViewModel palette = CreatePalette();
        palette.Open();

        await SearchAsync(palette, "save");
        Assert.That(Ids(palette), Is.EqualTo(new[] { "test.save", "test.saveAll", "test.autoSave", "test.export" }));

        // The category starts with the query, and the description has it further in.
        await SearchAsync(palette, "studio");
        Assert.That(Ids(palette)[..2], Is.EqualTo(new[] { "test.open", "test.zoom" }));
    }

    [AvaloniaTest]
    public async Task Search_ranks_enabled_and_recent_commands_first_among_equal_matches_only()
    {
        ViewConfig.RecentCommands.Replace(["test.export", "test.autoSave"]);
        _disabled.Add("test.save");
        using CommandPaletteViewModel palette = CreatePalette();
        palette.Open();

        await SearchAsync(palette, "save");

        // Save is what the query names, so Enter must not run another command while it is disabled.
        Assert.That(Ids(palette), Is.EqualTo(new[] { "test.save", "test.autoSave", "test.saveAll", "test.export" }));
        Assert.That(palette.SelectedCommand.Value!.Command.Id, Is.EqualTo("test.save"));

        _disabled.Add("test.autoSave");
        _stateChanged.OnNext(Unit.Default);
        await UntilAsync(() => palette.FilteredCommands.Count(item => !item.IsEnabled) == 2);
        Assert.That(Ids(palette), Is.EqualTo(new[] { "test.save", "test.saveAll", "test.autoSave", "test.export" }));
    }

    [AvaloniaTest]
    public async Task A_new_query_selects_its_best_match_and_a_state_change_keeps_the_selection()
    {
        using CommandPaletteViewModel palette = CreatePalette();
        palette.Open();
        palette.SelectedCommand.Value = palette.FilteredCommands.Single(item => item.Command.Id == "test.export");

        await SearchAsync(palette, "save");
        Assert.That(palette.SelectedCommand.Value!.Command.Id, Is.EqualTo("test.save"));

        palette.SelectedCommand.Value = palette.FilteredCommands.Single(item => item.Command.Id == "test.autoSave");
        _disabled.Add("test.saveAll");
        _stateChanged.OnNext(Unit.Default);
        await UntilAsync(() => palette.FilteredCommands.Any(item => !item.IsEnabled));
        Assert.That(palette.SelectedCommand.Value!.Command.Id, Is.EqualTo("test.autoSave"));
    }

    [AvaloniaTest]
    public async Task A_command_run_from_the_palette_comes_first_the_next_time()
    {
        using CommandPaletteViewModel palette = CreatePalette();
        foreach (string id in new[] { "test.export", "test.trim", "test.export" })
        {
            palette.Open();
            palette.SelectedCommand.Value = palette.FilteredCommands.Single(item => item.Command.Id == id);
            await palette.ExecuteSelectedAsync();
        }

        palette.Open();

        Assert.That(ViewConfig.RecentCommands, Is.EqualTo(new[] { "test.export", "test.trim" }));
        Assert.That(Ids(palette)[..3], Is.EqualTo(new[] { "test.export", "test.trim", "test.zoom" }));
    }

    [AvaloniaTest]
    public async Task A_command_still_runs_when_the_recent_commands_cannot_be_saved()
    {
        int runs = 0;
        var (palette, _) = CommandPaletteTestHost.CreatePalette(_ =>
        {
            runs++;
            return Task.CompletedTask;
        });
        using (palette)
        {
            ViewConfig.ConfigurationChanged += FailToSave;
            try
            {
                palette.Open();
                await palette.ExecuteSelectedAsync();
            }
            finally
            {
                ViewConfig.ConfigurationChanged -= FailToSave;
            }

            Assert.That((runs, palette.IsOpen.Value), Is.EqualTo((1, false)));
        }

        static void FailToSave(object? sender, EventArgs e) => throw new IOException("The disk is full.");
    }

    private static string[] Ids(CommandPaletteViewModel palette)
        => [.. palette.FilteredCommands.Select(item => item.Command.Id)];

    private static async Task SearchAsync(CommandPaletteViewModel palette, string query)
    {
        // Each query here matches another number of commands than the list before it had.
        int before = palette.FilteredCommands.Count;
        palette.Query.Value = query;
        await UntilAsync(() => palette.FilteredCommands.Count != before);
    }

    private CommandPaletteViewModel CreatePalette()
    {
        var provider = new ExtensionProvider(new ExtensionConfig());
        var extension = new OrderExtension(_disabled);
        provider.AddExtensions(-45010, [extension]);
        var editor = new EditorService(provider, TestShell.MainViewModel.AppServices, TestShell.Sessions);
        var manager = new ContextCommandManager(new ContextCommandSettingsStore(), new NotificationService());
        manager.Register(extension);
        var service = new CommandPaletteService(
            manager, new FixedHandlerProvider(new NotifyingHandler(_stateChanged)), () => null, editor, provider);
        return new CommandPaletteViewModel(service, editor);
    }

    private sealed class NotifyingHandler(IObservable<Unit> stateChanged) : IContextCommandStateNotifier
    {
        public IObservable<Unit> CanExecuteChanged => stateChanged;
    }

    private sealed class OrderExtension(HashSet<string> disabled) : ViewExtension
    {
        public override string DisplayName => "Studio";

        public override IEnumerable<ContextCommandDefinition> ContextCommands =>
        [
            Command("test.zoom", "Zoom"),
            Command("test.trim", "Trim"),
            Command("test.saveAll", "Save All"),
            Command("test.autoSave", "Toggle Autosave"),
            Command("test.save", "Save"),
            Command("test.export", "Export", "Save the scene as a video"),
            Command("test.paste", "Paste"),
            Command("test.open", "Open", "Open a project in the studio"),
        ];

        private ContextCommandDefinition Command(string id, string name, string? description = null)
            => new ContextCommandDefinition<NotifyingHandler>(id, name, description)
            {
                CanExecuteOn = (_, _) => !disabled.Contains(id),
                ExecuteOnAsync = (_, _) => Task.CompletedTask
            };
    }
}
