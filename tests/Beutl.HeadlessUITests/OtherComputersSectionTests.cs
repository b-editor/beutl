using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Api;
using Beutl.Api.Services;
using Beutl.Controls;
using Beutl.Controls.Styling.Themes;
using Beutl.Language;
using Beutl.Pages.SettingsPages;
using Beutl.RemoteControl;
using Beutl.RemoteControl.Tests;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels.SettingsPages;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

// The "Other computers" row of the Account settings, over the real service, a stand-in for the relay and one for the
// account's list on Beutl Web. With BEUTL_HEADLESS_CAPTURE_DIR set, each state is saved as OtherComputersSectionTests/*.png.
[TestFixture]
[NonParallelizable] // uses the shared test app configuration
public sealed class OtherComputersSectionTests
{
    private const string Version = "2.0.0-preview.25";
    private string _directory = null!;
    private FakeRelay _relay = null!;
    private DeviceList _list = null!;
    private readonly List<Func<ValueTask>> _cleanup = [];

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "beutl-other-computers", Guid.NewGuid().ToString("N"));
        _relay = new FakeRelay();
        _list = new DeviceList();
    }

    [TearDown]
    public async Task TearDown()
    {
        // Taken out first: what fails here is not tried again after every other test.
        Func<ValueTask>[] cleanup = [.. _cleanup.AsEnumerable().Reverse()];
        _cleanup.Clear();
        foreach (Func<ValueTask> clean in cleanup) await clean();
        await _relay.DisposeAsync();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [AvaloniaTest]
    public async Task Pressing_connect_waits_for_the_other_user_and_then_for_the_key_to_be_confirmed()
    {
        Stage stage = await OpenAsync();
        RemotePublicKey living = AddOfflineComputer("Living room PC", linkedTo: stage);
        // The list is read again when a computer comes online.
        RemoteDesktopHost studio = await StartComputerAsync(stage, "DESKTOP-4F2K9Q1", "Studio PC");
        await stage.SettleAsync(() => stage.Section.Computers.Count == 2
            && stage.Section.Computers.All(computer => computer.Name.Value is "Studio PC" or "Living room PC"));

        OtherComputerViewModel row = Row(stage, "Studio PC");
        Assert.That(row.Details.Value, Is.EqualTo($"Windows 11 {ExportStrings.Separator} {Version}"));
        Assert.That(row.StateText.Value, Is.EqualTo(SettingsStrings.OtherComputers_Online));
        Assert.That(stage.VisibleButtons(row), Is.EqualTo(new[] { SettingsStrings.OtherComputers_Connect }));
        OtherComputerViewModel offline = Row(stage, "Living room PC");
        Assert.That(offline.StateText.Value, Is.EqualTo(SettingsStrings.OtherComputers_Offline));
        Assert.That(offline.Details.Value, Does.StartWith("Windows 11 ").And.Contain(
            string.Format(SettingsStrings.OtherComputers_LastConnected, "")));
        await stage.CaptureAsync("1-list");

        HeadlessTestHelpers.Click(stage.Button(row, SettingsStrings.OtherComputers_Connect));
        await stage.SettleAsync(() => row.Code.Value is not null && studio.LinkRequests.Count == 1);

        RemoteLinkRequest request = studio.LinkRequests.Single();
        Assert.That(row.Code.Value, Is.EqualTo(request.Code), "both screens show the same key");
        Assert.That(request.Name, Is.EqualTo("MacBook Air"), "the other computer shows the name the user gave this one");
        Assert.That(row.StateText.Value, Is.EqualTo(SettingsStrings.OtherComputers_Waiting));
        Assert.That(row.Details.Value, Is.EqualTo(string.Format(SettingsStrings.OtherComputers_WaitingDetails, "Studio PC")));
        Assert.That(stage.VisibleButtons(row), Is.EqualTo(new[] { Strings.Cancel }));
        Assert.That(stage.Notifications.All, Is.Empty);
        await stage.CaptureAsync("2-waiting");

        stage.View.FindControl<OptionsDisplayItem>("Item")!.IsExpanded = false;
        Assert.That(studio.AllowLink(request), Is.True);
        await stage.SettleAsync(() => row.CanConfirm.Value && !stage.Notifications.All.IsEmpty);

        Assert.That(stage.Service.Store.Computers.Select(computer => computer.Key), Is.EqualTo(new[] { living.Value }),
            "the answer alone connects nothing");
        Notification question = stage.Notifications.Single();
        Assert.That(question.Title, Is.EqualTo(string.Format(SettingsStrings.OtherComputers_ConfirmTitle, "Studio PC")));
        Assert.That(question.Message, Is.EqualTo($"{SettingsStrings.OtherComputers_ConfirmMessage}\n{request.Code}"));
        Assert.That(question.Actions!.Select(action => (action.Text, action.IsPrimary)), Is.EqualTo(new[]
        {
            (SettingsStrings.OtherComputers_Connect, true), (Strings.Cancel, false),
        }));
        Assert.That(stage.View.FindControl<OptionsDisplayItem>("Item")!.IsExpanded, Is.True, "the row with the buttons comes into view");
        Assert.That(row.Details.Value, Is.EqualTo(SettingsStrings.OtherComputers_ConfirmMessage));
        Assert.That(row.Code.Value, Is.EqualTo(request.Code));
        Assert.That(stage.VisibleButtons(row), Is.EqualTo(new[] { SettingsStrings.OtherComputers_Connect, Strings.Cancel }));
        await stage.CaptureAsync("3-confirm");
        await stage.CaptureNotificationAsync(question, "3-confirm-notification");

        var states = new List<string>();
        using (row.StateText.Subscribe(states.Add))
        {
            HeadlessTestHelpers.Click(stage.Button(row, SettingsStrings.OtherComputers_Connect));
            await stage.SettleAsync(() => row.CanUnlink.Value && stage.Notifications.All.Count == 2);
        }

        Assert.That(states, Is.EqualTo(new[] { "", SettingsStrings.OtherComputers_Online }), "it does not wait again meanwhile");
        Assert.That(question.CancellationToken.IsCancellationRequested, Is.True, "the notification goes with the answer");
        Assert.That(stage.VisibleButtons(row), Is.EqualTo(new[] { Strings.MoreActions }));
        Assert.That(row.StateText.Value, Is.EqualTo(SettingsStrings.OtherComputers_Online));
        Assert.That(row.Code.Value, Is.Null);
        Notification linked = stage.Notifications.All.Last();
        Assert.That(linked.Title, Is.EqualTo(string.Format(SettingsStrings.OtherComputers_LinkedTitle, "Studio PC")));
        Assert.That(stage.Service.Store.Computers.Select(computer => computer.Key), Does.Contain(studio.PublicKey!.Value).And.Contain(living.Value));
        stage.Window.MouseMove(new(1, 1));
        await stage.CaptureAsync("3-linked");
        await stage.CaptureNotificationAsync(linked, "3-linked-notification");
    }

    [AvaloniaTest]
    public async Task A_name_from_Beutl_Web_cannot_pass_for_the_key()
    {
        Stage stage = await OpenAsync();
        RemoteDesktopHost studio = await StartComputerAsync(stage, "DESKTOP-4F2K9Q1", "Studio PC\n\n0000 0000 0000 0000\n\n");
        await stage.SettleAsync(() => stage.Section.Computers is [{ CanConnect.Value: true, Name.Value: not "DESKTOP-4F2K9Q1" }]);
        OtherComputerViewModel row = stage.Section.Computers.Single();
        const string name = "Studio PC 0000 0000 0000 0000";
        Assert.That(row.Name.Value, Is.EqualTo(name));

        row.Connect();
        await stage.SettleAsync(() => studio.LinkRequests.Count == 1);
        string code = studio.LinkRequests.Single().Code;
        studio.AllowLink(studio.LinkRequests.Single());
        await stage.SettleAsync(() => row.CanConfirm.Value && !stage.Notifications.All.IsEmpty);

        Notification question = stage.Notifications.Single();
        Assert.That(question.Title, Is.EqualTo(string.Format(SettingsStrings.OtherComputers_ConfirmTitle, name)));
        Assert.That(question.Message, Is.EqualTo($"{SettingsStrings.OtherComputers_ConfirmMessage}\n{code}"));
        Assert.That(row.Details.Value, Is.EqualTo(SettingsStrings.OtherComputers_ConfirmMessage));
    }

    [AvaloniaTest]
    public async Task A_key_that_differs_is_cancelled_in_the_notification_or_in_the_row([Values] bool inRow)
    {
        Stage stage = await OpenAsync();
        RemoteDesktopHost studio = await StartComputerAsync(stage, "DESKTOP-4F2K9Q1", "Studio PC");
        await stage.SettleAsync(() => stage.Section.Computers is [{ CanConnect.Value: true }]);
        OtherComputerViewModel row = stage.Section.Computers.Single();
        row.Connect();
        await stage.SettleAsync(() => studio.LinkRequests.Count == 1);
        studio.AllowLink(studio.LinkRequests.Single());
        await stage.SettleAsync(() => row.CanConfirm.Value && !stage.Notifications.All.IsEmpty);

        if (inRow) HeadlessTestHelpers.Click(stage.Button(row, Strings.Cancel));
        else stage.Notifications.Single().Actions![1].Callback();

        await stage.SettleAsync(() => row.CanConnect.Value && stage.Notifications.Single().CancellationToken.IsCancellationRequested);
        Assert.That(stage.Service.Store.Computers, Is.Empty);
        // The other computer learns that there is no link after all.
        await stage.SettleAsync(() => _stores[studio].Computers.Count == 0 && stage.Service.Store.UnlinkedComputers.Count == 0);
    }

    [AvaloniaTest]
    public async Task A_refusal_shows_in_the_row_and_can_be_asked_again()
    {
        Stage stage = await OpenAsync();
        RemoteDesktopHost studio = await StartComputerAsync(stage, "DESKTOP-4F2K9Q1", "Studio PC");
        await stage.SettleAsync(() => stage.Section.Computers is [{ CanConnect.Value: true }]);
        OtherComputerViewModel row = stage.Section.Computers.Single();

        row.Connect();
        await stage.SettleAsync(() => studio.LinkRequests.Count == 1);
        studio.DenyLink(studio.LinkRequests.Single());
        await stage.SettleAsync(() => row.IsDenied.Value);

        Assert.That(row.Details.Value, Is.EqualTo(SettingsStrings.OtherComputers_DeniedDetails));
        Assert.That(stage.VisibleButtons(row), Is.EqualTo(new[] { SettingsStrings.OtherComputers_ConnectAgain }));
        await stage.CaptureAsync("4-denied");

        HeadlessTestHelpers.Click(stage.Button(row, SettingsStrings.OtherComputers_ConnectAgain));
        await stage.SettleAsync(() => studio.LinkRequests.Count == 1);
        HeadlessTestHelpers.Click(stage.Button(row, Strings.Cancel));
        await stage.SettleAsync(() => studio.LinkRequests.Count == 0 && row.CanConnect.Value);
        Assert.That(stage.Notifications.All, Is.Empty);
    }

    [AvaloniaTest]
    public async Task A_computer_that_asks_is_answered_in_a_notification_or_in_its_row()
    {
        Stage stage = await OpenAsync();
        RemoteDesktopHost laptop = await StartComputerAsync(stage, "MacBook", "MacBook Pro", platform: "macOS 27.2.0");
        await stage.SettleAsync(() => stage.Section.Computers is [{ CanConnect.Value: true }]);
        OtherComputerViewModel row = stage.Section.Computers.Single();
        stage.View.FindControl<OptionsDisplayItem>("Item")!.IsExpanded = false;
        var self = new RemoteComputerLinkParams("MacBook Pro", "macOS 27.2.0");

        string? code = null;
        Task<RemoteLinkResult> link = laptop.LinkAsync(stage.Service.Host.PublicKey!, "MacBook Air", "", self, c => code = c);
        await stage.SettleAsync(() => row.CanAnswer.Value && !stage.Notifications.All.IsEmpty);

        Notification question = stage.Notifications.Single();
        Assert.That(question.Title, Is.EqualTo(string.Format(SettingsStrings.OtherComputers_RequestTitle, "MacBook Pro")));
        Assert.That(question.Message, Does.EndWith(code!));
        Assert.That(question.Actions!.Select(action => (action.Text, action.IsPrimary)), Is.EqualTo(new[]
        {
            (SettingsStrings.RemoteControl_Allow, true), (SettingsStrings.RemoteControl_Deny, false),
        }));
        FAInfoBar bar = new NotificationServiceHandler().BuildInfoBar(question, new TaskCompletionSource(), () => { });
        Assert.That(((WrapPanel)bar.ActionButton!).Children.Select(button => button.Classes.Contains("accent")),
            Is.EqualTo(new[] { true, false }));
        Assert.That(question.CancellationToken.IsCancellationRequested, Is.False);
        Assert.That(stage.View.FindControl<OptionsDisplayItem>("Item")!.IsExpanded, Is.True, "the row with the buttons comes into view");
        Assert.That(row.Code.Value, Is.EqualTo(code));
        Assert.That(stage.VisibleButtons(row), Is.EqualTo(new[] { SettingsStrings.RemoteControl_Allow, SettingsStrings.RemoteControl_Deny }));
        await stage.CaptureAsync("5-asked");
        await stage.CaptureNotificationAsync(question, "6-notification");

        HeadlessTestHelpers.Click(stage.Button(row, SettingsStrings.RemoteControl_Allow));

        await stage.SettleAsync(() => laptop.LinkRequests.Count == 1 && row.CanUnlink.Value && stage.Notifications.All.Count == 2);
        Assert.That(question.CancellationToken.IsCancellationRequested, Is.True, "the notification goes with the answer");
        Notification allowed = stage.Notifications.All.Last();
        Assert.That(allowed.Title, Is.EqualTo(string.Format(SettingsStrings.OtherComputers_AllowedTitle, "MacBook Pro")));
        Assert.That(allowed.Message, Does.EndWith(code!), "the key stays in view while the other user compares it");
        Assert.That(row.Code.Value, Is.EqualTo(code));
        Assert.That(row.StateText.Value, Is.EqualTo(SettingsStrings.OtherComputers_AwaitingConfirmation));
        Assert.That(stage.VisibleButtons(row), Is.EqualTo(new[] { Strings.MoreActions }));
        stage.Window.MouseMove(new(1, 1));
        await stage.CaptureAsync("7-allowed");
        await stage.CaptureNotificationAsync(allowed, "7-allowed-notification");

        laptop.AllowLink(laptop.LinkRequests.Single());

        Assert.That(await link.WaitAsync(TestLimits.Hang), Is.EqualTo(RemoteLinkResult.Linked));
        await stage.SettleAsync(() => row.Code.Value is null && allowed.CancellationToken.IsCancellationRequested);
        Assert.That(row.StateText.Value, Is.EqualTo(SettingsStrings.OtherComputers_Online));
    }

    [AvaloniaTest]
    public async Task The_notification_answers_and_goes_when_the_other_computer_gives_up()
    {
        Stage stage = await OpenAsync();
        RemoteDesktopHost laptop = await StartComputerAsync(stage, "MacBook", "MacBook Pro");
        await stage.SettleAsync(() => stage.Section.Computers.Count == 1);
        OtherComputerViewModel row = stage.Section.Computers.Single();
        var self = new RemoteComputerLinkParams("MacBook Pro", "macOS 27.2.0");

        using (var givingUp = new CancellationTokenSource())
        {
            Task abandoned = laptop.LinkAsync(stage.Service.Host.PublicKey!, "", "", self, null, givingUp.Token);
            await stage.SettleAsync(() => stage.Notifications.All.Count == 1);
            await givingUp.CancelAsync();
            await stage.SettleAsync(() => stage.Notifications.All.Last().CancellationToken.IsCancellationRequested && !row.CanAnswer.Value);
            await Assert.CatchAsync<OperationCanceledException>(() => abandoned.WaitAsync(TestLimits.Hang));
        }

        Task<RemoteLinkResult> refused = laptop.LinkAsync(stage.Service.Host.PublicKey!, "", "", self);
        await stage.SettleAsync(() => stage.Notifications.All.Count == 2);
        stage.Notifications.All.Last().Actions![1].Callback();
        Assert.That(await refused.WaitAsync(TestLimits.Hang), Is.EqualTo(RemoteLinkResult.Denied));

        Task<RemoteLinkResult> allowed = laptop.LinkAsync(stage.Service.Host.PublicKey!, "", "", self);
        await stage.SettleAsync(() => stage.Notifications.All.Count == 3);
        stage.Notifications.All.Last().Actions![0].Callback();
        await stage.SettleAsync(() => laptop.LinkRequests.Count == 1);
        laptop.AllowLink(laptop.LinkRequests.Single());
        Assert.That(await allowed.WaitAsync(TestLimits.Hang), Is.EqualTo(RemoteLinkResult.Linked));
        Assert.That(stage.Service.Store.IsLinked(laptop.PublicKey!), Is.True);
    }

    [AvaloniaTest]
    public async Task Unlinking_ends_it_on_both_computers()
    {
        Stage stage = await OpenAsync();
        RemoteDesktopHost studio = await StartComputerAsync(stage, "DESKTOP-4F2K9Q1", "Studio PC", linked: true);
        await stage.SettleAsync(() => stage.Section.Computers is [{ CanUnlink.Value: true, CanRename.Value: true }]);
        OtherComputerViewModel row = stage.Section.Computers.Single();

        FAMenuFlyoutItem[] menu = await stage.OpenMenuAsync(row);
        Assert.That(menu.Select(item => item.Text), Is.EqualTo(new[] { Strings.RenameMenu, SettingsStrings.OtherComputers_Unlink }));
        await stage.CaptureAsync("8-menu");
        HeadlessTestHelpers.Click(menu[1]);

        await stage.SettleAsync(() => row.CanConnect.Value);
        await stage.SettleAsync(() => _stores[studio].Computers.Count == 0);
        Assert.That(stage.VisibleButtons(row), Is.EqualTo(new[] { SettingsStrings.OtherComputers_Connect }));
    }

    [AvaloniaTest]
    public async Task A_computer_gets_a_name_in_its_row()
    {
        Stage stage = await OpenAsync();
        await StartComputerAsync(stage, "DESKTOP-4F2K9Q1", "DESKTOP-4F2K9Q1", linked: true);
        await stage.SettleAsync(() => stage.Section.Computers is [{ CanRename.Value: true }]);
        OtherComputerViewModel row = stage.Section.Computers.Single();

        HeadlessTestHelpers.Click((await stage.OpenMenuAsync(row))[0]);
        await stage.SettleAsync(() => stage.RenameBox(row) is { IsFocused: true });
        Assert.That(stage.RenameBox(row)!.SelectedText, Is.EqualTo("DESKTOP-4F2K9Q1"));
        await stage.CaptureAsync("9-renaming");

        _list.Fails = true;
        stage.Window.KeyTextInput("Studio PC");
        stage.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        await stage.SettleAsync(() => row.Problem.Value is not null);
        Assert.That(row.Problem.Value, Is.EqualTo(SettingsStrings.OtherComputers_RenameFailed));
        Assert.That(row.IsRenaming.Value, Is.True, "what was typed stays");
        await stage.CaptureAsync("10-rename-failed");

        _list.Fails = false;
        HeadlessTestHelpers.Click(stage.Button(row, Strings.Save));
        await stage.SettleAsync(() => !row.IsRenaming.Value);
        Assert.That(row.Name.Value, Is.EqualTo("Studio PC"));
        Assert.That(row.Problem.Value, Is.Null);
        Assert.That(_list.Names, Does.Contain("Studio PC"));

        // Escape leaves the name as it was.
        row.BeginRename();
        row.EditingName.Value = "Another name";
        await stage.SettleAsync(() => stage.RenameBox(row) is { IsEffectivelyVisible: true });
        stage.RenameBox(row)!.Focus();
        stage.Window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        Assert.That(row.IsRenaming.Value, Is.False);
        Assert.That(row.Name.Value, Is.EqualTo("Studio PC"));
    }

    [AvaloniaTest]
    public async Task A_list_that_was_asked_for_before_a_new_name_does_not_undo_it()
    {
        Stage stage = await OpenAsync();
        AddOfflineComputer("Living room PC", linkedTo: stage);
        await stage.Section.RetryAsync();
        await stage.SettleAsync(() => stage.Section.Computers is [{ CanRename.Value: true }]);
        OtherComputerViewModel row = stage.Section.Computers.Single();

        // The server has read the names, and its answer is on the way while the name is saved.
        var gate = new TaskCompletionSource();
        _list.AnswerGate = gate.Task;
        Task loading = stage.Section.RetryAsync();
        await stage.SettleAsync(() => _list.Waiting == 1);
        row.BeginRename();
        row.EditingName.Value = "Living room";
        await row.CommitRenameAsync();
        _list.AnswerGate = Task.CompletedTask;
        gate.SetResult();
        var names = new List<string>();
        using (row.Name.Subscribe(names.Add))
        {
            await loading.WaitAsync(TestLimits.Hang);
            HeadlessTestHelpers.Render(3);
        }

        Assert.That(names, Is.EqualTo(new[] { "Living room" }));
    }

    [AvaloniaTest]
    public async Task A_name_that_is_typed_while_the_one_before_is_saved_stays()
    {
        Stage stage = await OpenAsync();
        AddOfflineComputer("Living room PC", linkedTo: stage);
        await stage.Section.RetryAsync();
        await stage.SettleAsync(() => stage.Section.Computers is [{ CanRename.Value: true }]);
        OtherComputerViewModel row = stage.Section.Computers.Single();
        row.BeginRename();
        row.EditingName.Value = "Living room";
        _list.Fails = true;
        await row.CommitRenameAsync();
        Assert.That(row.Problem.Value, Is.EqualTo(SettingsStrings.OtherComputers_RenameFailed));
        _list.Fails = false;
        var gate = new TaskCompletionSource();
        _list.ChangeGate = gate.Task;

        Task saving = row.CommitRenameAsync();
        row.EditingName.Value = "Living room, left";
        gate.SetResult();
        await saving.WaitAsync(TestLimits.Hang);

        Assert.That(row.Name.Value, Is.EqualTo("Living room"));
        Assert.That(row.IsRenaming.Value, Is.True);
        Assert.That(row.EditingName.Value, Is.EqualTo("Living room, left"));
        Assert.That(row.Problem.Value, Is.Null, "the first attempt failed, but this one did not");
        await row.CommitRenameAsync();
        Assert.That(row.IsRenaming.Value, Is.False);
        Assert.That(_list.Names, Does.Contain("Living room, left"));
    }

    [AvaloniaTest]
    public async Task This_computer_gets_a_name_when_its_box_is_left()
    {
        Stage stage = await OpenAsync();
        TextBox box = stage.View.FindControl<TextBox>("OwnNameBox")!;
        Assert.That(box.Text, Is.EqualTo("MacBook Air"));

        box.Focus();
        box.Text = "Yuto's laptop";
        stage.Section.Refresh();
        Assert.That(box.Text, Is.EqualTo("Yuto's laptop"), "a refresh does not replace what is being typed");
        stage.Window.FocusManager!.Focus(null);
        await stage.SettleAsync(() => _list.Names.Contains("Yuto's laptop"));
        await stage.SettleAsync(() => stage.Service.Computers.OwnName == "Yuto's laptop");

        box.Focus();
        box.Text = "  ";
        stage.Window.FocusManager!.Focus(null);
        await stage.SettleAsync(() => box.Text == "Yuto's laptop");

        _list.Fails = true;
        box.Focus();
        box.Text = "Not saved";
        stage.Window.FocusManager!.Focus(null);
        await stage.SettleAsync(() => stage.Section.OwnNameError.Value is not null);
        Assert.That(box.Text, Is.EqualTo("Not saved"));
        await stage.CaptureAsync("11-own-name-failed");
        box.Focus();
        stage.Window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        Assert.That(box.Text, Is.EqualTo("Yuto's laptop"));
        Assert.That(stage.Section.OwnNameError.Value, Is.Null);
    }

    [AvaloniaTest]
    public async Task A_computer_that_is_gone_leaves_the_list()
    {
        Stage stage = await OpenAsync();
        AddOfflineComputer("Old PC");
        AddOfflineComputer("Older PC", lastSeen: DateTimeOffset.UtcNow.AddDays(-40));
        await stage.Section.RetryAsync();
        await stage.SettleAsync(() => stage.Section.Computers.Count == 2);
        Assert.That(stage.Section.Computers.Select(row => row.Name.Value), Is.EqualTo(new[] { "Old PC", "Older PC" }));
        OtherComputerViewModel row = Row(stage, "Older PC");

        FAMenuFlyoutItem[] menu = await stage.OpenMenuAsync(row);
        Assert.That(menu.Select(item => item.Text), Is.EqualTo(new[] { Strings.RenameMenu, SettingsStrings.OtherComputers_RemoveFromList }));
        await stage.CaptureAsync("12-offline-menu");
        _list.Fails = true;
        HeadlessTestHelpers.Click(menu[1]);
        await stage.SettleAsync(() => row.Problem.Value is not null);

        _list.Fails = false;
        HeadlessTestHelpers.Click((await stage.OpenMenuAsync(row))[1]);
        await stage.SettleAsync(() => stage.Section.Computers.Count == 1);
        Assert.That(_list.Names, Is.EquivalentTo(new[] { "MacBook Air", "Old PC" }));
    }

    [AvaloniaTest]
    public async Task The_list_is_loading_failed_or_empty()
    {
        // The list does not arrive, and fails then.
        var gate = new TaskCompletionSource();
        _list.Gate = gate.Task;
        _list.Fails = true;
        Stage stage = await OpenAsync(waitForList: false);
        await stage.SettleAsync(() => stage.Section.Message.Value == StatusStrings.Loading);
        Assert.That(stage.Section.CanRetry.Value, Is.False);
        await stage.CaptureAsync("13-loading");

        gate.SetResult();
        await stage.SettleAsync(() => stage.Section.CanRetry.Value);
        Assert.That(stage.Section.Message.Value, Is.EqualTo(SettingsStrings.OtherComputers_LoadFailed));
        await stage.CaptureAsync("14-load-failed");

        // The computers that are online are known without it.
        RemoteDesktopHost studio = await StartComputerAsync(stage, "DESKTOP-4F2K9Q1", null);
        await stage.SettleAsync(() => stage.Section.Computers is [{ Name.Value: "DESKTOP-4F2K9Q1", CanConnect.Value: true }]);
        Assert.That(stage.Section.Message.Value, Is.EqualTo(SettingsStrings.OtherComputers_LoadFailed));
        await studio.StopAsync();
        await stage.SettleAsync(() => stage.Section.Computers.Count == 0);
        // The list was read again when the computer left. That is over before it can be read.
        await stage.Section.RetryAsync();

        _list.Fails = false;
        Button retry = stage.View.GetVisualDescendants().OfType<Button>()
            .Single(button => Equals(button.Content, SettingsStrings.OtherComputers_Retry) && button.IsEffectivelyVisible);
        HeadlessTestHelpers.Click(retry);
        await stage.SettleAsync(() => stage.Section.Message.Value == SettingsStrings.OtherComputers_Empty);
        Assert.That(stage.Section.CanRetry.Value, Is.False);
        await stage.CaptureAsync("15-empty");
    }

    [AvaloniaTest]
    public async Task Reading_the_list_is_announced_when_it_starts()
    {
        Stage stage = await OpenAsync();
        var gate = new TaskCompletionSource();
        _list.Gate = gate.Task;
        int changes = 0;
        int thread = Environment.CurrentManagedThreadId;
        stage.Service.Computers.Changed += (_, _) =>
        {
            if (Environment.CurrentManagedThreadId == thread) changes++;
        };

        Task loading = stage.Service.Computers.RefreshAsync();

        Assert.That(changes, Is.EqualTo(1), "a page that is open says so at once");
        gate.SetResult();
        await loading.WaitAsync(TestLimits.Hang);
    }

    [AvaloniaTest]
    public async Task A_computer_with_an_earlier_Beutl_is_told_apart()
    {
        Stage stage = await OpenAsync();
        await StartComputerAsync(stage, "DESKTOP-4F2K9Q1", "Studio PC", version: "2.0.0-preview.24");
        await stage.SettleAsync(() => stage.Section.Computers.Count == 1);

        OtherComputerViewModel row = stage.Section.Computers.Single();

        Assert.That(row.Details.Value, Is.EqualTo(SettingsStrings.OtherComputers_Outdated));
        Assert.That(row.StateText.Value, Is.EqualTo(SettingsStrings.OtherComputers_Online));
        Assert.That(stage.VisibleButtons(row), Is.Empty);
        await stage.CaptureAsync("16-outdated");
    }

    [TestCase("2.0.0-preview.24", true)]
    [TestCase("2.0.0-preview.9", true)]
    [TestCase("2.0.0-preview.25", false)]
    [TestCase("2.0.0-preview.25.g991100886c", false)]
    [TestCase("2.0.0", false)]
    [TestCase("1.0.0", false)] // a build from source
    [TestCase("", false)]
    public void Only_a_release_from_before_links_is_outdated(string version, bool expected)
        => Assert.That(RemoteComputers.IsOutdated(version), Is.EqualTo(expected));

    [TestCase("Windows 10.0.26200.0", "Windows 11")]
    [TestCase("Windows 10.0.19045.0", "Windows 10")]
    [TestCase("macOS 27.2.0", "macOS 27.2")]
    [TestCase("Ubuntu 26.04 LTS", "Ubuntu 26.04 LTS")]
    [TestCase("", "")]
    public void The_system_has_the_name_people_use(string platform, string expected)
        => Assert.That(RemoteComputers.PlatformName(platform), Is.EqualTo(expected));

    [AvaloniaTest]
    public async Task Long_names_and_a_narrow_window_keep_the_buttons_in_view()
    {
        const string name = "DESKTOP-4F2K9Q1 (the shared machine in the editing room on the second floor, next to the window)";
        Stage stage = await OpenAsync(width: 460);
        RemoteDesktopHost shared = await StartComputerAsync(stage, "DESKTOP-4F2K9Q1", name);
        AddOfflineComputer("Living room PC", linkedTo: stage);
        await stage.Section.RetryAsync();
        await stage.SettleAsync(() => stage.Section.Computers.Count == 2 && Has(stage, name, row => row.CanConnect.Value));
        await stage.CaptureAsync("17-narrow");
        CheckButtons();

        Row(stage, name).Connect();
        await stage.SettleAsync(() => shared.LinkRequests.Count == 1);
        shared.AllowLink(shared.LinkRequests.Single());
        await stage.SettleAsync(() => Has(stage, name, row => row.CanConfirm.Value));
        await stage.CaptureAsync("17-narrow-confirm");
        CheckButtons();

        void CheckButtons()
        {
            foreach (OtherComputerViewModel row in stage.Section.Computers)
            {
                foreach (Button button in stage.Buttons(row))
                {
                    double right = button.TranslatePoint(new(button.Bounds.Width, 0), stage.Window)!.Value.X;
                    Assert.That(right, Is.LessThanOrEqualTo(stage.Window.Width), $"{button.Content} of {row.Name.Value}");
                }
            }
        }
    }

    [AvaloniaTest]
    public async Task The_states_have_their_colors_in_every_theme()
    {
        Stage stage = await OpenAsync();
        RemoteDesktopHost studio = await StartComputerAsync(stage, "DESKTOP-4F2K9Q1", "Studio PC");
        RemoteDesktopHost laptop = await StartComputerAsync(stage, "MacBook", "MacBook Pro");
        AddOfflineComputer("Living room PC", linkedTo: stage);
        await stage.Section.RetryAsync();
        await stage.SettleAsync(() => stage.Section.Computers.Count == 3 && Has(stage, "MacBook Pro", row => row.CanConnect.Value));
        Row(stage, "Studio PC").Connect();
        Row(stage, "MacBook Pro").Connect();
        await stage.SettleAsync(() => studio.LinkRequests.Count == 1 && laptop.LinkRequests.Count == 1);
        laptop.DenyLink(laptop.LinkRequests.Single());
        await stage.SettleAsync(() => Has(stage, "MacBook Pro", row => row.IsDenied.Value)
            && Has(stage, "Studio PC", row => row.Code.Value is not null));

        foreach ((ThemeVariant theme, string name) in new[]
                 {
                     (ThemeVariant.Light, "18-light"), (FluentAvalonia.Styling.FluentAvaloniaTheme.HighContrastTheme, "19-high-contrast"),
                 })
        {
            stage.Window.RequestedThemeVariant = theme;
            HeadlessTestHelpers.Render(3);
            await stage.CaptureAsync(name);
        }
    }

    [AvaloniaTest]
    public async Task Another_account_does_not_see_the_list_of_the_one_before()
    {
        Stage stage = await OpenAsync();
        AddOfflineComputer("Living room PC", linkedTo: stage);
        await stage.Section.RetryAsync();
        await stage.SettleAsync(() => stage.Section.Computers.Count == 1);
        _list.Clear();

        AccountTestSupport.SetAuthenticatedUser(stage.Api, "someone-else");
        await stage.SettleAsync(() => stage.Section.Computers.Count == 0);

        Assert.That(stage.Service.Store.Computers, Is.Empty);
        AccountTestSupport.SetAuthenticatedUser(stage.Api, null);
        await stage.Service.UpdateCompletion.WaitAsync(TestLimits.Hang);
        await stage.SettleAsync(() => stage.Section.Message.Value is null);
        Assert.That(stage.Section.StatusText.Value, Is.EqualTo(SettingsStrings.RemoteControl_SignInRequired));
    }

    [AvaloniaTest]
    public async Task What_was_asked_in_one_account_cannot_be_answered_in_the_next([Values] bool isAsked)
    {
        Stage stage = await OpenAsync();
        RemoteDesktopHost other = await StartComputerAsync(stage, "DESKTOP-4F2K9Q1", "Studio PC");
        Task link = Task.CompletedTask;
        if (isAsked)
        {
            link = other.LinkAsync(stage.Service.Host.PublicKey!, "", "", new RemoteComputerLinkParams("Studio PC", ""));
        }
        else
        {
            await stage.SettleAsync(() => stage.Section.Computers is [{ CanConnect.Value: true }]);
            stage.Section.Computers.Single().Connect();
            await stage.SettleAsync(() => other.LinkRequests.Count == 1);
            other.AllowLink(other.LinkRequests.Single());
        }
        await stage.SettleAsync(() => stage.Notifications.All.Count == 1);
        Notification question = stage.Notifications.Single();

        AccountTestSupport.SetAuthenticatedUser(stage.Api, "someone-else");
        // Before the relay of the account before has closed.
        question.Actions![0].Callback();

        await stage.SettleAsync(() => question.CancellationToken.IsCancellationRequested);
        await stage.Service.UpdateCompletion.WaitAsync(TestLimits.Hang);
        Assert.That(stage.Service.Store.Computers, Is.Empty);
        await link.WaitAsync(TestLimits.Hang);
    }

    [AvaloniaTest]
    public async Task The_page_has_the_section_below_the_phones()
    {
        Stage stage = await OpenAsync();
        AddOfflineComputer("Living room PC", linkedTo: stage);
        await StartComputerAsync(stage, "DESKTOP-4F2K9Q1", "Studio PC");
        using var viewModel = new AccountSettingsPageViewModel(stage.Notifications, stage.Api, null, stage.Service);
        var window = new Window
        {
            Content = new AccountSettingsPage { DataContext = viewModel },
            Width = 820,
            Height = 900,
            RequestedThemeVariant = ThemeVariant.Dark,
        };
        try
        {
            window.Show();
            await stage.SettleAsync(() => viewModel.OtherComputers.Computers.Count == 2);

            Control phones = window.GetVisualDescendants().OfType<RemoteControlSection>().Single();
            Control computers = window.GetVisualDescendants().OfType<OtherComputersSection>().Single();
            Assert.That(computers.IsEffectivelyVisible, Is.True);
            Assert.That(computers.TranslatePoint(default, window)!.Value.Y,
                Is.GreaterThan(phones.TranslatePoint(new(0, phones.Bounds.Height), window)!.Value.Y));
            if (HeadlessCapture.IsRequested)
            {
                await Task.Delay(500);
                HeadlessTestHelpers.Render(3);
                HeadlessCapture.SaveIfRequested(window, nameof(OtherComputersSectionTests), "20-page");
            }
        }
        finally
        {
            window.Close();
        }
    }

    private readonly Dictionary<RemoteDesktopHost, RemoteDeviceStore> _stores = [];

    private static OtherComputerViewModel Row(Stage stage, string name)
        => stage.Section.Computers.Single(row => row.Name.Value == name);

    // For waiting: a computer that is online is there before the account's list with its name is.
    private static bool Has(Stage stage, string name, Func<OtherComputerViewModel, bool> state)
        => stage.Section.Computers.Any(row => row.Name.Value == name && state(row));

    // The page of this computer, "MacBook Air", signed in and online.
    private async Task<Stage> OpenAsync(bool waitForList = true, double width = 720)
    {
        var api = new BeutlApiApplication(new HttpClient(_list, disposeHandler: false),
            new ExtensionProvider(TestShell.Configuration.ExtensionConfig), TestShell.Configuration.ViewConfig,
            TestShell.Configuration.UpdateConfig);
        _cleanup.Add(api.DisposeAsync);
        AccountTestSupport.SetAuthenticatedUser(api);
        var notifications = new NotificationCapture();
        var service = new RemoteControlService(api, notifications, Path.Combine(_directory, Guid.NewGuid().ToString("N")),
            connectRelay: (key, _) => _relay.ConnectAsync(RemoteRelayPeer.HostRole, key, "MacBook-Air", "macOS 27.2.0", Version));
        _cleanup.Add(service.DisposeAsync);
        await HeadlessTestHelpers.WaitUntilAsync(() => service.Host.Status == RemoteRelayStatus.Online);
        _list.Publish(service.Host.PublicKey!, "MacBook Air", "macOS 27.2.0", Version);

        var section = new OtherComputersSectionViewModel(service, System.Reactive.Linq.Observable.Return(true));
        var view = new OtherComputersSection { DataContext = section, Margin = new(16) };
        var window = new Window { Content = view, Width = width, Height = 480, RequestedThemeVariant = ThemeVariant.Dark };
        _cleanup.Add(() =>
        {
            window.Close();
            HeadlessTestHelpers.Settle();
            section.Dispose();
            return ValueTask.CompletedTask;
        });
        if (HeadlessCapture.IsRequested)
        {
            // Pictures have the accent color that the app has by default.
            ThemeCaptureTests.UseCaptureTheme(ThemeVariant.Dark, BeutlDarkBorderTheme.AccentColor);
            _cleanup.Add(() =>
            {
                ThemeCaptureTests.UseCaptureTheme(ThemeVariant.Default, null);
                return ValueTask.CompletedTask;
            });
        }
        window.Show();
        HeadlessTestHelpers.Render(3);
        var stage = new Stage(api, service, notifications, section, view, window);
        if (waitForList) await stage.SettleAsync(() => section.OwnName.Value == "MacBook Air");
        return stage;
    }

    // A computer that runs Beutl. Published under name, unless that is null.
    private async Task<RemoteDesktopHost> StartComputerAsync(Stage stage, string label, string? name,
        string platform = "Windows 10.0.26200.0", string version = Version, bool linked = false)
    {
        var store = new RemoteDeviceStore(Path.Combine(_directory, Guid.NewGuid().ToString("N")));
        var computer = new RemoteDesktopHost(store, new RemoteDesktopHostOptions
        {
            ConnectRelay = (key, _) => _relay.ConnectAsync(RemoteRelayPeer.HostRole, key, label, platform, version),
            Info = new RemotePeerInfo("Beutl", version),
        });
        _stores[computer] = store;
        _cleanup.Add(computer.DisposeAsync);
        RemotePublicKey own = stage.Service.Host.PublicKey!;
        using (RemoteIdentity identity = store.LoadOrCreateIdentity())
        {
            if (name is not null) _list.Publish(identity.PublicKey, name, platform, version);
            if (linked)
            {
                store.Link(new RemoteTrustedDevice(own.Value, "MacBook Air", "", DateTimeOffset.UtcNow));
                stage.Service.Store.Link(new RemoteTrustedDevice(identity.PublicKey.Value, label, "Windows 11", DateTimeOffset.UtcNow));
            }
        }
        computer.Start(allowControl: false);
        await stage.SettleAsync(() => computer.OnlinePeers.Any(peer => peer.Key == own.Value)
            && stage.Service.Host.OnlinePeers.Any(peer => peer.Key == computer.PublicKey?.Value));
        return computer;
    }

    // A computer that was online once.
    private RemotePublicKey AddOfflineComputer(string name, Stage? linkedTo = null, DateTimeOffset? lastSeen = null)
    {
        using var identity = RemoteIdentity.Create();
        DateTimeOffset at = lastSeen ?? new DateTimeOffset(DateTime.Today.AddDays(-1).AddHours(21).AddMinutes(40));
        _list.Publish(identity.PublicKey, name, "Windows 10.0.26200.0", Version, at);
        linkedTo?.Service.Store.Link(new RemoteTrustedDevice(identity.PublicKey.Value, name, "Windows 11", at));
        return identity.PublicKey;
    }

    private sealed record Stage(BeutlApiApplication Api, RemoteControlService Service, NotificationCapture Notifications,
        OtherComputersSectionViewModel Section, OtherComputersSection View, Window Window)
    {
        public async Task SettleAsync(Func<bool> condition)
        {
            await HeadlessTestHelpers.WaitUntilAsync(condition);
            HeadlessTestHelpers.Render(3);
        }

        // The buttons in the row, from left to right.
        public Button[] Buttons(OtherComputerViewModel row)
            => [.. View.GetVisualDescendants().OfType<Button>()
                .Where(button => ReferenceEquals(button.DataContext, row) && button.IsEffectivelyVisible)];

        public string?[] VisibleButtons(OtherComputerViewModel row)
        {
            HeadlessTestHelpers.Render(3);
            return [.. Buttons(row).Select(button => button.Content as string ?? Avalonia.Automation.AutomationProperties.GetName(button))];
        }

        public Button Button(OtherComputerViewModel row, string name)
        {
            HeadlessTestHelpers.Render(3);
            return Buttons(row).Single(button => Equals(button.Content, name));
        }

        public TextBox? RenameBox(OtherComputerViewModel row)
            => View.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(box => ReferenceEquals(box.DataContext, row));

        public async Task<FAMenuFlyoutItem[]> OpenMenuAsync(OtherComputerViewModel row)
        {
            HeadlessTestHelpers.Render(3);
            Button more = Buttons(row).Single(button => button.Flyout is not null);
            var flyout = (FAMenuFlyout)more.Flyout!;
            HeadlessTestHelpers.Click(more);
            await HeadlessTestHelpers.WaitUntilAsync(() => flyout.IsOpen);
            HeadlessTestHelpers.Render(3);
            return [.. flyout.Items.OfType<FAMenuFlyoutItem>().Where(item => item.IsVisible)];
        }

        // Fades follow real time, so a capture waits for them.
        public async Task CaptureAsync(string name)
        {
            if (!HeadlessCapture.IsRequested) return;
            await Task.Delay(500);
            HeadlessTestHelpers.Render(3);
            HeadlessCapture.SaveIfRequested(Window, nameof(OtherComputersSectionTests), name);
        }

        public async Task CaptureNotificationAsync(Notification notification, string name)
        {
            if (!HeadlessCapture.IsRequested) return;
            FAInfoBar bar = new NotificationServiceHandler().BuildInfoBar(notification, new TaskCompletionSource(), () => { });
            bar.Margin = new(16);
            var window = new Window { Content = bar, Width = 382, Height = 300, RequestedThemeVariant = ThemeVariant.Dark };
            window.Show();
            await Task.Delay(400);
            HeadlessTestHelpers.Render(3);
            HeadlessCapture.SaveIfRequested(window, nameof(OtherComputersSectionTests), name);
            window.Close();
        }
    }

    // The account's published devices, as Beutl Web keeps them.
    private sealed class DeviceList : HttpMessageHandler
    {
        private readonly object _gate = new();
        private readonly List<JsonObject> _devices = [];
        private DateTimeOffset _created = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

        public bool Fails { get; set; }

        // What the list waits for before it is read, and before what was read is sent.
        public Task Gate { get; set; } = Task.CompletedTask;

        public Task AnswerGate { get; set; } = Task.CompletedTask;

        // What a new name or a removal waits for.
        public Task ChangeGate { get; set; } = Task.CompletedTask;

        // How many answers wait for AnswerGate.
        public int Waiting { get { lock (_gate) return _waiting; } }

        private int _waiting;

        public string[] Names
        {
            get { lock (_gate) return [.. _devices.Select(device => device["name"]!.GetValue<string>())]; }
        }

        public void Publish(RemotePublicKey key, string name, string platform, string version, DateTimeOffset? lastSeen = null)
        {
            lock (_gate)
            {
                _created += TimeSpan.FromHours(1);
                _devices.Add(new JsonObject
                {
                    ["role"] = RemoteRelayPeer.HostRole,
                    ["key"] = key.Value,
                    ["fingerprint"] = key.Fingerprint,
                    ["name"] = name,
                    ["platform"] = platform,
                    ["version"] = version,
                    ["createdAt"] = _created,
                    ["lastSeenAt"] = lastSeen ?? DateTimeOffset.UtcNow,
                });
            }
        }

        public void Clear()
        {
            lock (_gate) _devices.Clear();
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            const string path = "/api/v3/remote/devices";
            string requested = request.RequestUri!.AbsolutePath;
            Assert.That(requested, Does.StartWith(path));
            string? body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            await (request.Method == HttpMethod.Get ? Gate : ChangeGate).WaitAsync(cancellationToken);
            if (Fails) return AccountTestSupport.JsonResponse(HttpStatusCode.ServiceUnavailable, "{}");
            if (request.Method == HttpMethod.Get)
            {
                string list;
                Task answer = AnswerGate;
                lock (_gate)
                {
                    list = JsonSerializer.Serialize(new { devices = _devices });
                    if (!answer.IsCompleted) _waiting++;
                }
                await answer.WaitAsync(cancellationToken);
                return AccountTestSupport.JsonResponse(HttpStatusCode.OK, list);
            }
            lock (_gate)
            {
                JsonObject? device = _devices.Find(device => $"{path}/{device["fingerprint"]!.GetValue<string>()}" == requested);
                if (device is null) return AccountTestSupport.JsonResponse(HttpStatusCode.NotFound, "{}");
                if (request.Method == HttpMethod.Delete)
                {
                    _devices.Remove(device);
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                }
                device["name"] = JsonNode.Parse(body!)!["name"]!.GetValue<string>();
                return AccountTestSupport.JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(new { device }));
            }
        }
    }
}
