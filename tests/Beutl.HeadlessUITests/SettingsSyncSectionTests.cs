using System.Globalization;
using System.Reactive.Linq;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.SettingsSync;
using Beutl.Editor.Components.WebBrowserTab;
using Beutl.Language;
using Beutl.Pages.SettingsPages;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.UnitTests.Api.SettingsSync;
using Beutl.ViewModels.SettingsPages;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.Time.Testing;
using State = Beutl.ViewModels.SettingsPages.SettingsSyncSectionState;

namespace Beutl.HeadlessUITests;

// The "Settings sync" section of the Account settings page (#5088), over the real service and the in-memory server.
// With BEUTL_HEADLESS_CAPTURE_DIR set, the page tests save each state as settings-sync/<name>.png.
[TestFixture, NonParallelizable]
public sealed partial class SettingsSyncSectionTests
{
    private const string Account = SettingsSyncTestEnvironment.Account;
    private const string Settings = SettingsSyncSettingsDocument.DocumentName;
    private const string Keymap = SettingsSyncKeymapDocument.DocumentName;
    private const string Environments = SettingsSyncEnvironmentsDocument.DocumentName;
    private const string PickerPins = SettingsSyncPickerPinsDocument.DocumentName;
    private const string Browser = SettingsSyncBrowserDocument.DocumentName;

    private readonly List<IDisposable> _disposables = [];
    private FakeSettingsSyncServer _server = null!;
    private FakeTimeProvider _time = null!;

    [SetUp]
    public void SetUp()
    {
        _server = new FakeSettingsSyncServer();
        _time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
    }

    [TearDown]
    public void TearDown()
    {
        for (int i = _disposables.Count - 1; i >= 0; i--)
            _disposables[i].Dispose();

        _disposables.Clear();
    }

