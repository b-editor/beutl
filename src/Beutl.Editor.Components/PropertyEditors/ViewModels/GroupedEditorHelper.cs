using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.SceneInputs.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.PropertyAdapters;
using Reactive.Bindings;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

internal static class GroupedEditorHelper
{
    public static bool TryPasteJson<TItem>(
        string json,
        PropertyEditorViewModel<TItem?> vm,
        ReactivePropertySlim<bool> isExpanded,
        IList<TItem>? groupChildren)
        where TItem : class, ICoreObject
    {
        // Adding to a group or inserting into a list is an ordinary edit. Replacing the value is how
        // content that could not be loaded is repaired, so SetValue checks the value it replaces.
        bool inserts = groupChildren != null
                       || (vm.EditingKeyFrame.Value is null && vm.PropertyAdapter is ListItemAccessorImpl<TItem>);
        if (!(inserts ? vm.IsElementEditable : vm.CanReplaceContent)) return false;
        if (!CoreObjectClipboard.TryDeserializeJson<TItem>(json, out var pasted)) return false;

        isExpanded.Value = true;
        var commands = vm as IObjectEditorCommands;
        if (groupChildren != null)
        {
            PlacedSceneInputEdits.Prepare(vm);
            groupChildren.Add(pasted);
            commands?.OnObjectAdded(pasted);
        }
        else if (vm.EditingKeyFrame.Value is null && vm.PropertyAdapter is ListItemAccessorImpl<TItem> listItemAccessor)
        {
            PlacedSceneInputEdits.Prepare(vm);
            listItemAccessor.List.Insert(listItemAccessor.Index, pasted);
            commands?.OnObjectAdded(pasted);
        }
        else
        {
            SetAddedValue(vm, vm.GetEditingValue(), pasted, CommandNames.PasteObject);
            return true;
        }

        vm.Commit(CommandNames.PasteObject);
        return true;
    }

    // Sets a new object as the value, as one step of the history with what it needs around it.
    public static void SetAddedValue<TItem>(PropertyEditorViewModel<TItem?> vm, TItem? oldValue, TItem added, string? commandName)
        where TItem : class
    {
        bool defers = vm.DefersCommit;
        vm.DefersCommit = true;
        try
        {
            vm.SetValue(oldValue, added, commandName);
            (vm as IObjectEditorCommands)?.OnObjectAdded(added);
        }
        finally
        {
            vm.DefersCommit = defers;
        }

        vm.Commit(commandName);
    }

    public static bool ApplyTemplate<TItem>(
        ObjectTemplateItem template,
        PropertyEditorViewModel<TItem?> vm,
        ReactivePropertySlim<bool> isExpanded,
        bool isGroup,
        Action<TItem, string?> addItem,
        Action<TItem, string?> changeItem)
        where TItem : class
    {
        // A group adds the template, an ordinary edit; otherwise changeItem replaces the value. Both commit the
        // edit under the name they are given.
        if (!(isGroup ? vm.IsElementEditable : vm.CanReplaceContent)) return false;
        if (template.CreateInstance() is not TItem instance) return false;
        isExpanded.Value = true;
        if (isGroup)
            addItem(instance, CommandNames.ApplyTemplate);
        else
            changeItem(instance, CommandNames.ApplyTemplate);
        return true;
    }
}
