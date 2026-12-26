using Avalonia.Controls;

namespace Beutl.Editor.Components.AgentTab.Views;

// What AgentNoteFlyout holds.
internal sealed partial class AgentNoteEditor : UserControl
{
    public AgentNoteEditor() => InitializeComponent();

    public AgentNoteEditor(int number, string detail, string? text, bool isNew)
        : this()
    {
        NumberText.Text = number.ToString(CultureInfo.CurrentCulture);
        DetailText.Text = detail;
        NoteBox.Text = text;
        NoteBox.CaretIndex = text?.Length ?? 0;
        RemoveButton.Content = isNew ? Strings.Cancel : Strings.Delete;
        KeepButton.Content = isNew ? AgentStrings.AddReviewNote : Strings.Save;
    }

    public string? Text => NoteBox.Text;
}
