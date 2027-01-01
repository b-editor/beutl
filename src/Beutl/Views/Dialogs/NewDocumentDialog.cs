using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Beutl.Controls;
using Beutl.Language;
using Beutl.ViewModels.Dialogs;
using FluentAvalonia.UI.Controls;

namespace Beutl.Views.Dialogs;

/// <summary>
/// The dialogs for a new project and a new scene. They stay open until the place where it goes has answered, which can take long on a
/// network drive, and say there what went wrong.
/// </summary>
public class NewDocumentDialog : LargeContentDialog
{
    private Button? _createButton;
    private Button? _cancelButton;
    private IDisposable? _creating;
    private IInputElement? _focused;

    private NewDocumentViewModel? Document => DataContext as NewDocumentViewModel;

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _createButton = e.NameScope.Find<Button>("PrimaryButton");
        _cancelButton = e.NameScope.Find<Button>("CloseButton");
    }

    protected override void OnOpened()
    {
        base.OnOpened();
        _creating = Document?.IsCreating.Skip(1).Subscribe(ShowCreating);
    }

    protected override void OnPrimaryButtonClick(FAContentDialogButtonClickEventArgs args)
    {
        base.OnPrimaryButtonClick(args);
        args.Cancel = true;
        _ = CreateAsync();
    }

    private protected async Task CreateAsync()
    {
        if (Document is { } document && await document.TryCreateAsync())
            Hide(FAContentDialogResult.Primary);
    }

    protected override void OnClosing(FAContentDialogClosingEventArgs args)
    {
        base.OnClosing(args);
        // Cancel and Escape then go back to what was filled in.
        if (args.Result != FAContentDialogResult.Primary && Document?.CancelCreation() == true)
            args.Cancel = true;
    }

    protected override void OnClosed(FAContentDialogClosedEventArgs args)
    {
        base.OnClosed(args);
        _creating?.Dispose();
    }

    private void ShowCreating(bool isCreating)
    {
        if (isCreating)
            _focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        if (Content is Control content)
            content.IsEnabled = !isCreating;
        _createButton?.SetCurrentValue(ContentControl.ContentTemplateProperty, isCreating ? s_creatingTemplate : null);
        // What is disabled cannot keep the focus, and Escape goes to what has it.
        (isCreating ? _cancelButton : _focused)?.Focus();
    }

    private static readonly IDataTemplate s_creatingTemplate = new FuncDataTemplate<object>((_, _) => new StackPanel
    {
        Orientation = Orientation.Horizontal,
        Spacing = 8,
        Children =
        {
            new FAProgressRing { Width = 16, Height = 16, IsIndeterminate = true },
            new TextBlock { Text = Strings.CreateNewProject_Creating },
        },
    });
}
