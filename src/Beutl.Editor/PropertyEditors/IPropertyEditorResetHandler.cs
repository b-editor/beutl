namespace Beutl.Editor.PropertyEditors;

/// <summary>Lets a property adapter handle Reset by reverting to an inherited value.</summary>
internal interface IPropertyEditorResetHandler
{
    /// <summary>Returns false to run the normal property reset.</summary>
    bool TryResetToDefault();
}
