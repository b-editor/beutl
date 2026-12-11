using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Beutl.Editor.Components.VersionControl.ViewModels;
using FluentAvalonia.UI.Controls;
using FluentAvalonia.UI.Controls.Primitives;

namespace Beutl.Editor.Components.VersionControl.Views;

internal sealed class VersionControlPickerFlyout : FAPickerFlyoutBase
{
    private sealed record CancellationRequest(
        VersionControlPickerFlyout Flyout,
        TaskCompletionSource<bool> Completion,
        CancellationToken CancellationToken);

    private const double PresenterWidth = 320;
    private const double PresenterHorizontalPadding = 8;

    // Room for the details that replace a pending message, so the buttons do not move when they land.
    private const double PendingMessageMinHeight = 150;
    private const double DisabledAcceptOpacity = 0.4;

    private readonly StackPanel _contentPanel;
    private TaskCompletionSource<bool>? _completion;
    private Func<bool>? _canConfirm;
    private bool _confirmOnEnter;
    private Button? _acceptButton;
    private object? _defaultAcceptContent;
    private bool _acceptEnabled = true;
    private string? _acceptText;

    public VersionControlPickerFlyout()
    {
        TitleTextBlock = new TextBlock
        {
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        };
        MessageTextBlock = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
        };
        PrimaryLabelTextBlock = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
        };
        PrimaryTextBox = new TextBox();
        SecondaryLabelTextBlock = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
        };
        SecondaryTextBox = new TextBox();
        _contentPanel = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                TitleTextBlock,
                MessageTextBlock,
                PrimaryLabelTextBlock,
                PrimaryTextBox,
                SecondaryLabelTextBlock,
                SecondaryTextBox,
            },
        };

        PrimaryTextBox.KeyDown += OnInputKeyDown;
        SecondaryTextBox.KeyDown += OnInputKeyDown;
        Closed += (_, _) => Complete(confirmed: false, hide: false);
    }

    internal TextBlock TitleTextBlock { get; }

    internal TextBlock MessageTextBlock { get; }

    internal TextBlock PrimaryLabelTextBlock { get; }

    internal TextBox PrimaryTextBox { get; }

    internal TextBlock SecondaryLabelTextBlock { get; }

    internal TextBox SecondaryTextBox { get; }

    internal FAPickerFlyoutPresenter? Presenter { get; private set; }

    public async Task<string?> ShowTextInputAsync(
        Control anchor,
        string title,
        string watermark,
        string? initialText,
        CancellationToken cancellationToken = default)
    {
        ResetPendingRequest();
        ConfigureContent(title);
        PrimaryTextBox.IsVisible = true;
        PrimaryTextBox.PlaceholderText = watermark;
        PrimaryTextBox.Text = initialText;
        _confirmOnEnter = true;

        bool confirmed = await ShowAsync(
            anchor,
            () => !string.IsNullOrWhiteSpace(PrimaryTextBox.Text),
            cancellationToken);
        return confirmed ? PrimaryTextBox.Text : null;
    }

    public Task<bool> ShowConfirmationAsync(
        Control anchor,
        string title,
        string message)
    {
        ResetPendingRequest();
        ConfigureContent(title);
        MessageTextBlock.Text = message;
        MessageTextBlock.IsVisible = true;
        _confirmOnEnter = false;
        return ShowAsync(anchor, static () => true);
    }

    /// <summary>
    /// Shows <paramref name="pendingMessage"/> until <paramref name="details"/> is ready, then its
    /// message. The confirmation cannot be accepted before that, nor when the details say so. When the
    /// details fail, the flyout closes and the answer is no.
    /// </summary>
    public Task<bool> ShowPendingConfirmationAsync(
        Control anchor,
        string title,
        string pendingMessage,
        Task<VersionControlConfirmationDetails> details,
        string? acceptText = null)
    {
        ResetPendingRequest();
        ConfigureContent(title);
        MessageTextBlock.Text = pendingMessage;
        MessageTextBlock.MinHeight = PendingMessageMinHeight;
        MessageTextBlock.IsVisible = true;
        _confirmOnEnter = false;
        _acceptText = acceptText;
        SetAcceptEnabled(false);
        bool ready = false;
        Task<bool> confirmation = ShowAsync(anchor, () => ready);
        TaskCompletionSource<bool>? request = _completion;
        _ = ApplyDetailsAsync();
        return confirmation;

        async Task ApplyDetailsAsync()
        {
            VersionControlConfirmationDetails? applied = null;
            try
            {
                applied = await details.ConfigureAwait(false);
            }
            catch
            {
                // The caller reports the failure; the flyout only closes.
            }

            VersionControlUiThread.Post(() =>
            {
                if (request is null || !ReferenceEquals(_completion, request))
                {
                    return;
                }

                if (applied is null)
                {
                    Complete(confirmed: false, hide: true);
                    return;
                }

                MessageTextBlock.Text = applied.Message;
                ready = applied.CanConfirm;
                SetAcceptEnabled(applied.CanConfirm);
            });
        }
    }

    public async Task<VersionControlIdentityInput?> ShowIdentityAsync(
        Control anchor,
        string title,
        string nameLabel,
        string emailLabel,
        string? initialName,
        string? initialEmail,
        CancellationToken cancellationToken)
    {
        ResetPendingRequest();
        ConfigureContent(title);
        PrimaryLabelTextBlock.Text = nameLabel;
        PrimaryLabelTextBlock.IsVisible = true;
        PrimaryTextBox.IsVisible = true;
        PrimaryTextBox.Text = initialName;
        SecondaryLabelTextBlock.Text = emailLabel;
        SecondaryLabelTextBlock.IsVisible = true;
        SecondaryTextBox.IsVisible = true;
        SecondaryTextBox.Text = initialEmail;
        _confirmOnEnter = true;

        bool confirmed = await ShowAsync(
            anchor,
            () => !string.IsNullOrWhiteSpace(PrimaryTextBox.Text)
                  && !string.IsNullOrWhiteSpace(SecondaryTextBox.Text),
            cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return confirmed
            ? new VersionControlIdentityInput(
                PrimaryTextBox.Text!.Trim(),
                SecondaryTextBox.Text!.Trim())
            : null;
    }

    protected override Control CreatePresenter()
    {
        Presenter = new FAPickerFlyoutPresenter
        {
            Width = PresenterWidth,
            Padding = new(PresenterHorizontalPadding, 4),
            Content = _contentPanel,
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(
            Presenter,
            ScrollBarVisibility.Disabled);
        Presenter.Confirmed += OnPresenterConfirmed;
        Presenter.Dismissed += OnPresenterDismissed;
        Presenter.TemplateApplied += OnPresenterTemplateApplied;
        return Presenter;
    }

    private void OnPresenterTemplateApplied(object? sender, TemplateAppliedEventArgs e)
    {
        _acceptButton = e.NameScope.Find<Button>("AcceptButton");
        _defaultAcceptContent = _acceptButton?.Content;
        ApplyAcceptButtonState();
    }

    private void SetAcceptEnabled(bool enabled)
    {
        _acceptEnabled = enabled;
        ApplyAcceptButtonState();
    }

    private void ApplyAcceptButtonState()
    {
        if (_acceptButton is null)
        {
            return;
        }

        _acceptButton.IsEnabled = _acceptEnabled;
        // The template's buttons do not dim when disabled, and a label needs centering the icon
        // does not.
        _acceptButton.Opacity = _acceptEnabled ? 1 : DisabledAcceptOpacity;
        _acceptButton.Content = _acceptText is null
            ? _defaultAcceptContent
            : new TextBlock
            {
                Text = _acceptText,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
    }

    protected override void OnOpening(CancelEventArgs args)
    {
        base.OnOpening(args);
        Dispatcher.UIThread.Post(() =>
        {
            if (PrimaryTextBox.IsVisible)
            {
                PrimaryTextBox.Focus();
                PrimaryTextBox.SelectAll();
            }
        });
    }

    protected override void OnConfirmed()
    {
        if (_canConfirm?.Invoke() != true)
        {
            return;
        }

        Complete(confirmed: true, hide: true);
    }

    protected override bool ShouldShowConfirmationButtons() => true;

    private void ConfigureContent(string title)
    {
        TitleTextBlock.Text = title;
        MessageTextBlock.Text = null;
        MessageTextBlock.MinHeight = 0;
        MessageTextBlock.IsVisible = false;
        _acceptText = null;
        SetAcceptEnabled(true);
        PrimaryLabelTextBlock.Text = null;
        PrimaryLabelTextBlock.IsVisible = false;
        PrimaryTextBox.PlaceholderText = null;
        PrimaryTextBox.Text = null;
        PrimaryTextBox.IsVisible = false;
        SecondaryLabelTextBlock.Text = null;
        SecondaryLabelTextBlock.IsVisible = false;
        SecondaryTextBox.PlaceholderText = null;
        SecondaryTextBox.Text = null;
        SecondaryTextBox.IsVisible = false;
        _confirmOnEnter = false;
    }

    private async Task<bool> ShowAsync(
        Control anchor,
        Func<bool> canConfirm,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        _canConfirm = canConfirm;
        var completion = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _completion = completion;
        Task<bool> task = completion.Task;
        try
        {
            ShowAt(anchor);
        }
        catch
        {
            Complete(confirmed: false, hide: false);
            throw;
        }

        using CancellationTokenRegistration registration = cancellationToken.Register(
            static state =>
            {
                var request = (CancellationRequest)state!;
                VersionControlUiThread.Post(() => request.Flyout.CancelPendingRequest(
                    request.Completion,
                    request.CancellationToken));
            },
            new CancellationRequest(this, completion, cancellationToken));
        return await task;
    }

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (!_confirmOnEnter
            || e.Key is not (Key.Enter or Key.Return)
            || e.KeyModifiers != KeyModifiers.None
            || _canConfirm?.Invoke() != true)
        {
            return;
        }

        e.Handled = true;
        OnConfirmed();
    }

    private void OnPresenterConfirmed(
        FAPickerFlyoutPresenter sender,
        object args)
    {
        OnConfirmed();
    }

    private void OnPresenterDismissed(
        FAPickerFlyoutPresenter sender,
        object args)
    {
        Complete(confirmed: false, hide: true);
    }

    private void ResetPendingRequest()
    {
        Complete(confirmed: false, hide: true);
    }

    private void CancelPendingRequest(
        TaskCompletionSource<bool> completion,
        CancellationToken cancellationToken)
    {
        if (!ReferenceEquals(_completion, completion))
        {
            return;
        }

        _completion = null;
        _canConfirm = null;
        _confirmOnEnter = false;
        if (IsOpen)
        {
            Hide();
        }

        completion.TrySetCanceled(cancellationToken);
    }

    private void Complete(bool confirmed, bool hide)
    {
        TaskCompletionSource<bool>? completion = _completion;
        _completion = null;
        _canConfirm = null;
        _confirmOnEnter = false;
        completion?.TrySetResult(confirmed);
        if (hide && IsOpen)
        {
            Hide();
        }
    }
}

internal readonly record struct VersionControlIdentityInput(string Name, string Email);

internal sealed record VersionControlConfirmationDetails(string Message, bool CanConfirm);
