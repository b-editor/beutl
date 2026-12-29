using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.VersionControl.ViewModels;
using FluentAvalonia.UI.Controls.Primitives;

namespace Beutl.Editor.Components.VersionControl.Views;

internal sealed class VersionControlPickerFlyout : FAPickerFlyoutBase
{
    private sealed record CancellationRequest(
        VersionControlPickerFlyout Flyout,
        TaskCompletionSource<bool> Completion,
        CancellationToken CancellationToken);

    private readonly StackPanel _contentPanel;
    private TaskCompletionSource<bool>? _completion;
    private Func<bool>? _canConfirm;
    private bool _confirmOnEnter;

    public VersionControlPickerFlyout()
    {
        MessageTextBlock = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
        };
        var message = new ScrollViewer
        {
            MaxHeight = 320,
            Content = MessageTextBlock,
            [!Visual.IsVisibleProperty] = MessageTextBlock[!Visual.IsVisibleProperty],
        };
        PrimaryTextBox = new TextBox();
        SecondaryTextBox = new TextBox();
        _contentPanel = new StackPanel
        {
            Spacing = 8,
            Children = { message, PrimaryTextBox, SecondaryTextBox },
        };

        PrimaryTextBox.KeyDown += OnInputKeyDown;
        SecondaryTextBox.KeyDown += OnInputKeyDown;
        Closed += (_, _) => Complete(confirmed: false, hide: false);
    }

    internal string? Title { get; private set; }

    internal TextBlock MessageTextBlock { get; }

    internal TextBox PrimaryTextBox { get; }

    internal TextBox SecondaryTextBox { get; }

    internal DraggablePickerFlyoutPresenter? Presenter { get; private set; }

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
        ShowField(PrimaryTextBox, nameLabel, initialName);
        ShowField(SecondaryTextBox, emailLabel, initialEmail);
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
        Presenter = new DraggablePickerFlyoutPresenter
        {
            Title = Title,
            Width = 320,
            ShowHideButtons = true,
            Content = _contentPanel,
        };
        Presenter.Confirmed += (_, _) => OnConfirmed();
        Presenter.Dismissed += (_, _) => Complete(confirmed: false, hide: true);
        return Presenter;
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

    private void ConfigureContent(string title)
    {
        // The label of a menu ends with an ellipsis, which stands for this popup.
        Title = title.TrimEnd('…');
        if (Presenter is { } presenter)
        {
            presenter.Title = Title;
        }

        MessageTextBlock.Text = null;
        MessageTextBlock.IsVisible = false;
        foreach (TextBox box in new[] { PrimaryTextBox, SecondaryTextBox })
        {
            box.Theme = null;
            box.Tag = null;
            box.PlaceholderText = null;
            box.Text = null;
            box.IsVisible = false;
        }

        _confirmOnEnter = false;
    }

    // Of several texts, each has its name in its box.
    private static void ShowField(TextBox box, string name, string? text)
    {
        box.Theme = Application.Current?.FindResource("PropertyFieldNamedTextBox") as ControlTheme;
        box.Tag = name;
        box.Text = text;
        box.IsVisible = true;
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
