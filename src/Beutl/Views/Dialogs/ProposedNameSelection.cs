using Avalonia.Controls;
using Beutl.ViewModels.Dialogs;

namespace Beutl.Views.Dialogs;

// The first free name comes once the disk has answered, which can be after the proposed one was selected in its box: by
// the new project dialog as it opens, or as the user tabs into the box. A name selected as a whole stays selected as a
// whole then, so typing still replaces it, and the focus stays where it is.
internal static class ProposedNameSelection
{
    public static IDisposable Keep(NewDocumentViewModel viewModel, TextBox nameBox)
    {
        void OnReplaced(string replaced)
        {
            // The box holds the longer new name by now, with the selection it had.
            if (
                Math.Min(nameBox.SelectionStart, nameBox.SelectionEnd) == 0
                && Math.Max(nameBox.SelectionStart, nameBox.SelectionEnd) == replaced.Length
            )
            {
                nameBox.SelectAll();
            }
        }

        viewModel.ProposedNameReplaced += OnReplaced;
        return Disposable.Create(() => viewModel.ProposedNameReplaced -= OnReplaced);
    }
}
