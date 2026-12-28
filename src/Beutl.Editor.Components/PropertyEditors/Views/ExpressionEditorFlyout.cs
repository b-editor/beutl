using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Beutl.Controls.PropertyEditors;
using FluentAvalonia.Core;
using FluentAvalonia.UI.Controls.Primitives;

namespace Beutl.Editor.Components.PropertyEditors.Views;

public sealed class ExpressionEditorFlyout : FAPickerFlyoutBase
{
    private ExpressionEditorFlyoutPresenter? _presenter;

    public string? ExpressionText
    {
        get => _presenter?.ExpressionText ?? field;
        set
        {
            field = value;
            if (_presenter != null)
            {
                _presenter.ExpressionText = value;
            }
        }
    }

    public string? ErrorMessage
    {
        get => _presenter?.ErrorMessage ?? field;
        set
        {
            field = value;
            if (_presenter != null)
            {
                _presenter.ErrorMessage = value;
            }
        }
    }

    public string? ExpressionHint { get; set; }

    public string? ExpressionPlaceholder { get; set; }

    public event TypedEventHandler<ExpressionEditorFlyout, ExpressionConfirmedEventArgs>? Confirmed;

    protected override Control CreatePresenter()
    {
        // The label of the menu, whose ellipsis stands for this popup.
        _presenter = new ExpressionEditorFlyoutPresenter { Title = Strings.EditExpression.TrimEnd('…') };
        _presenter.ExpressionText = ExpressionText;
        _presenter.ErrorMessage = ErrorMessage;
        _presenter.ExpressionHint = ExpressionHint;
        if (ExpressionPlaceholder != null)
        {
            _presenter.ExpressionPlaceholder = ExpressionPlaceholder;
        }
        _presenter.Confirmed += OnFlyoutConfirmed;
        _presenter.Dismissed += OnFlyoutDismissed;
        _presenter.CloseClicked += OnFlyoutDismissed;
        _presenter.KeyDown += OnFlyoutKeyDown;

        return _presenter;
    }

    private void OnFlyoutKeyDown(object? sender, KeyEventArgs e)
    {
        if (e is { Key: Key.Enter, KeyModifiers: KeyModifiers.Control or KeyModifiers.Meta })
        {
            OnConfirmed();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            Hide();
            e.Handled = true;
        }
    }

    protected override void OnConfirmed()
    {
        string expressionText = ExpressionText ?? "";

        var args = new ExpressionConfirmedEventArgs(expressionText);
        Confirmed?.Invoke(this, args);

        if (!args.IsValid)
        {
            ErrorMessage = args.Error;
            return;
        }

        ErrorMessage = null;
        Hide();
    }

    protected override void OnOpening(CancelEventArgs args)
    {
        base.OnOpening(args);

        if (Popup.Child is ExpressionEditorFlyoutPresenter pfp)
        {
            pfp.ShowHideButtons = ShouldShowConfirmationButtons();
        }

        Popup.IsLightDismissEnabled = false;
    }

    protected override bool ShouldShowConfirmationButtons() => true;

    private void OnFlyoutDismissed(DraggablePickerFlyoutPresenter sender, EventArgs args)
    {
        Hide();
    }

    private void OnFlyoutConfirmed(DraggablePickerFlyoutPresenter sender, EventArgs args)
    {
        OnConfirmed();
    }
}

public sealed class ExpressionConfirmedEventArgs : EventArgs
{
    public ExpressionConfirmedEventArgs(string expressionText)
    {
        ExpressionText = expressionText;
    }

    public string ExpressionText { get; }

    public bool IsValid { get; set; } = true;

    public string? Error { get; set; }
}
