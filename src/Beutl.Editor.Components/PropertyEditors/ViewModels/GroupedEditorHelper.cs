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
        if (groupChildren != null)
        {
            PlacedSceneInputEdits.Prepare(vm);
            groupChildren.Add(pasted);
        }
        else if (vm.EditingKeyFrame.Value is null && vm.PropertyAdapter is ListItemAccessorImpl<TItem> listItemAccessor)
        {
            PlacedSceneInputEdits.Prepare(vm);
            listItemAccessor.List.Insert(listItemAccessor.Index, pasted);
        }
        else
        {
            vm.SetValue(vm.GetEditingValue(), pasted, CommandNames.PasteObject);
            return true;
        }

        vm.Commit(CommandNames.PasteObject);
        return true;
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
