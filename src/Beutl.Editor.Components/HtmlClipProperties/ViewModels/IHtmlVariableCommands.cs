namespace Beutl.Editor.Components.HtmlClipProperties.ViewModels;

// Commands exposed to PropertyEditorMenu for an HtmlVariable row (rename / delete for custom variables).
internal interface IHtmlVariableCommands
{
    string Name { get; }

    bool CanRename { get; }

    bool CanDelete { get; }

    void Rename(string? name);

    void Delete();
}
