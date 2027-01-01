using Beutl.Controls;
using Beutl.ViewModels.Dialogs;
using FluentAvalonia.UI.Controls;

namespace Beutl.Views.Dialogs;

public sealed partial class CreateNewScene : NewDocumentDialog
{
    public CreateNewScene()
    {
        InitializeComponent();
        // Enter in the name, which has the focus as the dialog opens, creates the scene rather than going to the next box.
        TextBoxAttachment.SetEnterDownBehavior(Fields.NameBox, TextBoxAttachment.EnterBehaviorMode.None);
    }

    protected override void OnOpened()
    {
        base.OnOpened();
        Fields.FocusName();
    }
}
