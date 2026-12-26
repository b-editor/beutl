using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Beutl.Configuration;
using Beutl.Language;
using Beutl.Services;
using Beutl.Views;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class StartupNotificationServiceTests
{
    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task Canceling_a_notification_removes_it_from_visible_and_hidden_panels(bool persistent)
    {
        var mainView = new MainView();
        using var cancellation = new CancellationTokenSource();
        int closed = 0;
        int failed = 0;
        var notification = new Notification(
            "Title",
            "Message",
            Expiration: persistent ? Timeout.InfiniteTimeSpan : TimeSpan.Zero,
            OnClose: () => closed++,
            OnShowFailed: () => failed++
        )
        {
            CancellationToken = cancellation.Token,
        };
        Task showing = new NotificationServiceHandler(() => mainView).ShowCoreAsync(notification);
        try
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (
                (persistent ? mainView.NotificationPanel : mainView.HiddenNotificationPanel).Children.Count == 0
                && !showing.IsCompleted
                && DateTime.UtcNow < deadline
            )
                await Task.Delay(10);
            Assert.That(
                (persistent ? mainView.NotificationPanel : mainView.HiddenNotificationPanel).Children,
                Has.Count.EqualTo(1)
            );
            Assert.That(showing.IsCompleted, Is.False);
            cancellation.Cancel();
            await showing.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Multiple(() =>
            {
                Assert.That(mainView.NotificationPanel.Children, Is.Empty);
                Assert.That(mainView.HiddenNotificationPanel.Children, Is.Empty);
                Assert.That(closed, Is.Zero);
                Assert.That(failed, Is.Zero);
            });
        }
        finally
        {
            cancellation.Cancel();
            await showing.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [AvaloniaTest]
    public void The_bell_opens_the_hidden_notifications_only_when_there_are_some()
    {
        var mainView = new MainView();
        var window = new Window
        {
            Content = mainView,
            Width = 900,
            Height = 520,
        };
        try
        {
            window.Show();
            Button bell = mainView.FindControl<Button>("OpenNotificationsButton")!;
            var flyout = (Avalonia.Controls.Primitives.PopupFlyoutBase)bell.Flyout!;

            flyout.ShowAt(bell);
            Assert.That(flyout.IsOpen, Is.False, "With no notification the bell has nothing to show.");

            mainView.HiddenNotificationPanel.Children.Add(new TextBlock { Text = "Hidden" });
            flyout.ShowAt(bell);
            Assert.That(flyout.IsOpen, Is.True);
            flyout.Hide();
        }
        finally
        {
            window.Close();
        }
    }

    [TestCase(
        "2.0.0-preview.9",
        "2.0.0-preview.10",
        "https://github.com/b-editor/beutl/releases/tag/v2.0.0-preview.10"
    )]
    [TestCase("2.0.0-preview.10", "2.0.0", "https://github.com/b-editor/beutl/releases/tag/v2.0.0")]
    [TestCase("2.0.0-preview.10", "2.0.0-preview.10", null)]
    [TestCase("2.0.0-preview.10", "2.0.0-preview.9", null)]
    [TestCase("2.0.0-preview.9", "2.0.0-preview.10.g0123abcdef", null)]
    [TestCase("2.0.0-preview.9", "2.0.0-preview.10+0123abcdef", null)]
    [TestCase("not a version", "2.0.0", null)]
    [TestCase(null, "2.0.0", null)]
    public void GetReleaseNotesUrl_NamesThePageOfAnUpdateToAPublishedVersion(
        string? last,
        string current,
        string? expected
    )
    {
        Assert.That(StartupNotificationService.GetReleaseNotesUrl(last, current), Is.EqualTo(expected));
    }

    [Test]
    public void ShowReleaseNotes_AfterAnUpdate_OffersTheReleaseNotes()
    {
        using var notifications = new NotificationCapture();

        StartupNotificationService.ShowReleaseNotes(notifications, "2.0.0-preview.9", "2.0.0-preview.10");

        Notification notification = notifications.Single();
        Assert.Multiple(() =>
        {
            Assert.That(
                notification.Title,
                Is.EqualTo(string.Format(MessageStrings.UpdatedToVersion_Title, "2.0.0-preview.10"))
            );
            Assert.That(notification.Message, Is.EqualTo(MessageStrings.UpdatedToVersion_Content));
            Assert.That(notification.Actions, Has.Count.EqualTo(1));
            Assert.That(notification.Actions![0].Text, Is.EqualTo(MessageStrings.ReleaseNotes));
        });
    }

    [Test]
    public void ShowReleaseNotes_WithoutAnUpdate_ShowsNothing()
    {
        using var notifications = new NotificationCapture();

        StartupNotificationService.ShowReleaseNotes(notifications, "2.0.0-preview.10", "2.0.0-preview.10");

        Assert.That(notifications.All, Is.Empty);
    }

    [Test]
    public void ShowTelemetryConsent_WhenUnset_ShowsPersistentNotificationAndAccepts()
    {
        using var notifications = new NotificationCapture();
        var config = new TelemetryConfig();

        StartupNotificationService.ShowTelemetryConsent(notifications, config);

        Notification notification = notifications.Single();
        Assert.That(notification.Title, Is.EqualTo(SettingsStrings.Telemetry));
        Assert.That(notification.Message, Is.EqualTo(SettingsStrings.Telemetry_Description));
        Assert.That(notification.Expiration, Is.EqualTo(Timeout.InfiniteTimeSpan));
        Assert.That(notification.IsClosable, Is.False);
        Assert.That(notification.OnClose is null, Is.True);
        Assert.That(notification.Actions, Has.Count.EqualTo(3));
        Assert.Multiple(() =>
        {
            Assert.That(notification.Actions![0].Text, Is.EqualTo(Strings.ShowDetails));
            Assert.That(notification.Actions[0].DismissOnInvoke, Is.False);
            Assert.That(notification.Actions[1].Text, Is.EqualTo(Strings.Disagree));
            Assert.That(notification.Actions[1].DismissOnInvoke, Is.True);
            Assert.That(notification.Actions[2].Text, Is.EqualTo(Strings.Agree));
            Assert.That(notification.Actions[2].DismissOnInvoke, Is.True);
        });

        notification.Actions![2].Callback();

        AssertTelemetry(config, true);
    }

    [Test]
    public void ShowTelemetryConsent_WhenDisagreed_DisablesTelemetry()
    {
        using var notifications = new NotificationCapture();
        var config = new TelemetryConfig();

        StartupNotificationService.ShowTelemetryConsent(notifications, config);
        notifications.Single().Actions![1].Callback();

        AssertTelemetry(config, false);
    }

    [Test]
    public void ShowTelemetryConsent_WhenAlreadyConfigured_DoesNotShowNotification()
    {
        using var notifications = new NotificationCapture();
        var config = new TelemetryConfig
        {
            Beutl_Api_Client = { Value = true },
            Beutl_Application = { Value = false },
            Beutl_PackageManagement = { Value = true },
            Beutl_Logging = { Value = false },
        };

        StartupNotificationService.ShowTelemetryConsent(notifications, config);

        Assert.That(notifications.All, Is.Empty);
    }

    [Test]
    public void TelemetryConsent_IsConfiguredOnlyWhenEveryChoiceHasAValue()
    {
        var config = new TelemetryConfig
        {
            Beutl_Api_Client = { Value = true },
            Beutl_Application = { Value = false },
            Beutl_PackageManagement = { Value = true },
        };

        Assert.That(Telemetry.IsConsentConfigured(config), Is.False);

        config.Beutl_Logging.Value = false;

        Assert.That(Telemetry.IsConsentConfigured(config), Is.True);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ConfirmSideloadExtensions_CompletesFromUserChoice(bool accept)
    {
        using var notifications = new NotificationCapture();
        Task<bool> result = StartupNotificationService.ConfirmSideloadExtensions(notifications, ["First", "Second"]);
        Notification notification = notifications.Single();

        Assert.That(notification.Title, Is.EqualTo(MessageStrings.ConfirmLoadSideloadExtensions));
        Assert.That(notification.Message, Is.EqualTo($"First{Environment.NewLine}Second"));
        Assert.That(notification.Expiration, Is.EqualTo(Timeout.InfiniteTimeSpan));
        Assert.That(notification.Actions, Has.Count.EqualTo(1));
        Assert.That(notification.Actions![0].Text, Is.EqualTo(Strings.Yes));
        Assert.That(result.IsCompleted, Is.False);

        if (accept)
        {
            notification.Actions[0].Callback();
        }
        else
        {
            notification.OnClose!.Invoke();
        }

        Assert.That(await result, Is.EqualTo(accept));
    }

    [Test]
    public async Task ConfirmSideloadExtensions_CompletesWhenNotificationFails()
    {
        using var notifications = new NotificationCapture();
        Task<bool> result = StartupNotificationService.ConfirmSideloadExtensions(notifications, ["First"]);
        Notification notification = notifications.Single();

        notification.OnShowFailed!.Invoke();
        notification.Actions![^1].Callback();

        Assert.That(await result, Is.False);
    }

    [Test]
    public void ConfirmSideloadExtensions_TruncatesLongListsAndPackageNames()
    {
        using var notifications = new NotificationCapture();
        string longName = new('A', StartupNotificationService.MaxSideloadPackageNameLength + 20);

        StartupNotificationService.ConfirmSideloadExtensions(
            notifications,
            ["First\nPackage", longName, "Third", "Fourth", "Fifth"]
        );
        Notification notification = notifications.Single();
        string[] lines = notification.Message.Split(Environment.NewLine);

        Assert.Multiple(() =>
        {
            Assert.That(lines, Has.Length.EqualTo(StartupNotificationService.MaxVisibleSideloadPackages + 1));
            Assert.That(lines[0], Is.EqualTo("First Package"));
            Assert.That(lines[1], Has.Length.EqualTo(StartupNotificationService.MaxSideloadPackageNameLength));
            Assert.That(lines[1], Does.EndWith("…"));
            Assert.That(lines[2], Is.EqualTo("Third"));
            Assert.That(lines[3], Is.EqualTo(string.Format(MessageStrings.AndMorePackages, 2)));
            Assert.That(notification.Actions, Has.Count.EqualTo(2));
            Assert.That(notification.Actions![0].Text, Is.EqualTo(Strings.ShowDetails));
            Assert.That(notification.Actions[0].DismissOnInvoke, Is.False);
            Assert.That(notification.Actions[1].Text, Is.EqualTo(Strings.Yes));
            Assert.That(notification.Actions[1].DismissOnInvoke, Is.True);
        });
    }

    [AvaloniaTest]
    public void CreateSideloadDetailsDialog_ContainsEveryOriginalPackageName()
    {
        string[] packageNames = ["First\nPackage", new('A', 100), "Third", "Fourth", "Fifth"];

        FAContentDialog dialog = StartupNotificationService.CreateSideloadDetailsDialog(packageNames);
        var listBox = (ListBox)dialog.Content!;

        Assert.Multiple(() =>
        {
            Assert.That((string[])listBox.ItemsSource!, Is.EqualTo(packageNames));
            Assert.That(listBox.MaxHeight, Is.EqualTo(400));
            Assert.That(listBox.MaxWidth, Is.EqualTo(520));
            Assert.That(dialog.CloseButtonText, Is.EqualTo(Strings.Close));
            Assert.That(dialog.DefaultButton, Is.EqualTo(FAContentDialogButton.Close));
        });
    }

    [Test]
    public void CreateOnceCallback_InvokesCallbackOnlyOnce()
    {
        int count = 0;
        Action callback = NotificationServiceHandler.CreateOnceCallback(() => count++);

        callback();
        callback();

        Assert.That(count, Is.EqualTo(1));
    }

    [Test]
    public void Notification_DefaultsToClosable()
    {
        var notification = new Notification("Title", "Message");

        Assert.That(notification.IsClosable, Is.True);
    }

    [Test]
    public async Task WaitForDismissal_CompletesPersistentDelayWhenDismissed()
    {
        var dismissed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> result = NotificationServiceHandler.WaitForDismissal(Timeout.InfiniteTimeSpan, dismissed.Task);

        Assert.That(result.IsCompleted, Is.False);
        dismissed.SetResult();

        Assert.That(await result, Is.True);
    }

    [AvaloniaTest]
    public void BuildInfoBar_OnlyDismissesForDismissingAction()
    {
        int nonDismissingInvocations = 0;
        int dismissingInvocations = 0;
        var dismissed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notification = new Notification(
            "Title",
            "Message",
            Actions:
            [
                new("Details", () => nonDismissingInvocations++, DismissOnInvoke: false),
                new("Accept", () => dismissingInvocations++),
            ],
            IsClosable: false
        );
        var handler = new NotificationServiceHandler();
        FAInfoBar infoBar = handler.BuildInfoBar(notification, dismissed, () => { });
        var actionPanel = (WrapPanel)infoBar.ActionButton!;
        var detailsButton = (Button)actionPanel.Children[0];
        var acceptButton = (Button)actionPanel.Children[1];

        detailsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        Assert.Multiple(() =>
        {
            Assert.That(nonDismissingInvocations, Is.EqualTo(1));
            Assert.That(dismissingInvocations, Is.Zero);
            Assert.That(infoBar.IsOpen, Is.True);
            Assert.That(infoBar.IsClosable, Is.False);
            Assert.That(dismissed.Task.IsCompleted, Is.False);
        });

        acceptButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        Assert.Multiple(() =>
        {
            Assert.That(dismissingInvocations, Is.EqualTo(1));
            Assert.That(infoBar.IsOpen, Is.False);
            Assert.That(dismissed.Task.IsCompleted, Is.True);
        });
    }

    [AvaloniaTest]
    public void BuildInfoBar_RendersAnActionWithMenuItemsAsADropDownAndDismissesOnlyForDismissingItems()
    {
        int ownActionInvocations = 0;
        int nonDismissingInvocations = 0;
        int dismissingInvocations = 0;
        var dismissed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notification = new Notification(
            "Title",
            "Message",
            Actions:
            [
                new("Download", () => ownActionInvocations++, DismissOnInvoke: true)
                {
                    MenuItems =
                    [
                        new("First", () => nonDismissingInvocations++, DismissOnInvoke: false),
                        new("Second", () => dismissingInvocations++),
                    ],
                },
                new("Plain", () => ownActionInvocations++),
            ]
        );
        var handler = new NotificationServiceHandler();
        FAInfoBar infoBar = handler.BuildInfoBar(notification, dismissed, () => { });
        var actionPanel = (WrapPanel)infoBar.ActionButton!;
        var dropDown = (DropDownButton)actionPanel.Children[0];
        var menu = (FAMenuFlyout)dropDown.Flyout!;
        FAMenuFlyoutItem[] items = menu.Items.OfType<FAMenuFlyoutItem>().ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(actionPanel.Children, Has.Count.EqualTo(2));
            Assert.That(actionPanel.Children[1], Is.Not.InstanceOf<DropDownButton>());
            Assert.That(dropDown.Content, Is.EqualTo("Download"));
            Assert.That(items.Select(item => item.Text), Is.EqualTo(new[] { "First", "Second" }));
            Assert.That(infoBar.IsOpen, Is.True);
        });

        items[0].RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));

        Assert.Multiple(() =>
        {
            Assert.That(nonDismissingInvocations, Is.EqualTo(1));
            Assert.That(dismissingInvocations, Is.Zero);
            Assert.That(ownActionInvocations, Is.Zero);
            Assert.That(infoBar.IsOpen, Is.True);
            Assert.That(dismissed.Task.IsCompleted, Is.False);
        });

        items[1].RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));

        Assert.Multiple(() =>
        {
            Assert.That(nonDismissingInvocations, Is.EqualTo(1));
            Assert.That(dismissingInvocations, Is.EqualTo(1));
            Assert.That(ownActionInvocations, Is.Zero);
            Assert.That(infoBar.IsOpen, Is.False);
            Assert.That(dismissed.Task.IsCompleted, Is.True);
        });
    }

    [AvaloniaTest]
    public async Task Show_WhenMainViewIsUnavailable_InvokesShowFailedInsteadOfOnClose()
    {
        int closed = 0;
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notification = new Notification(
            "Title",
            "Message",
            OnClose: () => closed++,
            OnShowFailed: () => failed.TrySetResult()
        );

        new NotificationServiceHandler().Show(notification);
        await failed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.That(closed, Is.Zero);
    }

    private static void AssertTelemetry(TelemetryConfig config, bool expected)
    {
        Assert.That(config.Beutl_Api_Client.Value, Is.EqualTo(expected));
        Assert.That(config.Beutl_Application.Value, Is.EqualTo(expected));
        Assert.That(config.Beutl_PackageManagement.Value, Is.EqualTo(expected));
        Assert.That(config.Beutl_Logging.Value, Is.EqualTo(expected));
    }
}
