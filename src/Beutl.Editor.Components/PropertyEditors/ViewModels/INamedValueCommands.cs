using Beutl.Engine;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// What the menu of a field offers for the object that gives its value a name, such as a variable of a page or a parameter of a
// script.
internal interface INamedValueCommands
{
    // That object, as the fields nested in its value find these commands too.
    EngineObject Target { get; }

    string Name { get; }

    bool CanRename { get; }

    bool CanDelete { get; }

    void Rename(string? name);

    void Delete();

    // Whether it can go offset places further in its list, which is negative towards the start.
    bool CanMove(int offset) => false;

    void Move(int offset)
    {
    }
}
