using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;

using Beutl.ViewModels.Dialogs;

using FluentAvalonia.UI.Controls;

namespace Beutl.Views.Dialogs;

public sealed partial class CreateNewScene : FAContentDialog
{
    private Button? _createButton;
    private IDisposable? _nameSelection;

    public CreateNewScene()
    {
        InitializeComponent();
    }

    protected override Type StyleKeyOverride => typeof(FAContentDialog);

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _createButton = e.NameScope.Find<Button>("PrimaryButton");
    }

    protected override void OnOpened()
    {
        base.OnOpened();
        if (DataContext is not CreateNewSceneViewModel viewModel || Content is not Panel fields)
            return;

        // The name box is the first of the fields' boxes.
        _nameSelection = ProposedNameSelection.Keep(viewModel, fields.Children.OfType<TextBox>().First());
        // The dialog gives Create the focus as it opens, which Create cannot take while it is disabled for the disk's
        // answer, and the keys would then go to the window behind. The fields' panel holds the focus until Create can.
        // The dialog itself must not: it takes the focus as it closes, and an Enter it saw earlier would confirm twice.
        if (!IsKeyboardFocusWithin)
        {
            HoldFocus(fields);
            FocusCreateOnceAnswered(viewModel, fields);
        }
    }

    protected override void OnClosed(FAContentDialogClosedEventArgs args)
    {
        base.OnClosed(args);
        _nameSelection?.Dispose();
    }

    protected override void OnPrimaryButtonClick(FAContentDialogButtonClickEventArgs args)
    {
        base.OnPrimaryButtonClick(args);
        // Enter reaches here with the button disabled too, and would close the dialog while the disk is still asked.
        if (DataContext is CreateNewSceneViewModel { Checking.IsCompleted: false })
            args.Cancel = true;
    }

    // The panel only holds the focus: once anything else in the dialog has had it, a click cannot bring it back. Losing
    // the focus to another window does not count, as the panel gets it back with the window. The panel stays a tab stop
    // meanwhile, so that the dialog knows where Tab and Shift+Tab go from it.
    private void HoldFocus(InputElement panel)
    {
        void OnFocusMoved(object? sender, FocusChangedEventArgs e)
        {
            if (ReferenceEquals(e.Source, panel))
                return;

            panel.Focusable = false;
            RemoveHandler(GotFocusEvent, OnFocusMoved);
        }

        panel.Focusable = true;
        panel.Focus();
        AddHandler(GotFocusEvent, OnFocusMoved, handledEventsToo: true);
    }

    // Focus the user has moved meanwhile stays where they put it.
    private async void FocusCreateOnceAnswered(CreateNewSceneViewModel viewModel, InputElement holder)
    {
        await viewModel.Checking;
        if (holder.IsFocused)
            _createButton?.Focus();
    }

    private async void PickLocation(object? sender, RoutedEventArgs e)
    {
        if (DataContext is CreateNewSceneViewModel vm
            && await LocationPicker.PickFolderAsync(this) is { } localPath)
        {
            vm.Location.Value = localPath;
        }
    }
}
