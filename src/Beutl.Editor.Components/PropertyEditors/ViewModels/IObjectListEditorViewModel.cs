using Reactive.Bindings;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// The editor of a property that holds objects of one kind, such as effects, to which the user adds more.
internal interface IObjectListEditorViewModel : IObjectEditorCommands
{
    Type ItemType { get; }

    // What the library lists the objects under.
    string LibraryFormat { get; }

    // Whether the picker shows each object on the picture of the scene.
    bool ShowsThumbnails { get; }

    // Finds the objects of the scene that one to add can refer to, or null when none can be referred to.
    Func<IReadOnlyList<TargetObjectInfo>>? FindTargets { get; }

    // Whether the property holds one object itself instead of a group of them, as older projects have it.
    IReadOnlyReactiveProperty<bool> HoldsOwnObject { get; }

    // Whether the group it holds is off, and so are all objects in it.
    IReadOnlyReactiveProperty<bool> IsGroupOff { get; }

    // Whether neither the element of the property nor the one that holds the group, which an expression can give, is locked.
    IReadOnlyReactiveProperty<bool> CanTurnGroupOn { get; }

    // Whether what the property holds could not be loaded, so that it can only be replaced or cleared.
    bool NeedsRepair { get; }

    // Makes the editors of the objects, for rows that are there without opening the list first.
    void MakeRows();

    // The field or row that shows target's propertyName, or target itself, within these objects; opens the rows on the way.
    IPropertyEditorContext? FindRow(CoreObject target, string? propertyName);

    void AddItem(Type type, string? libraryItemId);

    // Adds item when it is one of the kind.
    bool TryAddItem(object? item);

    // Adds an object that refers to target.
    void AddTarget(CoreObject target);

    void SetNull();
}
