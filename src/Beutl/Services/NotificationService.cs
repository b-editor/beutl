using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Logging;
using Beutl.Views;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

public sealed class NotificationServiceHandler : INotificationServiceHandler
{
    private readonly ILogger _logger = Log.CreateLogger<NotificationServiceHandler>();
    private readonly Func<INotificationHost?> _findView;
    private readonly INotificationService? _fallback;

    // findView gives the view to show a notification in, on the UI thread and at that moment. Without one the
    // notification goes on to fallback, or is reported as not shown.
    internal NotificationServiceHandler(Func<INotificationHost?>? findView = null, INotificationService? fallback = null)
    {
        _findView = findView ?? (static () => null);
        _fallback = fallback;
    }

    private void Close(FAInfoBar infoBar)
    {
        // ShowCoreAsync 側の Expiration 待機が後から `if (!infoBar.IsOpen) return;` を
        // 通過して HiddenNotificationPanel に積み直さないように、ここで明示的に閉じる
        infoBar.IsOpen = false;
        // The user can be in another window by now, so it is taken from where it is and not looked for.
        (infoBar.Parent as Panel)?.Children.Remove(infoBar);
    }

    public void Show(Notification notification)
    {
        _ = ShowCoreAsync(notification);
    }

    internal async Task ShowCoreAsync(Notification notification)
    {
        Action closeNotification = CreateOnceCallback(
            () => InvokeCallback(notification.OnClose, notification, "OnClose"));
        Action showFailed = CreateOnceCallback(
            () => InvokeCallback(notification.OnShowFailed, notification, "OnShowFailed"));
        bool shown = false;

        try
        {
            await App.WaitWindowOpened().AsTask().WaitAsync(notification.CancellationToken);

            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                try
                {
                    notification.CancellationToken.ThrowIfCancellationRequested();
                    if (_findView() is not { } view)
                    {
                        if (_fallback is not null)
                        {
                            _fallback.Show(notification);
                            return;
                        }

                        _logger.LogWarning(
                            "There is no window to show a notification in (Type={Type}, Title={Title}): {Message}",
                            notification.Type, notification.Title, notification.Message);
                        showFailed();
                        return;
                    }

                    var dismissed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    FAInfoBar infoBar = BuildInfoBar(notification, dismissed, closeNotification);
                    view.NotificationPanel.Children.Add(infoBar);
                    shown = true;
                    // It stays in the window that shows it and goes with that one, however long it would have lasted.
                    Window? window = TopLevel.GetTopLevel(view.NotificationPanel) as Window;
                    void OnWindowClosed(object? sender, EventArgs e) => dismissed.TrySetResult();
                    window?.Closed += OnWindowClosed;
                    using IDisposable closing = Disposable.Create(() => window?.Closed -= OnWindowClosed);
                    using CancellationTokenRegistration registration = notification.CancellationToken.Register(
                        () => Dispatcher.UIThread.Post(() =>
                        {
                            Close(infoBar);
                            dismissed.TrySetResult();
                        }));

                    if (await WaitForDismissal(
                            notification.Expiration ?? TimeSpan.FromSeconds(3), dismissed.Task))
                        return;

                    if (infoBar.IsPointerOver)
                        await WaitPointerExitedAsync(infoBar);

                    if (!infoBar.IsOpen)
                        return;

                    infoBar.IsOpen = false;
                    // FluentAvalonia の FAInfoBar クローズアニメーション完了待ち (≈167ms)
                    await Task.Delay(167);
                    if (dismissed.Task.IsCompleted) return;

                    view.NotificationPanel.Children.Remove(infoBar);
                    view.HiddenNotificationPanel.Children.Add(infoBar);
                    infoBar.IsOpen = true;

                    if (notification.CancellationToken.CanBeCanceled)
                        await dismissed.Task;
                }
                catch (OperationCanceledException) when (notification.CancellationToken.IsCancellationRequested)
                {
                }
                catch (Exception e)
                {
                    _logger.LogError(
                        e,
                        "Failed to show notification (Type={Type}, Title={Title})",
                        notification.Type, notification.Title);
                    if (!shown)
                    {
                        showFailed();
                    }
                }
            });
        }
        catch (OperationCanceledException) when (notification.CancellationToken.IsCancellationRequested)
        {
        }
        // dispatcher shutdown 等、InvokeAsync 自体の失敗をここで握る
        catch (Exception e)
        {
            _logger.LogError(
                e,
                "Failed to dispatch notification (Type={Type}, Title={Title})",
                notification.Type, notification.Title);
            if (!shown)
            {
                showFailed();
            }
        }
    }

    internal FAInfoBar BuildInfoBar(
        Notification notification,
        TaskCompletionSource dismissed,
        Action closeNotification)
    {
        var infoBar = new FAInfoBar
        {
            [!TemplatedControl.BackgroundProperty] =
                new DynamicResourceExtension("SolidBackgroundFillColorTertiaryBrush"),
            DataContext = notification,
            Title = notification.Title,
            Message = notification.Message,
            IsClosable = notification.IsClosable,
            IsOpen = true,
            Width = 350,
            Severity = notification.Type switch
            {
                NotificationType.Success => FAInfoBarSeverity.Success,
                NotificationType.Warning => FAInfoBarSeverity.Warning,
                NotificationType.Error => FAInfoBarSeverity.Error,
                NotificationType.Information or _ => FAInfoBarSeverity.Informational,
            }
        };

        infoBar.CloseButtonClick += (s, _) =>
        {
            if (s is FAInfoBar { DataContext: Notification } closingBar)
            {
                closeNotification();
                Close(closingBar);
                dismissed.TrySetResult();
            }
        };

        if (notification.Actions is { Count: > 0 } actions)
        {
            var actionPanel = new WrapPanel();
            // A button with a long text, such as one with the name of a computer in it, has several lines.
            actionPanel.Styles.Add(new Style(static selector => selector.OfType<Button>().Template().OfType<ContentPresenter>())
            {
                Setters = { new Setter(ContentPresenter.TextWrappingProperty, TextWrapping.Wrap) },
            });
            foreach (NotificationAction action in actions)
            {
                if (action.MenuItems is { } menuItems)
                {
                    var dropDown = new DropDownButton
                    {
                        Content = action.Text,
                        Margin = new Thickness(4),
                    };
                    var menu = new FAMenuFlyout();
                    foreach (NotificationAction menuItem in menuItems)
                    {
                        var flyoutItem = new FAMenuFlyoutItem
                        {
                            Text = menuItem.Text,
                        };
                        flyoutItem.Click += (_, _) =>
                        {
                            InvokeCallback(menuItem.Callback, notification, "Action");

                            if (menuItem.DismissOnInvoke)
                            {
                                Close(infoBar);
                                dismissed.TrySetResult();
                            }
                        };
                        menu.Items.Add(flyoutItem);
                    }

                    dropDown.Flyout = menu;
                    actionPanel.Children.Add(dropDown);
                    continue;
                }

                var actionButton = new Button
                {
                    Content = action.Text,
                    Margin = new Thickness(4)
                };
                if (action.IsPrimary)
                    actionButton.Classes.Add("accent");

                actionButton.Click += (_, _) =>
                {
                    InvokeCallback(action.Callback, notification, "Action");

                    if (action.DismissOnInvoke)
                    {
                        Close(infoBar);
                        dismissed.TrySetResult();
                    }
                };
                actionPanel.Children.Add(actionButton);
            }

            infoBar.ActionButton = actionPanel;
        }

        return infoBar;
    }

    internal static Action CreateOnceCallback(Action callback)
    {
        int invoked = 0;
        return () =>
        {
            if (Interlocked.Exchange(ref invoked, 1) == 0)
            {
                callback();
            }
        };
    }

    internal static async Task<bool> WaitForDismissal(TimeSpan expiration, Task dismissed)
    {
        using var cancellation = new CancellationTokenSource();
        Task expirationTask = Task.Delay(expiration, cancellation.Token);
        if (await Task.WhenAny(expirationTask, dismissed) == dismissed)
        {
            await cancellation.CancelAsync();
            return true;
        }

        return false;
    }

    private void InvokeCallback(Action? callback, Notification notification, string callbackName)
    {
        if (callback is null) return;
        try
        {
            callback();
        }
        // 呼び出し元が任意の delegate を渡せるため、ここで握ってログに残さないと
        // Avalonia の global handler 経由でクラッシュしうる
        catch (Exception e)
        {
            _logger.LogError(
                e,
                "Notification {Callback} threw (Type={Type}, Title={Title})",
                callbackName, notification.Type, notification.Title);
        }
    }

    private static Task WaitPointerExitedAsync(FAInfoBar infoBar)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void Cleanup()
        {
            infoBar.PointerExited -= OnExited;
            infoBar.DetachedFromVisualTree -= OnDetached;
        }

        void OnExited(object? sender, PointerEventArgs e)
        {
            Cleanup();
            tcs.TrySetResult();
        }

        // Close ボタンや ActionButton で infoBar がツリーから外された場合、
        // PointerExited が発火しないことがあるため detach でも解放する
        void OnDetached(object? sender, VisualTreeAttachmentEventArgs e)
        {
            Cleanup();
            tcs.TrySetResult();
        }

        infoBar.PointerExited += OnExited;
        infoBar.DetachedFromVisualTree += OnDetached;

        // 購読前にカーソルが既に外れていた／ツリーから外れていた取りこぼしを補償
        if (!infoBar.IsPointerOver || !infoBar.IsAttachedToVisualTree())
        {
            Cleanup();
            tcs.TrySetResult();
        }

        return tcs.Task;
    }
}