    [AvaloniaTest]
    public async Task Without_the_service_the_section_is_unavailable_and_does_nothing()
    {
        using var section = new SettingsSyncSectionViewModel(null, Observable.Return(true));

        bool asks = await section.BeginTurnOnAsync();
        await section.SyncNowAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(asks, Is.False);
            Assert.That(section.State.Value, Is.EqualTo(State.Unavailable));
            Assert.That(section.StatusText.Value, Is.EqualTo(SettingsStrings.SettingsSync_Unavailable));
            Assert.That(section.Categories, Is.Empty);
            Assert.That(section.CanTurnOn.Value, Is.False);
        }
    }

    [AvaloniaTest]
    public async Task Signed_out_the_section_says_what_a_sign_in_does()
    {
        SettingsSyncTestEnvironment environment = Launch("PC-1");
        SettingsSyncSectionViewModel section = Section(environment);

        environment.SignOut();
        await WaitUntilAsync(() => section.State.Value == State.SignedOut);
        string whileOff = section.StatusText.Value;

        environment.SignIn();
        await section.BeginTurnOnAsync();
        await WaitUntilAsync(() => section.State.Value == State.On);
        environment.SignOut();
        await WaitUntilAsync(() => section.State.Value == State.SignedOut);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(whileOff, Is.EqualTo(SettingsStrings.SettingsSync_SignInRequired));
            Assert.That(section.StatusText.Value, Is.EqualTo(SettingsStrings.SettingsSync_Status_SignedOut));
            Assert.That(section.IsStatusCaution.Value, Is.False);
            Assert.That(section.CanTurnOn.Value, Is.False);
            Assert.That(section.Environments, Is.Empty);
        }

        environment.SignIn();
        await WaitUntilAsync(() => section.State.Value == State.On);
    }

    [AvaloniaTest]
    public async Task With_an_empty_cloud_turning_on_uploads_without_asking()
    {
        SettingsSyncTestEnvironment environment = Launch("PC-1");
        environment.Configuration.EditorConfig.TimelineLayerSize.Value = TimelineLayerSize.Large;
        SettingsSyncSectionViewModel section = Section(environment);
        Assert.That(section.State.Value, Is.EqualTo(State.Off));
        Assert.That(section.StatusText.Value, Is.EqualTo(SettingsStrings.SettingsSync_Description));

        bool asks = await section.BeginTurnOnAsync();
        await WaitUntilAsync(() => section.State.Value == State.On);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(asks, Is.False);
            Assert.That(_server.Read(Account, Settings), Is.Not.Null);
            Assert.That(_server.Read(Account, Keymap), Is.Not.Null);
            Assert.That(CloudEnvironments().ContainsKey(environment.Id), Is.True);
            Assert.That(
                section.Categories.Select(category => (category.Name, category.IsOn.Value)),
                Is.EqualTo(new[] { (Settings, true), (Keymap, true) })
            );
            Assert.That(
                section.Categories.Select(category => category.DisplayName),
                Is.EqualTo(new[] { Strings.Settings, SettingsStrings.Keymap })
            );
            Assert.That(section.StatusText.Value, Is.EqualTo(LastSynced(_time.GetUtcNow())));
            Assert.That(section.IsStatusCaution.Value, Is.False);
            Assert.That(
                section.Environments.Select(row => (row.Id, row.IsThisEnvironment, row.Name.Value)),
                Is.EqualTo(new[] { (environment.Id, true, environment.Service.EnvironmentName) })
            );
        }
    }

    // The key behavior: with data in the cloud nothing happens until the user chooses, and each choice keeps its side.
    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task With_data_in_the_cloud_turning_on_waits_for_the_choice_and_follows_it(bool useCloud)
    {
        SettingsSyncEnableChoice choice = useCloud
            ? SettingsSyncEnableChoice.UseCloud
            : SettingsSyncEnableChoice.ReplaceCloud;
        SettingsSyncTestEnvironment first = Launch("PC-1");
        first.Configuration.EditorConfig.TimelineLayerSize.Value = TimelineLayerSize.Large;
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncTestEnvironment second = Launch("PC-2");
        second.Configuration.EditorConfig.TimelineLayerSize.Value = TimelineLayerSize.Medium;
        SettingsSyncSectionViewModel section = Section(second);
        int puts = _server.PutCount;

        bool asks = await section.BeginTurnOnAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(asks, Is.True);
            Assert.That(section.State.Value, Is.EqualTo(State.Off));
            Assert.That(_server.PutCount, Is.EqualTo(puts), "Nothing may be written before the choice.");
            Assert.That(
                second.Configuration.EditorConfig.TimelineLayerSize.Value,
                Is.EqualTo(TimelineLayerSize.Medium)
            );
        }

        await section.TurnOnAsync(choice);
        await WaitUntilAsync(() => section.State.Value == State.On);
        await first.Service.SyncNowAsync();

        TimelineLayerSize expected =
            choice == SettingsSyncEnableChoice.UseCloud ? TimelineLayerSize.Large : TimelineLayerSize.Medium;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(second.Configuration.EditorConfig.TimelineLayerSize.Value, Is.EqualTo(expected));
            Assert.That(first.Configuration.EditorConfig.TimelineLayerSize.Value, Is.EqualTo(expected));
            Assert.That(section.Environments.Select(row => row.Id), Is.EqualTo(new[] { second.Id, first.Id }));
        }
    }

    // Turning one category off and on again passes only that document. Turning every document on would settle the ones
    // already on by the choice again and drop their pending edits.
    [AvaloniaTest]
    public async Task One_category_turns_off_and_on_without_touching_the_others()
    {
        SettingsSyncTestEnvironment environment = Launch("PC-1");
        SettingsSyncSectionViewModel section = Section(environment);
        await section.BeginTurnOnAsync();
        await WaitUntilAsync(() => section.State.Value == State.On);
        SettingsSyncCategoryViewModel settings = section.Categories.Single(category => category.Name == Settings);
        SettingsSyncCategoryViewModel keymap = section.Categories.Single(category => category.Name == Keymap);

        await section.TurnOffAsync(keymap);
        await WaitUntilAsync(() => !keymap.IsOn.Value);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(environment.Status.EnabledDocuments, Is.EqualTo(new[] { Settings }));
            Assert.That(settings.IsOn.Value, Is.True);
            Assert.That(section.State.Value, Is.EqualTo(State.On));
            Assert.That(_server.Read(Account, Keymap), Is.Not.Null, "Turning a category off deletes nothing.");
        }

        // An edit of the category that stays on waits in the outbox: the clock does not move, so nothing pushes it.
        environment.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        Assert.That(environment.Outbox.Select(entry => entry.Key), Is.EqualTo(new[] { "Editor.SeekOnTimelineClick" }));
        int requests = _server.Requests.Count;

        bool asks = await section.BeginTurnOnAsync(keymap);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(asks, Is.True, "The cloud has the keymap, so the category asks.");
            Assert.That(keymap.IsOn.Value, Is.False);
        }

        await section.TurnOnAsync(keymap, SettingsSyncEnableChoice.UseCloud);
        await WaitUntilAsync(() => keymap.IsOn.Value);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(environment.Status.EnabledDocuments, Is.EquivalentTo(new[] { Settings, Keymap }));
            Assert.That(
                environment.Outbox.Select(entry => entry.Key),
                Is.EqualTo(new[] { "Editor.SeekOnTimelineClick" }),
                "The pending edit of the other category must stay."
            );
            Assert.That(
                _server.Requests.Skip(requests),
                Has.None.EndsWith($" {Settings}"),
                "The other category's document must not be read or written."
            );
        }
    }

    [AvaloniaTest]
    public async Task Sync_now_runs_a_cycle_and_the_status_line_follows()
    {
        SettingsSyncTestEnvironment environment = Launch("PC-1");
        SettingsSyncSectionViewModel section = Section(environment);
        await section.BeginTurnOnAsync();
        await WaitUntilAsync(() => section.State.Value == State.On);
        environment.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        _time.Advance(TimeSpan.FromMinutes(5));

        await section.SyncNowAsync();
        await WaitUntilAsync(() => section.StatusText.Value == LastSynced(_time.GetUtcNow()));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(environment.Outbox, Is.Empty);
            Assert.That(
                _server.Read(Account, Settings)!["values"]!["Editor.SeekOnTimelineClick"]!["default"]!.GetValue<bool>(),
                Is.False
            );
            Assert.That(section.IsBusy.Value, Is.False);
        }
    }

    // A cycle's error shows in the status line until a cycle succeeds; a failed action shows there until the next action.
    [AvaloniaTest]
    public async Task Offline_shows_in_the_status_line()
    {
        SettingsSyncTestEnvironment environment = Launch("PC-1");
        SettingsSyncSectionViewModel section = Section(environment);
        _server.Offline = true;

        bool asks = await section.BeginTurnOnAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(asks, Is.False);
            Assert.That(section.State.Value, Is.EqualTo(State.Off));
            Assert.That(section.StatusText.Value, Is.EqualTo(SettingsStrings.SettingsSync_Action_Offline));
            Assert.That(section.IsStatusCaution.Value, Is.True);
            Assert.That(section.IsBusy.Value, Is.False);
        }

        _server.Offline = false;
        await section.BeginTurnOnAsync();
        await WaitUntilAsync(() => section.State.Value == State.On);
        Assert.That(section.IsStatusCaution.Value, Is.False);

        _server.Offline = true;
        await section.SyncNowAsync();
        await WaitUntilAsync(() => section.IsStatusCaution.Value);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(section.State.Value, Is.EqualTo(State.On));
            Assert.That(section.StatusText.Value, Is.EqualTo(SettingsStrings.SettingsSync_Status_Offline));
        }

        _server.Offline = false;
        _time.Advance(TimeSpan.FromMinutes(1));
        await section.SyncNowAsync();
        await WaitUntilAsync(() => !section.IsStatusCaution.Value);
        Assert.That(section.StatusText.Value, Is.EqualTo(LastSynced(_time.GetUtcNow())));
    }

    [AvaloniaTest]
    public async Task A_category_too_large_to_sync_is_named_and_turned_off()
    {
        SettingsSyncTestEnvironment environment = Launch("PC-1");
        SettingsSyncSectionViewModel section = Section(environment);
        await section.BeginTurnOnAsync();
        await WaitUntilAsync(() => section.State.Value == State.On);
        _server.MaxContentBytes = 64;
        environment.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;

        await section.SyncNowAsync();
        await WaitUntilAsync(() => section.IsStatusCaution.Value);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                section.StatusText.Value,
                Is.EqualTo(string.Format(SettingsStrings.SettingsSync_Status_TooLarge, Strings.Settings))
            );
            Assert.That(section.State.Value, Is.EqualTo(State.On));
            Assert.That(
                section.Categories.Select(category => (category.Name, category.IsOn.Value)),
                Is.EqualTo(new[] { (Settings, false), (Keymap, true) })
            );
        }
    }

    // After a stop, "Turn on sync" is the same choice again, for the categories that were on.
    [AvaloniaTest]
    public async Task Deleted_cloud_data_stops_sync_which_turns_on_again_for_the_same_categories()
    {
        SettingsSyncTestEnvironment environment = Launch("PC-1");
        SettingsSyncSectionViewModel section = Section(environment);
        await section.BeginTurnOnAsync();
        await WaitUntilAsync(() => section.State.Value == State.On);
        await section.TurnOffAsync(section.Categories.Single(category => category.Name == Keymap));
        _server.DeleteAll(Account);

        await section.SyncNowAsync();
        await WaitUntilAsync(() => section.State.Value == State.Stopped);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(section.StatusText.Value, Is.EqualTo(SettingsStrings.SettingsSync_Status_CloudDataDeleted));
            Assert.That(section.IsStatusCaution.Value, Is.True);
            Assert.That(section.CanTurnOn.Value, Is.True);
            Assert.That(section.CanTurnOff.Value, Is.True);
            Assert.That(section.Environments, Is.Empty);
        }

        bool asks = await section.BeginTurnOnAsync();
        await WaitUntilAsync(() => section.State.Value == State.On);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(asks, Is.False, "The cloud is empty again.");
            Assert.That(environment.Status.EnabledDocuments, Is.EqualTo(new[] { Settings }));
            Assert.That(_server.Read(Account, Settings), Is.Not.Null);
            Assert.That(_server.Read(Account, Keymap), Is.Null, "The category that was off stays off.");
        }
    }

    // With every category turned off, a stop leaves none to turn on again, and nothing the user excluded goes up.
    [AvaloniaTest]
    public async Task A_stop_with_every_category_off_turns_on_again_without_any()
    {
        SettingsSyncTestEnvironment environment = Launch("PC-1");
        SettingsSyncSectionViewModel section = Section(environment);
        await section.BeginTurnOnAsync();
        await WaitUntilAsync(() => section.State.Value == State.On);
        foreach (SettingsSyncCategoryViewModel category in section.Categories)
            await section.TurnOffAsync(category);
        _server.DeleteAll(Account);

        await section.SyncNowAsync();
        await WaitUntilAsync(() => section.State.Value == State.Stopped);

        bool asks = await section.BeginTurnOnAsync();
        await WaitUntilAsync(() => section.State.Value == State.On);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(asks, Is.False);
            Assert.That(environment.Status.EnabledDocuments, Is.Empty);
            Assert.That(_server.Read(Account, Settings), Is.Null, "A category the user turned off is not uploaded.");
            Assert.That(_server.Read(Account, Keymap), Is.Null);
        }
    }

    [AvaloniaTest]
    public async Task Environments_list_this_one_first_and_rename_and_remove_reach_the_cloud()
    {
        SettingsSyncTestEnvironment first = Launch("PC-1");
        first.Configuration.EditorConfig.FrameCacheMaxSize.Value = 1234;
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncSectionViewModel firstSection = Section(first);
        // The first environment is away for two hours. One that keeps running syncs by itself in that time (#5189).
        first.SignOut();
        _time.Advance(TimeSpan.FromHours(2));
        SettingsSyncTestEnvironment second = Launch("MacBook", OSPlatform.OSX);
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        SettingsSyncSectionViewModel section = Section(second);

        SettingsSyncEnvironmentViewModel own = section.Environments[0];
        SettingsSyncEnvironmentViewModel other = section.Environments[1];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(section.Environments, Has.Count.EqualTo(2));
            Assert.That(
                (own.Id, own.IsThisEnvironment, own.ShowRename.Value, own.ShowRemove.Value),
                Is.EqualTo((second.Id, true, true, false))
            );
            Assert.That(
                (other.Id, other.IsThisEnvironment, other.ShowRename.Value, other.ShowRemove.Value),
                Is.EqualTo((first.Id, false, false, true))
            );
            Assert.That(own.Details.Value, Is.EqualTo($"macOS · {LastSynced(_time.GetUtcNow())}"));
            Assert.That(
                other.Details.Value,
                Is.EqualTo($"Windows · {LastSynced(_time.GetUtcNow() - TimeSpan.FromHours(2))}")
            );
        }

        // Only this environment can be renamed, and a name the service would refuse is answered in the row.
        section.BeginRename(other);
        Assert.That(other.IsRenaming.Value, Is.False);
        section.BeginRename(own);
        own.EditingName.Value = "   ";
        await section.CommitRenameAsync(own);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(own.IsRenaming.Value, Is.True);
            Assert.That(own.RenameError.Value, Is.EqualTo(SettingsStrings.SettingsSync_EnvironmentNameInvalid));
            Assert.That(second.Service.EnvironmentName, Is.EqualTo("MacBook"));
        }

        own.EditingName.Value = "  Studio  ";
        await section.CommitRenameAsync(own);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(own.IsRenaming.Value, Is.False);
            Assert.That(own.Name.Value, Is.EqualTo("Studio"));
            Assert.That(second.Service.EnvironmentName, Is.EqualTo("Studio"));
            Assert.That(CloudEnvironments()[second.Id]!["name"]!.GetValue<string>(), Is.EqualTo("Studio"));
        }

        // Only another environment can be removed, and only after the confirmation.
        section.RequestRemove(own);
        Assert.That(own.IsConfirmingRemoval.Value, Is.False);
        await section.RemoveAsync(other);
        Assert.That(CloudEnvironments().ContainsKey(first.Id), Is.True, "Removing needs the confirmation first.");
        section.RequestRemove(other);
        Assert.That(other.IsConfirmingRemoval.Value, Is.True);
        section.CancelRowAction(other);
        Assert.That(other.IsNormal.Value, Is.True);

        section.RequestRemove(other);
        await section.RemoveAsync(other);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(CloudEnvironments().ContainsKey(first.Id), Is.False);
            Assert.That(
                _server.Read(Account, Settings)!["values"]!["Editor.FrameCacheMaxSize"]!["environments"]!
                    .AsObject()
                    .ContainsKey(first.Id),
                Is.False,
                "The removed environment's own values go with it."
            );
            Assert.That(section.Environments.Select(row => row.Id), Is.EqualTo(new[] { second.Id }));
        }

        // The removed environment stops at its next sync and asks to be turned on again.
        first.SignIn();
        await firstSection.SyncNowAsync();
        await WaitUntilAsync(() => firstSection.State.Value == State.Stopped);
        Assert.That(firstSection.StatusText.Value, Is.EqualTo(SettingsStrings.SettingsSync_Status_EnvironmentRemoved));
        Assert.That(await firstSection.BeginTurnOnAsync(), Is.True, "The cloud still has data, so it asks.");
    }

    [AvaloniaTest]
    public async Task Turning_off_keeps_the_cloud_and_deleting_needs_a_confirmation()
    {
        SettingsSyncTestEnvironment environment = Launch("PC-1");
        SettingsSyncSectionViewModel section = Section(environment);
        await section.BeginTurnOnAsync();
        await WaitUntilAsync(() => section.State.Value == State.On);

        await section.DeleteCloudDataAsync();
        Assert.That(_server.Read(Account, Settings), Is.Not.Null, "Deleting needs the confirmation first.");
        section.RequestDeleteCloudData();
        Assert.That(section.IsConfirmingDelete.Value, Is.True);
        section.CancelDeleteCloudData();
        Assert.That(section.IsConfirmingDelete.Value, Is.False);

        await section.TurnOffAsync();
        await WaitUntilAsync(() => section.State.Value == State.Off);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_server.Read(Account, Settings), Is.Not.Null);
            Assert.That(section.Environments, Is.Empty);
            Assert.That(section.Categories.Select(category => category.IsOn.Value), Is.All.False);
        }

        await section.TurnOnAsync(SettingsSyncEnableChoice.UseCloud);
        await WaitUntilAsync(() => section.State.Value == State.On);
        section.RequestDeleteCloudData();
        await section.DeleteCloudDataAsync();
        await WaitUntilAsync(() => section.State.Value == State.Off);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_server.Read(Account, Settings), Is.Null);
            Assert.That(_server.Read(Account, Environments), Is.Null);
            Assert.That(section.IsConfirmingDelete.Value, Is.False);
        }
    }

    [Test]
    public void Categories_have_localized_names_and_any_other_document_shows_its_own()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(SettingsSyncSectionViewModel.CategoryName("settings"), Is.EqualTo(Strings.Settings));
            Assert.That(SettingsSyncSectionViewModel.CategoryName("keymap"), Is.EqualTo(SettingsStrings.Keymap));
            Assert.That(
                SettingsSyncSectionViewModel.CategoryName("color-palettes"),
                Is.EqualTo(SettingsStrings.ColorPalette)
            );
            Assert.That(
                SettingsSyncSectionViewModel.CategoryName("picker-pins"),
                Is.EqualTo(SettingsStrings.SettingsSync_PinnedItems)
            );
            Assert.That(SettingsSyncSectionViewModel.CategoryName("browser"), Is.EqualTo(Strings.WebBrowser));
            Assert.That(
                SettingsSyncSectionViewModel.CategoryName(SettingsSyncDockLayoutsDocument.DocumentName),
                Is.EqualTo(SettingsStrings.SettingsSync_Category_DockLayouts)
            );
            Assert.That(
                SettingsSyncSectionViewModel.CategoryName(SettingsSyncOutputPresetsDocument.DocumentName),
                Is.EqualTo(SettingsStrings.SettingsSync_Category_OutputPresets)
            );
            Assert.That(
                SettingsSyncSectionViewModel.CategoryName("extension-settings"),
                Is.EqualTo(SettingsStrings.SettingsSync_ExtensionSettings)
            );
            Assert.That(SettingsSyncSectionViewModel.CategoryName("something-new"), Is.EqualTo("something-new"));
        }
    }

    // The two categories of #5190. "Browser" is the browser tab's own name.
    [TestCase("", "Pinned items", "Browser")]
    [TestCase("ja", "ピン留めした項目", "ブラウザ")]
    [TestCase("es", "Elementos fijados", "Navegador")]
    [TestCase("ko-KR", "고정한 항목", "브라우저")]
    [TestCase("zh-CN", "已固定的项目", "浏览器")]
    public void The_pinned_items_and_the_browser_are_named_in_every_language(
        string culture,
        string pinnedItems,
        string browser
    )
    {
        CultureInfo previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(SettingsSyncSectionViewModel.CategoryName("picker-pins"), Is.EqualTo(pinnedItems));
                Assert.That(SettingsSyncSectionViewModel.CategoryName("browser"), Is.EqualTo(browser));
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Test]
    public void The_status_line_says_why_sync_is_not_running()
    {
        var synced = new DateTimeOffset(2026, 12, 1, 3, 4, 0, TimeSpan.Zero);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Describe(new(SettingsSyncStatusKind.Idle, synced)), Is.EqualTo((LastSynced(synced), false)));
            Assert.That(
                Describe(new(SettingsSyncStatusKind.Idle)),
                Is.EqualTo((SettingsStrings.SettingsSync_NeverSynced, false))
            );
            Assert.That(
                Describe(new(SettingsSyncStatusKind.Syncing, synced)),
                Is.EqualTo((SettingsStrings.SettingsSync_Status_Syncing, false))
            );
            Assert.That(
                Describe(new(SettingsSyncStatusKind.Error, synced, SettingsSyncErrorKind.Offline)),
                Is.EqualTo((SettingsStrings.SettingsSync_Status_Offline, true))
            );
            Assert.That(
                Describe(new(SettingsSyncStatusKind.Error, synced, SettingsSyncErrorKind.TooLarge, "color-palettes")),
                Is.EqualTo(
                    (string.Format(SettingsStrings.SettingsSync_Status_TooLarge, SettingsStrings.ColorPalette), true)
                )
            );
            Assert.That(
                Describe(
                    new(
                        SettingsSyncStatusKind.Error,
                        synced,
                        SettingsSyncErrorKind.DocumentLimitReached,
                        "color-palettes"
                    )
                ),
                Is.EqualTo(
                    (
                        string.Format(SettingsStrings.SettingsSync_Status_DocumentLimit, SettingsStrings.ColorPalette),
                        true
                    )
                )
            );
            Assert.That(
                Describe(
                    new(SettingsSyncStatusKind.Error, synced, SettingsSyncErrorKind.UnsupportedSchema, "settings")
                ),
                Is.EqualTo((SettingsStrings.SettingsSync_Status_UnsupportedSchema, true))
            );
            Assert.That(
                Describe(new(SettingsSyncStatusKind.Error, synced, SettingsSyncErrorKind.Conflict, "settings")),
                Is.EqualTo((SettingsStrings.SettingsSync_Status_Failed, true))
            );
            Assert.That(
                Describe(new(SettingsSyncStatusKind.Error, synced, SettingsSyncErrorKind.ServerError)),
                Is.EqualTo((SettingsStrings.SettingsSync_Status_Failed, true))
            );
            Assert.That(
                Describe(
                    new(SettingsSyncStatusKind.Stopped, synced, StopReason: SettingsSyncStopReason.CloudDataDeleted)
                ),
                Is.EqualTo((SettingsStrings.SettingsSync_Status_CloudDataDeleted, true))
            );
            Assert.That(
                Describe(
                    new(SettingsSyncStatusKind.Stopped, synced, StopReason: SettingsSyncStopReason.EnvironmentRemoved)
                ),
                Is.EqualTo((SettingsStrings.SettingsSync_Status_EnvironmentRemoved, true))
            );
        }

        static (string, bool) Describe(SettingsSyncStatus status) => SettingsSyncSectionViewModel.Describe(status);
    }

    [AvaloniaTest]
    public async Task Page_signed_out_says_nothing_about_settings_sync()
    {
        SettingsSyncTestEnvironment environment = Launch("PC-1");
        environment.SignOut();
        await using PageHost host = await ShowPageAsync(environment, signedIn: false, height: 560);

        // The screen itself is there: an empty page would have none of the texts either.
        Assert.That(host.Page.GetVisualDescendants().OfType<SignInScreen>().Single().IsEffectivelyVisible, Is.True);
        Assert.That(host.Page.GetVisualDescendants().OfType<SettingsSyncSection>(), Is.Empty);
        Assert.That(SyncTexts(), Is.Empty);
        await CaptureAsync(host, "signed-out");

        // Sync that is on waits for the account, and the sign-in screen stays as it is.
        environment.SignIn();
        await environment.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        environment.SignOut();
        await WaitUntilAsync(() => host.Sync.State.Value == State.SignedOut);
        HeadlessTestHelpers.Render(3);
        Assert.That(SyncTexts(), Is.Empty);
        await CaptureAsync(host, "signed-out-sync-paused");

        // The texts on screen that the section could show while signed out.
        string?[] SyncTexts() =>
            [
                .. host
                    .Page.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Where(text => text.IsEffectivelyVisible)
                    .Select(text => text.Text)
                    .Where(text =>
                        text == SettingsStrings.SettingsSync_SignInRequired
                        || text == SettingsStrings.SettingsSync_Status_SignedOut
                    ),
            ];
    }

    [AvaloniaTest]
    public async Task Page_without_the_service_says_that_sync_is_unavailable()
    {
        await using PageHost host = await ShowPageAsync(null, height: 560);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(host.StatusLine.Text, Is.EqualTo(SettingsStrings.SettingsSync_Unavailable));
            Assert.That(host.Named("TurnOnButton").IsEffectivelyVisible, Is.False);
            Assert.That(host.Named("SyncNowButton").IsEffectivelyVisible, Is.False);
            Assert.That(host.Named("MoreButton").IsEffectivelyVisible, Is.False);
            Assert.That(host.Item.IsExpanded, Is.False);
        }

        await CaptureAsync(host, "unavailable");
    }

    // One click: the cloud is empty, so there is nothing to choose.
    [AvaloniaTest]
    public async Task Page_off_with_an_empty_cloud_turns_on_with_one_click()
    {
        SettingsSyncTestEnvironment environment = Launch("PC-1");
        await using PageHost host = await ShowPageAsync(environment, height: 620);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(host.StatusLine.Text, Is.EqualTo(SettingsStrings.SettingsSync_Description));
            Assert.That(host.Named("TurnOnButton").IsEffectivelyVisible, Is.True);
            // The menu holds the file export and import, which need no sync.
            Assert.That(host.Named("MoreButton").IsEffectivelyVisible, Is.True);
            Assert.That(host.Item.IsExpanded, Is.False);
        }

        await CaptureAsync(host, "off-empty-cloud");

        Click(host, host.Named("TurnOnButton"));
        await WaitUntilAsync(() => host.Sync.State.Value == State.On);
        HeadlessTestHelpers.Render(3);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Menus(host), Is.Empty);
            Assert.That(_server.Read(Account, Settings), Is.Not.Null);
            Assert.That(host.Item.IsExpanded, Is.True);
            Assert.That(host.Named("SyncNowButton").IsEffectivelyVisible, Is.True);
            Assert.That(host.Named("TurnOnButton").IsEffectivelyVisible, Is.False);
        }
    }

    // Two clicks and no dialog: the button opens the menu, and the choice turns sync on.
    [AvaloniaTest]
    public async Task Page_off_with_cloud_data_chooses_in_a_menu_at_the_button()
    {
        SettingsSyncTestEnvironment first = Launch("PC-1");
        first.Configuration.EditorConfig.TimelineLayerSize.Value = TimelineLayerSize.Large;
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncTestEnvironment second = Launch("PC-2");
        await using PageHost host = await ShowPageAsync(second, height: 620);

        Click(host, host.Named("TurnOnButton"));
        await WaitUntilAsync(() => Menus(host).Length == 1);
        HeadlessTestHelpers.Render(3);

        FAMenuFlyoutItem[] items = MenuItems(host);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                items.Select(item => item.Text),
                Is.EqualTo(
                    new[]
                    {
                        SettingsStrings.SettingsSync_UseCloud,
                        SettingsStrings.SettingsSync_ReplaceCloud,
                        SettingsStrings.SettingsSync_ChoiceNote,
                    }
                )
            );
            Assert.That(items.Select(item => item.IsEnabled), Is.EqualTo(new[] { true, true, false }));
            Assert.That(host.Sync.State.Value, Is.EqualTo(State.Off));
        }

        await CaptureAsync(host, "off-cloud-data-menu");

        Click(host, items[0]);
        await WaitUntilAsync(() => host.Sync.State.Value == State.On);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(second.Configuration.EditorConfig.TimelineLayerSize.Value, Is.EqualTo(TimelineLayerSize.Large));
            Assert.That(host.Sync.Environments, Has.Count.EqualTo(2));
        }
    }

    [AvaloniaTest]
    public async Task Page_on_shows_the_categories_and_a_dismissed_choice_leaves_the_box_unchecked()
    {
        SettingsSyncTestEnvironment first = Launch("PC-1");
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        // The first environment is away for three hours. One that keeps running syncs by itself in that time (#5189).
        first.SignOut();
        _time.Advance(TimeSpan.FromHours(3));
        SettingsSyncTestEnvironment second = Launch("MacBook", OSPlatform.OSX);
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        await using PageHost host = await ShowPageAsync(second);

        CheckBox[] boxes = host.Section.GetVisualDescendants().OfType<CheckBox>().ToArray();
        CheckBox keymap = boxes[1];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(host.StatusLine.Text, Is.EqualTo(LastSynced(_time.GetUtcNow())));
            AssertStatusColor(host, "TextFillColorSecondaryBrush");
            Assert.That(host.Item.IsExpanded, Is.True);
            Assert.That(
                boxes.Select(box => (box.Content, box.IsChecked)),
                Is.EqualTo(new (object?, bool?)[] { (Strings.Settings, true), (SettingsStrings.Keymap, true) })
            );
            Assert.That(host.Sync.Environments.Select(row => row.Name.Value), Is.EqualTo(new[] { "MacBook", "PC-1" }));
        }

        await CaptureAsync(host, "on-idle-two-environments");

        // Off is one click.
        Click(host, keymap);
        await WaitUntilAsync(() => keymap.IsChecked == false);
        Assert.That(second.Status.EnabledDocuments, Is.EqualTo(new[] { Settings }));

        // On asks, because the cloud has the keymap. Until the choice the box stays unchecked, also when the menu is
        // dismissed.
        Click(host, keymap, offset: 3);
        await WaitUntilAsync(() => Menus(host).Length == 1);
        HeadlessTestHelpers.Render(3);
        Assert.That(keymap.IsChecked, Is.False);
        await CaptureAsync(host, "on-category-menu");

        host.Window.MouseDown(new Point(6, 6), MouseButton.Left);
        host.Window.MouseUp(new Point(6, 6), MouseButton.Left);
        await WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return Menus(host).Length == 0;
        });
        using (Assert.EnterMultipleScope())
        {
            Assert.That(keymap.IsChecked, Is.False);
            Assert.That(second.Status.EnabledDocuments, Is.EqualTo(new[] { Settings }));
        }

        Click(host, keymap, offset: -3);
        await WaitUntilAsync(() => Menus(host).Length == 1);
        HeadlessTestHelpers.Render(3);
        Click(host, MenuItems(host)[1]);
        await WaitUntilAsync(() => keymap.IsChecked == true);
        Assert.That(second.Status.EnabledDocuments, Is.EquivalentTo(new[] { Settings, Keymap }));
    }

    // The documents the app registers beside the engine's two, with the pinned items and the browser (#5190) last.
    [AvaloniaTest]
    public async Task Page_on_lists_the_pinned_items_and_the_browser_among_the_categories()
    {
        SettingsSyncTestEnvironment environment = LaunchWithTheAppsDocuments("PC-1");
        await environment.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        await using PageHost host = await ShowPageAsync(environment);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                host.Section.GetVisualDescendants().OfType<CheckBox>().Select(box => (box.Content, box.IsChecked)),
                Is.EqualTo(
                    new (object?, bool?)[]
                    {
                        (Strings.Settings, true),
                        (SettingsStrings.Keymap, true),
                        (SettingsStrings.ColorPalette, true),
                        (SettingsStrings.SettingsSync_PinnedItems, true),
                        (Strings.WebBrowser, true),
                    }
                )
            );
            Assert.That(_server.Read(Account, PickerPins), Is.Not.Null);
            Assert.That(_server.Read(Account, Browser), Is.Not.Null);
        }

        await CaptureAsync(host, "on-pinned-items-and-browser");
    }

    // A home where sync was on before a build added a document has no state for it, as here, where only the older
    // documents were turned on. The category then shows as off, and one click turns it on: the cloud has none of it.
    [AvaloniaTest]
    public async Task Page_shows_a_category_this_home_never_turned_on_as_off_and_one_click_turns_it_on()
    {
        SettingsSyncTestEnvironment environment = LaunchWithTheAppsDocuments("PC-1");
        string[] older = [Settings, Keymap, SettingsSyncColorPalettesDocument.DocumentName];
        await environment.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud, older);
        Assert.That(
            environment.Store.Locked(environment.Store.ReadState).Documents.Keys,
            Has.None.EqualTo(PickerPins).And.None.EqualTo(Browser)
        );
        await using PageHost host = await ShowPageAsync(environment);

        CheckBox[] boxes = host.Section.GetVisualDescendants().OfType<CheckBox>().ToArray();
        CheckBox pinnedItems = boxes[3];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(boxes.Select(box => box.IsChecked), Is.EqualTo(new bool?[] { true, true, true, false, false }));
            Assert.That(
                (pinnedItems.Content, boxes[4].Content),
                Is.EqualTo(((object?)SettingsStrings.SettingsSync_PinnedItems, (object?)Strings.WebBrowser))
            );
            Assert.That(host.Sync.State.Value, Is.EqualTo(State.On));
            Assert.That(_server.Read(Account, PickerPins), Is.Null);
        }

        await CaptureAsync(host, "on-new-categories-off");

        Click(host, pinnedItems);
        await WaitUntilAsync(() => pinnedItems.IsChecked == true);
        HeadlessTestHelpers.Render(3);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Menus(host), Is.Empty);
            Assert.That(environment.Status.EnabledDocuments, Is.EqualTo(older.Append(PickerPins)));
            Assert.That(_server.Read(Account, PickerPins), Is.Not.Null);
            Assert.That(_server.Read(Account, Browser), Is.Null);
            Assert.That(boxes[4].IsChecked, Is.False);
        }

        await CaptureAsync(host, "on-pinned-items-turned-on");
    }

    // The dock layouts and the output presets (#5191) are categories like the others. On a home that turned sync on
    // before they existed they have no state, so they show as off, and one click turns one on: the cloud has nothing
    // of it to choose against.
    [AvaloniaTest]
    public async Task Page_shows_the_dock_layouts_and_the_output_presets_as_categories()
    {
        SettingsSyncTestEnvironment environment = Launch(
            "PC-1",
            additionalDocuments:
            [
                new SettingsSyncDockLayoutsDocument(DockLayoutPresetTests.NewService()),
                new SettingsSyncOutputPresetsDocument(SettingsSyncOutputPresetsTests.NewFileStore()),
            ]
        );
        await environment.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud, [Settings, Keymap]);
        await using PageHost host = await ShowPageAsync(environment);

        CheckBox[] boxes = host.Section.GetVisualDescendants().OfType<CheckBox>().ToArray();
        Assert.That(
            boxes.Select(box => (box.Content, box.IsChecked)),
            Is.EqualTo(
                new (object?, bool?)[]
                {
                    (Strings.Settings, true),
                    (SettingsStrings.Keymap, true),
                    (SettingsStrings.SettingsSync_Category_DockLayouts, false),
                    (SettingsStrings.SettingsSync_Category_OutputPresets, false),
                }
            )
        );
        await CaptureAsync(host, "on-layout-and-preset-categories-off");

        Click(host, boxes[2]);
        await WaitUntilAsync(() => boxes[2].IsChecked == true);
        Click(host, boxes[3]);
        await WaitUntilAsync(() => boxes[3].IsChecked == true);
        HeadlessTestHelpers.Render(3);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                environment.Status.EnabledDocuments,
                Is.EqualTo(
                    new[]
                    {
                        Settings,
                        Keymap,
                        SettingsSyncDockLayoutsDocument.DocumentName,
                        SettingsSyncOutputPresetsDocument.DocumentName,
                    }
                )
            );
            Assert.That(_server.Read(Account, SettingsSyncDockLayoutsDocument.DocumentName), Is.Not.Null);
            Assert.That(_server.Read(Account, SettingsSyncOutputPresetsDocument.DocumentName), Is.Not.Null);
        }

        await CaptureAsync(host, "on-dock-layouts-and-output-presets");
    }

    [AvaloniaTest]
    public async Task Page_renames_this_environment_inline_and_removes_another_after_a_confirmation()
    {
        SettingsSyncTestEnvironment first = Launch("PC-1");
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncTestEnvironment second = Launch("MacBook", OSPlatform.OSX);
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        await using PageHost host = await ShowPageAsync(second);

        // Rename: one click, type, Enter.
        Click(host, host.RowButton("RenameEnvironmentButton"));
        TextBox box = host.Section.GetVisualDescendants().OfType<TextBox>().Single(text => text.IsEffectivelyVisible);
        await WaitUntilAsync(() => box.IsFocused);
        Assert.That(box.Text, Is.EqualTo("MacBook"));
        box.Text = "Studio";
        HeadlessTestHelpers.Render(3);
        await CaptureAsync(host, "on-rename");
        host.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        host.Window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        await WaitUntilAsync(() => CloudEnvironments()[second.Id]!["name"]!.GetValue<string>() == "Studio");
        HeadlessTestHelpers.Render(3);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(second.Service.EnvironmentName, Is.EqualTo("Studio"));
            Assert.That(
                host.Section.GetVisualDescendants().OfType<TextBox>().Where(text => text.IsEffectivelyVisible),
                Is.Empty
            );
        }

        // The row is laid out for the new name, as a page opened now lays it out: the mark follows the name, and does
        // not stay where the previous name ended.
        await using (PageHost opened = await ShowPageAsync(second))
        {
            Assert.That(MarkLeft(host), Is.EqualTo(MarkLeft(opened)).Within(0.5));
        }

        // Remove: two clicks, the second on the confirmation in the row.
        Click(host, host.RowButton("RemoveEnvironmentButton"));
        HeadlessTestHelpers.Render(3);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(host.Sync.Environments[1].IsConfirmingRemoval.Value, Is.True);
            Assert.That(
                host.Section.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Where(text => text.IsEffectivelyVisible)
                    .Select(text => text.Text),
                Does.Contain(SettingsStrings.SettingsSync_RemoveEnvironment_Confirm)
            );
            Assert.That(CloudEnvironments().ContainsKey(first.Id), Is.True);
        }

        await CaptureAsync(host, "on-remove-confirmation");
        Click(host, host.RowButton("ConfirmRemoveEnvironmentButton"));
        await WaitUntilAsync(() => host.Sync.Environments.Count == 1);
        Assert.That(CloudEnvironments().ContainsKey(first.Id), Is.False);
    }

    // Three clicks: the menu, the item and the confirmation in the section.
    [AvaloniaTest]
    public async Task Page_deletes_the_cloud_data_after_an_inline_confirmation()
    {
        SettingsSyncTestEnvironment environment = Launch("PC-1");
        await environment.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        await using PageHost host = await ShowPageAsync(environment);

        Click(host, host.Named("MoreButton"));
        await WaitUntilAsync(() => Menus(host).Length == 1);
        HeadlessTestHelpers.Render(3);
        FAMenuFlyoutItem[] items = MenuItems(host);
        Assert.That(
            items.Select(item => item.Text).Take(2),
            Is.EqualTo(new[] { SettingsStrings.SettingsSync_TurnOff, SettingsStrings.SettingsSync_DeleteCloudData })
        );
        await CaptureAsync(host, "on-more-menu");

        Click(host, items[1]);
        await WaitUntilAsync(() => host.Sync.IsConfirmingDelete.Value);
        HeadlessTestHelpers.Render(3);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(host.Named("ConfirmDeleteButton").IsEffectivelyVisible, Is.True);
            Assert.That(_server.Read(Account, Settings), Is.Not.Null);
        }

        await CaptureAsync(host, "on-delete-confirmation");

        Click(host, host.Named("ConfirmDeleteButton"));
        await WaitUntilAsync(() => host.Sync.State.Value == State.Off);
        Assert.That(_server.Read(Account, Settings), Is.Null);
    }

    [AvaloniaTest]
    public async Task Page_turns_sync_off_from_the_menu_and_keeps_the_cloud()
    {
        SettingsSyncTestEnvironment environment = Launch("PC-1");
        await environment.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        await using PageHost host = await ShowPageAsync(environment);

        Click(host, host.Named("MoreButton"));
        await WaitUntilAsync(() => Menus(host).Length == 1);
        HeadlessTestHelpers.Render(3);
        Click(host, MenuItems(host)[0]);
        await WaitUntilAsync(() => host.Sync.State.Value == State.Off);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_server.Read(Account, Settings), Is.Not.Null);
            Assert.That(host.Item.IsExpanded, Is.False);
        }
    }

    [AvaloniaTest]
    public async Task Page_shows_errors_in_the_status_line()
    {
        SettingsSyncTestEnvironment environment = Launch("PC-1");
        await environment.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        await using PageHost host = await ShowPageAsync(environment);

        _server.Offline = true;
        Click(host, host.Named("SyncNowButton"));
        await WaitUntilAsync(() => host.StatusLine.Text == SettingsStrings.SettingsSync_Status_Offline);
        AssertStatusColor(host, "SystemFillColorCautionBrush");
        await CaptureAsync(host, "on-error-offline");

        _server.Offline = false;
        _server.MaxContentBytes = 64;
        environment.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        Click(host, host.Named("SyncNowButton"), offset: 3);
        string tooLarge = string.Format(SettingsStrings.SettingsSync_Status_TooLarge, Strings.Settings);
        await WaitUntilAsync(() => host.StatusLine.Text == tooLarge);
        HeadlessTestHelpers.Render(3);
        Assert.That(
            host.Section.GetVisualDescendants().OfType<CheckBox>().Select(box => box.IsChecked),
            Is.EqualTo(new bool?[] { false, true })
        );
        await CaptureAsync(host, "on-error-too-large");
    }

    // A real request takes time and is answered on another thread. Until then the section says that it is syncing and
    // its controls wait, and a press on a waiting button must not fall through to the header, which folds the details.
    [AvaloniaTest]
    public async Task Page_waits_while_a_sync_is_running()
    {
        SettingsSyncTestEnvironment environment = Launch("PC-1");
        await environment.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        await using PageHost host = await ShowPageAsync(environment);
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        environment.BeforeRequest = () =>
        {
            arrived.TrySetResult();
            return release.Task;
        };
        // Less than the ten minutes after which a cycle starts by itself (#5189): the held request is "Sync now"'s.
        _time.Advance(TimeSpan.FromMinutes(5));
        Button syncNow = host.Named("SyncNowButton");
        Point onButton = HeadlessTestHelpers.Center(syncNow, host.Window);

        Click(host, syncNow);
        await WaitUntilAsync(() =>
            arrived.Task.IsCompleted && host.StatusLine.Text == SettingsStrings.SettingsSync_Status_Syncing
        );
        HeadlessTestHelpers.Render(3);
        host.Window.MouseDown(onButton, MouseButton.Left);
        host.Window.MouseUp(onButton, MouseButton.Left);
        HeadlessTestHelpers.Render(3);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(host.Sync.IsBusy.Value, Is.True);
            Assert.That(syncNow.IsEffectivelyEnabled, Is.False);
            Assert.That(
                host.Section.GetVisualDescendants().OfType<CheckBox>().Select(box => box.IsEffectivelyEnabled),
                Is.All.False
            );
            Assert.That(host.Item.IsExpanded, Is.True, "A press on a waiting button folded the details.");
        }

        await CaptureAsync(host, "on-syncing");

        _ = Task.Run(release.SetResult);
        await WaitUntilAsync(() => !host.Sync.IsBusy.Value && host.StatusLine.Text == LastSynced(_time.GetUtcNow()));
        Assert.That(syncNow.IsEffectivelyEnabled, Is.True);
    }

    [AvaloniaTest]
    public async Task Page_stopped_asks_to_turn_sync_on_again()
    {
        SettingsSyncTestEnvironment environment = Launch("PC-1");
        await environment.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        await using PageHost host = await ShowPageAsync(environment);
        _server.DeleteAll(Account);

        Click(host, host.Named("SyncNowButton"));
        await WaitUntilAsync(() => host.Sync.State.Value == State.Stopped);
        // The folded details fade out before they hide.
        await WaitUntilAsync(() =>
            !host.Section.GetVisualDescendants().OfType<CheckBox>().Any(box => box.IsEffectivelyVisible)
        );
        HeadlessTestHelpers.Render(3);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(host.StatusLine.Text, Is.EqualTo(SettingsStrings.SettingsSync_Status_CloudDataDeleted));
            AssertStatusColor(host, "SystemFillColorCautionBrush");
            Assert.That(host.Named("TurnOnButton").IsEffectivelyVisible, Is.True);
            Assert.That(host.Named("SyncNowButton").IsEffectivelyVisible, Is.False);
            Assert.That(host.Named("MoreButton").IsEffectivelyVisible, Is.True);
            Assert.That(
                host.Section.GetVisualDescendants().OfType<CheckBox>().Where(box => box.IsEffectivelyVisible),
                Is.Empty
            );
        }

        await CaptureAsync(host, "stopped");

        Click(host, host.Named("TurnOnButton"));
        await WaitUntilAsync(() => host.Sync.State.Value == State.On);
        Assert.That(_server.Read(Account, Settings), Is.Not.Null);
    }

    // The category of #5193, under the name the template menus have.
    [TestCase("", "Templates")]
    [TestCase("ja", "テンプレート")]
    [TestCase("es", "Plantillas")]
    [TestCase("ko-KR", "템플릿")]
    [TestCase("zh-CN", "模板")]
    public void The_templates_are_named_in_every_language(string culture, string templates)
    {
        CultureInfo previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            Assert.That(SettingsSyncSectionViewModel.CategoryName("templates"), Is.EqualTo(templates));
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    // Templates the server does not take stay in this environment while sync itself works (#5193). The status line
    // then counts them under the time of the last sync, as a caution.
    [TestCase(
        "",
        "Templates too large to sync, kept only in this environment: 2",
        "Templates the cloud has no room for, kept only in this environment: 3"
    )]
    [TestCase(
        "ja",
        "大きすぎて同期できず、この環境だけにあるテンプレート: 2 件",
        "クラウドに空きがなく、この環境だけにあるテンプレート: 3 件"
    )]
    [TestCase(
        "es",
        "Plantillas demasiado grandes para sincronizarse, solo en este entorno: 2",
        "Plantillas sin sitio en la nube, solo en este entorno: 3"
    )]
    [TestCase(
        "ko-KR",
        "너무 커서 동기화되지 않고 이 환경에만 있는 템플릿: 2개",
        "클라우드에 자리가 없어 이 환경에만 있는 템플릿: 3개"
    )]
    [TestCase("zh-CN", "因过大无法同步、仅保留在此环境中的模板：2 个", "因云端没有空间、仅保留在此环境中的模板：3 个")]
    public void The_status_line_counts_the_templates_that_stayed_here_in_every_language(
        string culture,
        string tooLarge,
        string overLimit
    )
    {
        var synced = new DateTimeOffset(2026, 12, 1, 3, 4, 0, TimeSpan.Zero);
        CultureInfo previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    Describe(new SettingsSyncPartsLeftLocal("templates", 2, 3)),
                    Is.EqualTo((string.Join(Environment.NewLine, LastSynced(synced), tooLarge, overLimit), true))
                );
                Assert.That(
                    Describe(new SettingsSyncPartsLeftLocal("templates", 2, 0)),
                    Is.EqualTo((string.Join(Environment.NewLine, LastSynced(synced), tooLarge), true))
                );
                Assert.That(
                    Describe(new SettingsSyncPartsLeftLocal("templates", 0, 3)),
                    Is.EqualTo((string.Join(Environment.NewLine, LastSynced(synced), overLimit), true))
                );
                Assert.That(Describe(null), Is.EqualTo((LastSynced(synced), false)));
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }

        (string, bool) Describe(SettingsSyncPartsLeftLocal? left) =>
            SettingsSyncSectionViewModel.Describe(
                new SettingsSyncStatus(SettingsSyncStatusKind.Idle, synced) { PartsLeftLocal = left }
            );
    }

    // The templates (#5193) on a home where sync was already on: the category is listed last and off. One click turns it
    // on, since the cloud has none of it, and the template files go up. One that is too large for the server stays in
    // this environment, and the status line says so while the category stays on.
    [AvaloniaTest]
    public async Task Page_lists_the_templates_off_on_a_home_that_already_syncs_and_counts_what_stays_here()
    {
        string files = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"settings-sync-templates-{Guid.NewGuid():N}");
        string objects = Path.Combine(files, "templates");
        Directory.CreateDirectory(objects);
        File.WriteAllText(Path.Combine(objects, "Title.json"), ObjectTemplate("a"));
        File.WriteAllText(Path.Combine(objects, "Huge.json"), ObjectTemplate(new string('n', 300 * 1024)));
        var environment = new SettingsSyncTestEnvironment(
            _server,
            _time,
            "PC-1",
            additionalDocuments:
            [
                new SettingsSyncTemplatesDocument(objects, Path.Combine(files, "nodeTemplates"), watch: false),
            ]
        );
        _disposables.Add(environment);
        await environment.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud, [Settings, Keymap]);
        await using PageHost host = await ShowPageAsync(environment);

        CheckBox[] boxes = host.Section.GetVisualDescendants().OfType<CheckBox>().ToArray();
        CheckBox templates = boxes[^1];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                boxes.Select(box => (box.Content, box.IsChecked)),
                Is.EqualTo(
                    new (object?, bool?)[]
                    {
                        (Strings.Settings, true),
                        (SettingsStrings.Keymap, true),
                        (Strings.Templates, false),
                    }
                )
            );
            Assert.That(host.StatusLine.Text, Is.EqualTo(LastSynced(_time.GetUtcNow())));
            Assert.That(_server.Read(Account, SettingsSyncTemplatesDocument.DocumentName), Is.Null);
        }

        await CaptureAsync(host, "on-templates-off");

        Click(host, templates);
        string status = string.Join(
            Environment.NewLine,
            LastSynced(_time.GetUtcNow()),
            string.Format(SettingsStrings.SettingsSync_Status_PartsTooLarge, Strings.Templates, 1)
        );
        await WaitUntilAsync(() => templates.IsChecked == true && host.StatusLine.Text == status);
        HeadlessTestHelpers.Render(3);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Menus(host), Is.Empty);
            Assert.That(
                environment.Status.EnabledDocuments,
                Is.EqualTo(new[] { Settings, Keymap, SettingsSyncTemplatesDocument.DocumentName })
            );
            Assert.That(
                _server.Read(Account, SettingsSyncTemplatesDocument.DocumentName)![
                    SettingsSyncTemplatesDocument.EntriesProperty
                ]!
                    .AsObject()
                    .Select(entry => entry.Value!["name"]!.GetValue<string>()),
                Is.EqualTo(new[] { "Title" })
            );
            AssertStatusColor(host, "SystemFillColorCautionBrush");
        }

        await CaptureAsync(host, "on-templates-left-here");

        static string ObjectTemplate(string note) => $$"""
            {
              "Id": "{{Guid.NewGuid()}}",
              "BaseType": "[Beutl.Engine]Beutl.Graphics.Effects:FilterEffect",
              "ActualType": "[Beutl.Engine]Beutl.Graphics.Effects:Blur",
              "Json": { "Sigma": 1.0, "Note": "{{note}}" },
              "CategoryFormat": "Effect"
            }
            """;
    }

    private SettingsSyncTestEnvironment Launch(
        string machineName,
        OSPlatform? platform = null,
        IReadOnlyList<SettingsSyncDocument>? additionalDocuments = null
    )
    {
        var environment = new SettingsSyncTestEnvironment(_server, _time, machineName, platform, additionalDocuments);
        _disposables.Add(environment);
        return environment;
    }

    // An environment with the documents MainViewModel registers, each on files of its own.
    private SettingsSyncTestEnvironment LaunchWithTheAppsDocuments(string machineName)
    {
        string files = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"settings-sync-documents-{Guid.NewGuid():N}");
        var preferences = new DefaultPreferences(Path.Combine(files, "preferences.json"));
        var environment = new SettingsSyncTestEnvironment(
            _server,
            _time,
            machineName,
            additionalDocuments:
            [
                new SettingsSyncColorPalettesDocument(new ColorPaletteService(preferences)),
                new SettingsSyncPickerPinsDocument(preferences),
                new SettingsSyncBrowserDocument(new BrowserProfile(Path.Combine(files, "browser", "profile.json"))),
            ]
        );
        _disposables.Add(environment);
        return environment;
    }

    private SettingsSyncSectionViewModel Section(SettingsSyncTestEnvironment environment)
    {
        SettingsSyncSectionViewModel section = environment.CreateSection();
        _disposables.Add(section);
        return section;
    }

    private JsonObject CloudEnvironments() => _server.Read(Account, Environments)!["environments"]!.AsObject();

    private static string LastSynced(DateTimeOffset time) =>
        string.Format(SettingsStrings.SettingsSync_LastSynced, SettingsSyncSectionViewModel.FormatTime(time));

    private static Task WaitUntilAsync(Func<bool> condition) =>
        HeadlessTestHelpers.WaitUntilAsync(condition, TimeSpan.FromSeconds(10));

    private static FAMenuFlyoutPresenter[] Menus(PageHost host) =>
        [.. host.Window.GetVisualDescendants().OfType<FAMenuFlyoutPresenter>()];

    private static FAMenuFlyoutItem[] MenuItems(PageHost host) =>
        [.. Menus(host).Single().GetVisualDescendants().OfType<FAMenuFlyoutItem>().Where(item => item.IsVisible)];

    // A real click, once the window answers hit tests there. Repeated clicks on one control move a little: two presses
    // at one point in quick succession count as a double click.
    private static void Click(PageHost host, Control control, double offset = 0)
    {
        Point local = new(control.Bounds.Width / 2 + offset, control.Bounds.Height / 2);
        Point point = control.TranslatePoint(local, host.Window)!.Value;
        TimelineTestHost.WaitForHitTest(host.Window, control, point);
        HeadlessTestHelpers.Click(control, local);
    }

    // Where the "This environment" mark of the first row starts, in the window.
    private static double MarkLeft(PageHost host) =>
        host
            .Section.GetVisualDescendants()
            .OfType<TextBlock>()
            .Single(text => text.IsEffectivelyVisible && text.Text == SettingsStrings.SettingsSync_ThisEnvironment)
            .TranslatePoint(default, host.Window)!
            .Value.X;

    // The status line is small and gray, or in the caution color. It is a TextBlock subclass, which a selector on
    // TextBlock alone does not reach.
    private static void AssertStatusColor(PageHost host, string resource)
    {
        Assert.That(
            host.Window.TryFindResource(resource, host.Window.ActualThemeVariant, out object? brush),
            Is.True,
            resource
        );
        Assert.That(
            (host.StatusLine.Foreground as ISolidColorBrush)?.Color,
            Is.EqualTo(((ISolidColorBrush)brush!).Color),
            resource
        );
        Assert.That(host.StatusLine.FontSize, Is.EqualTo(12));
    }

    // Fades follow real time, so a capture waits for them.
    private static async Task CaptureAsync(PageHost host, string name)
    {
        if (!HeadlessCapture.IsRequested)
            return;

        await Task.Delay(400);
        HeadlessTestHelpers.Render(3);
        HeadlessCapture.SaveIfRequested(host.Window, "settings-sync", name);
    }

    // The Account settings page over stubbed API clients, signed in unless told otherwise, with the environment's service.
    private static async Task<PageHost> ShowPageAsync(
        SettingsSyncTestEnvironment? environment,
        bool signedIn = true,
        int height = 900
    )
    {
        var api = new AccountTestSupport.ApiScope(signedIn);
        var viewModel = new AccountSettingsPageViewModel(TestShell.Notifications, api.Clients, environment?.Service);
        var page = new AccountSettingsPage { DataContext = viewModel };
        var window = new Window
        {
            Width = 820,
            Height = height,
            Content = page,
            RequestedThemeVariant = ThemeVariant.Light,
        };
        var host = new PageHost(api, viewModel, page, window);
        window.Show();
        HeadlessTestHelpers.Render(3);
        return host;
    }

    private sealed class PageHost(
        AccountTestSupport.ApiScope api,
        AccountSettingsPageViewModel viewModel,
        AccountSettingsPage page,
        Window window
    ) : IAsyncDisposable
    {
        public AccountSettingsPage Page { get; } = page;

        public Window Window { get; } = window;

        public SettingsSyncSectionViewModel Sync => viewModel.SettingsSync;

        public SettingsSyncSection Section => Page.GetVisualDescendants().OfType<SettingsSyncSection>().Single();

        // The section's own item, which holds the status line and the buttons and unfolds the details.
        public OptionsDisplayItem Item => Section.FindControl<OptionsDisplayItem>("Item")!;

        public TextBlock StatusLine => Section.FindControl<TextBlock>("StatusLine")!;

        public Button Named(string name) => Section.FindControl<Button>(name)!;

        // A button of an environment's row, which is in a template: the one showing.
        public Button RowButton(string name) =>
            Section
                .GetVisualDescendants()
                .OfType<Button>()
                .Single(button => button.Name == name && button.IsEffectivelyVisible);

        public async ValueTask DisposeAsync()
        {
            Window.Close();
            HeadlessTestHelpers.Settle();
            viewModel.Dispose();
            await api.DisposeAsync();
        }
    }
}
