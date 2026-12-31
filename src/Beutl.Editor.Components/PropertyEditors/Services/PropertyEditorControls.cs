using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Api.Services;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.PropertyEditors;
using Beutl.PropertyAdapters;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.PropertyEditors.Services;

// Makes the controls of property editors: binds their header and state, lets the context set them up, connects their
// values and fits them to the surface.
internal sealed class PropertyEditorControls : IPropertyEditorHost
{
    private static int s_installed;

    private PropertyEditorControls()
    {
    }

    public static PropertyEditorControls Instance { get; } = new();

    // Registers the built-in editors and makes this the host the editors' controls come from.
    public static void Install()
    {
        if (Interlocked.Exchange(ref s_installed, 1) == 1) return;

        BuiltInPropertyEditors.Register(PropertyEditorExtension.Instance.Registry);
        PropertyEditorHost.Current = Instance;
    }

    public bool TryCreateControl(
        IPropertyEditorContext context, PropertyEditorSurface surface, [NotNullWhen(true)] out Control? control)
    {
        if (context is PropertyEditorGroupContext)
        {
            control = surface switch
            {
                PropertyEditorSurface.Panel => new PropertyEditorGroup(),
                PropertyEditorSurface.Settings => new Views.Settings.PropertyEditorGroup(),
                _ => null,
            };
            return control != null;
        }

        if (context is IPropertyRowContext row)
        {
            control = row.CreateRow();
            return true;
        }

        control = null;
        // The element panel says what a setting is for, not how it is stored.
        if (surface == PropertyEditorSurface.Field && context is PropertyEditorViewModel field) field.TellsType = false;
        var resolved = PropertyEditorResolver.RegistrationOf(context);
        var notifications = ExtensionGuard.FindNotifications(context) ?? resolved?.Notifications;
        PropertyEditorRegistration? registration = resolved?.Registration ?? FindFor(context, surface, notifications);
        if (registration is null) return false;

        Control? created = ExtensionGuard.Call(registration.Owner, notifications, () => registration.CreateControl(context, surface));
        if (created is null) return false;

        // Preparing runs the context's Accept and the control's Connect, which are extension code too.
        control = registration.IsStandard
            ? ExtensionGuard.Call(registration.Owner, notifications, () => Prepare(context, created, registration, surface))
            : FitListItem(created, surface);
        if (!registration.IsStandard && surface.ShowsFields())
        {
            if (created is IFieldView view)
                view.ShowAsField();
            else
                RemoveInset(created);
        }

        return control != null;
    }

    public bool TryCreateDefault(IPropertyAdapter property, [NotNullWhen(true)] out IPropertyEditorContext? context)
    {
        context = PropertyEditorResolver.CreateContext(property, [PropertyEditorExtension.Instance], PropertyEditorSurface.Panel);
        return context != null;
    }

    // For a control the host did not make for the context, such as one a view declares.
    public static void Attach(IPropertyEditorContext context, Control control)
        => Attach(context, control, null);

    private static void Attach(IPropertyEditorContext context, Control control, Action<IPropertyEditorContext, Control>? connect)
    {
        if (control is PropertyEditor editor && context is PropertyEditorViewModel viewModel)
            BindState(editor, viewModel);
        if (context is PropertyEditorViewModel field)
            field.PassFocus = next => PassFocus(control, field, next);

        if (control is IPropertyEditorContextVisitor visitor)
            context.Accept(visitor);

        if (connect != null)
            connect(context, control);
        else
            (context as PropertyEditorViewModel)?.TryConnect(control);
    }

    // The keyboard focus in the field of previous goes to the same part of the field of next, which takes its place.
    private static void PassFocus(Control control, PropertyEditorViewModel previous, PropertyEditorViewModel next)
    {
        if (control.FindAncestorOfType<ItemsControl>() is not { } fields
            || fields.ContainerFromItem(previous) is not { IsKeyboardFocusWithin: true } field
            || TopLevel.GetTopLevel(field)?.FocusManager?.GetFocusedElement() is not Control focused)
        {
            return;
        }

        string? name = focused.Name;
        int index = FocusableParts(field).IndexOf(focused);
        // What Tab selected stays selected, so that typing still replaces it.
        (int, int)? selection = focused is TextBox text ? (text.SelectionStart, text.SelectionEnd) : null;
        // Once the field of next is built.
        Dispatcher.UIThread.Post(() =>
        {
            if (fields.ContainerFromItem(next) is not { } replacement) return;

            List<Control> parts = FocusableParts(replacement);
            // The part at the same place, as parts such as the numbers of a spring share a name; else the one of that name.
            Control? part = parts.ElementAtOrDefault(index) is { } same && same.Name == name
                ? same
                : parts.Find(candidate => name is not null && candidate.Name == name);
            if (part?.Focus() == true && part is TextBox box && selection is { } kept)
                (box.SelectionStart, box.SelectionEnd) = kept;
        }, DispatcherPriority.Loaded);

        static List<Control> FocusableParts(Control field)
            => [.. field.GetVisualDescendants().OfType<Control>().Where(part => part.Focusable && part.IsEffectivelyVisible)];
    }

    // A context made elsewhere, such as by a test, gets the built-in editor of its property.
    private static PropertyEditorRegistration? FindFor(IPropertyEditorContext context, PropertyEditorSurface surface, INotificationService? notifications)
    {
        if (context is not PropertyEditorViewModel { PropertyAdapter: { } property }) return null;

        return new PropertyEditorResolver([PropertyEditorExtension.Instance], notifications).Candidates(property, surface).FirstOrDefault();
    }

    private static Control Prepare(
        IPropertyEditorContext context, Control control, PropertyEditorRegistration registration, PropertyEditorSurface surface)
    {
        ApplyFileFilters(context, control);
        Attach(context, control, registration.Connect);
        switch (surface)
        {
            case PropertyEditorSurface.Panel when control is PropertyEditor editor:
                editor.MenuContent = new PropertyEditorMenu();
                control = FollowLinks(context, editor, surface);
                break;
            case PropertyEditorSurface.Field or PropertyEditorSurface.Node or PropertyEditorSurface.NodeObject:
                control = FitField(context, control, surface: surface);
                break;
            case PropertyEditorSurface.Panel when control.GetLogicalDescendants().OfType<PropertyEditorMenu>().Any():
                control = FollowLinks(context, control, surface);
                break;
            case PropertyEditorSurface.ListItem:
                control = FitListItem(control, surface);
                if (control is PropertyEditor listItem)
                    listItem.EditorStyle = PropertyEditorStyle.ListItem;
                break;
            case PropertyEditorSurface.Settings when control is PropertyEditor settings:
                settings.EditorStyle = PropertyEditorStyle.Settings;
                break;
        }

        if (context is PropertyEditorViewModel { CanSeparateComponents: true } model
            && surface is not (PropertyEditorSurface.ListItem or PropertyEditorSurface.Settings))
        {
            var components = new ComponentEditors(model, control, surface);
            model.Own(components);
            control = components;
        }
        return control;
    }

    // Puts the editor of a property that can be linked in a row that shows the editor of the property its links end at. Any
    // property editor can also be picked for something else than a link.
    private static Control FollowLinks(IPropertyEditorContext context, Control editor, PropertyEditorSurface surface)
    {
        if (context is not PropertyEditorViewModel { LinkedFrom: null } viewModel) return editor;

        IPropertyLinkSelection? linkSelection = viewModel.GetService<IPropertyLinkSelection>();
        return linkSelection is not null && editor is PropertyEditor
            || PropertyLinkRow.CanFollowLinks(viewModel.EngineProperties)
                ? new PropertyLinkRow(editor, viewModel, linkSelection, surface)
                : editor;
    }

    // A field has its name inside the box and its unit after the value. Its button adds and removes keyframes, and a right
    // click anywhere on it opens the menu that other rows have on their button. No row for links can be put around a control that
    // is already in its place.
    internal static Control FitField(
        IPropertyEditorContext context, Control control, bool isInPlace = false, PropertyEditorSurface surface = PropertyEditorSurface.Field)
    {
        if (control.GetSelfAndLogicalDescendants().OfType<IFieldView>().FirstOrDefault() is { } view)
        {
            control.Margin = default;
            view.ShowAsField();
            return FollowLinks(context, control, surface);
        }

        // The editors of files and references hold the property editor that shows them.
        if ((control as PropertyEditor ?? control.GetLogicalDescendants().OfType<PropertyEditor>().FirstOrDefault()) is not { } editor)
        {
            RemoveInset(control);
            return control;
        }

        editor.EditorStyle = PropertyEditorStyle.Field;
        editor.ShowWindow = SideWindow.Show;
        if (editor.MenuContent is Button { Flyout: { } ownMenu })
        {
            editor.MenuContent = null;
            editor.ContextFlyout = ownMenu;
            ShareRow(control, editor, context);
            return control;
        }

        if (context is PropertyEditorViewModel viewModel)
        {
            editor.Classes.Set(PropertyEditor.NamedClass, viewModel.RowName is not null);
            editor.Header = viewModel.HeaderWithoutUnit;
            editor[!PropertyFieldPanel.MixedTextProperty] = viewModel.ValueDifference
                .Select(difference => difference is null ? null : Strings.PropertyPanel_Mixed)
                .ToBinding();
            editor[!PropertyEditor.UnitSymbolProperty] = viewModel.ValueDifference
                .Select(difference => difference is null ? viewModel.UnitSymbol : null)
                .ToBinding();
        }

        if (context is PropertyEditorViewModel animated) ShowMovement(editor, animated);
        if (context is PropertyEditorViewModel placed && PropertyEditorMenu.PlacedSceneInputCommandsOf(placed.LinkedFrom ?? placed) is { } input)
        {
            editor[!PropertyEditor.NameMarkProperty] = input.IsChanged
                .Select(isChanged => isChanged ? MessageStrings.SceneInput_ChangedInPlacement : null)
                .ToBinding();
        }

        var menu = new PropertyEditorMenu { IsField = true, ShowsAtRest = editor.EditsNumbers };
        editor.MenuContent = menu;
        menu.OpenFrom(editor);
        Control field = isInPlace ? control : FollowLinks(context, control, surface);
        if (editor is VectorEditorBase vector && context is PropertyEditorViewModel numbers)
            FitNumbers(field, vector, numbers);
        ShareRow(field, editor, context);
        return field;
    }

    // For a row that puts another editor in its place, after the panel has the row.
    internal static void RefitField(IPropertyEditorContext context, Control row)
    {
        FitField(context, row, isInPlace: true);
        if (row.Parent is PropertyLinkRow links)
        {
            PropertyFieldsPanel.SetSharedRow(links, PropertyFieldsPanel.GetSharedRow(row));
            PropertyFieldsPanel.SetNumbersRow(links, PropertyFieldsPanel.GetNumbersRow(row));
        }
    }

    // A field whose value moves draws how behind its name, and while the pointer is on it the time line above shows its keyframes
    // alone.
    internal static void ShowMovement(PropertyEditor field, PropertyEditorViewModel viewModel)
    {
        if (viewModel.PropertyAdapter is not IAnimatablePropertyAdapter) return;

        field.GetObservable(InputElement.IsPointerOverProperty)
            .Skip(1)
            .Subscribe(isOver => viewModel.GetService<ElementTimeLineViewModel>()?.Point(viewModel, isOver));
        // What has nothing in between, such as a choice, does not move in one way or another.
        if (AnimatorRegistry.HasAnimator(viewModel.PropertyAdapter.PropertyType)) field.NameContent = new MovementButton(viewModel);
    }

    // Most sizes start as one number while theirs are the same. A field shows all of its numbers once they are not, but never
    // while one of them is being edited.
    private static void FitNumbers(Control field, VectorEditorBase editor, PropertyEditorViewModel viewModel)
    {
        viewModel.Own(viewModel.DifferingComponents.Subscribe(components => editor.MixedNumbers = components));
        if (viewModel is not (IConfigureUniformEditor { IsUniformEditorEnabled: { } isOne } and IVectorNumbers numbers)) return;

        editor.IsPoint = !numbers.IsSize;
        int all = (1 << editor.Letters.Length) - 1;
        bool areSame = false;
        // One number cannot say that only the width of several elements is the same.
        viewModel.Own(numbers.AreSame.CombineLatest(viewModel.DifferingComponents).Subscribe(sizes =>
        {
            areSame = sizes.First && ((sizes.Second & all) == 0 || (sizes.Second & all) == all);
            Part();
        }));
        isOne.Value = numbers.StartsAsOne && areSame;
        viewModel.Own(isOne.Skip(1).Subscribe(one =>
        {
            if (one && !areSame) numbers.Unite();
            ShareRow(field, editor, viewModel);
            // Numbers that may not be edited stay as they are.
            Part();
        }));
        // After the edit has been confirmed, which the box does that is about to go.
        editor.GetObservable(InputElement.IsKeyboardFocusWithinProperty).Skip(1).Subscribe(_ => Dispatcher.UIThread.Post(Part));

        void Part()
        {
            if (isOne.Value && !areSame && !editor.IsKeyboardFocusWithin && !viewModel.IsDisposed) isOne.Value = false;
        }
    }

    // Lets the field share a row of the panel with another, as far as its editor can.
    private static void ShareRow(Control field, PropertyEditor editor, IPropertyEditorContext context)
    {
        PropertyFieldsPanel.SetNumbersRow(
            field,
            editor is VectorEditorBase { IsUniformValue: false } numbers
                ? new NumbersRowField(
                    editor.FieldName, string.Join(' ', numbers.Letters), numbers.Letters.Length,
                    context is PropertyEditorViewModel { PropertyAdapter: IAnimatablePropertyAdapter })
                : null);
        PropertyFieldsPanel.SetSharedRow(field, PropertyFieldsPanel.CreateSharedRow(editor, StartsPair(context)));
    }

    private static bool StartsPair(IPropertyEditorContext context)
        => (context as PropertyEditorViewModel)?.PropertyAdapter.GetEngineProperty() is { } property
           && property.GetOwnerObject() is { } owner
           && CombinedEditorAttribute.FindMembers(owner, property) is [var first, ..]
           && ReferenceEquals(first, property);

    // An editor that opens below its name has a margin around that and one behind its menu, which the rows of the element
    // panel do without.
    private static void RemoveInset(Control control)
    {
        if (control is PropertyEditor
            || control.GetLogicalDescendants().OfType<ToggleButton>().FirstOrDefault() is not { } heading)
        {
            return;
        }

        heading.Margin = default;
        foreach (Control part in (heading.Parent as Panel)?.Children ?? [])
            part.MinHeight = 0;
        foreach (PropertyEditorMenu menu in ((heading.Tag as Control)?.GetSelfAndLogicalDescendants() ?? []).OfType<PropertyEditorMenu>())
            menu.Margin = default;
    }

    // A list shows its items in a host with the reorder handle and the delete button, unless the item's control has them.
    private static Control FitListItem(Control control, PropertyEditorSurface surface)
    {
        if (surface != PropertyEditorSurface.ListItem || control is IListItemEditor) return control;

        var host = new ListItemEditorHost();
        host.SetChild(control);
        return host;
    }

    private static void BindState(PropertyEditor editor, PropertyEditorViewModel viewModel)
    {
        editor[!PropertyEditor.IsReadOnlyProperty] = viewModel.CanEdit.Inverse().ToBinding();
        editor.Header = viewModel.Header;
        editor[!PropertyEditor.DescriptionProperty] = viewModel.Description.ToBinding();
        editor[!PropertyEditor.HoverInfoProperty] = viewModel.HoverInfo.ToBinding();
        if (viewModel.PropertyAdapter is IAnimatablePropertyAdapter)
        {
            editor[!PropertyEditor.KeyFrameCountProperty] = viewModel.KeyFrameCount.ToBinding();
            editor[!PropertyEditor.KeyFrameIndexProperty] = viewModel.KeyFrameIndex.ToPropertyBinding(BindingMode.TwoWay);
        }
    }

    private static void ApplyFileFilters(IPropertyEditorContext context, Control control)
    {
        if (context is not PropertyEditorViewModel viewModel) return;

        StorageFileEditor? editor = control as StorageFileEditor
            ?? (control as UserControl)?.FindControl<StorageFileEditor>("FileEditor");
        if (editor == null) return;

        FilePickerFileType[] filters = viewModel.PropertyAdapter.GetAttributes()
            .OfType<FileFilterAttribute>()
            .Select(attribute => new FilePickerFileType(attribute.Name)
            {
                Patterns = attribute.Patterns,
                MimeTypes = attribute.MimeTypes,
                AppleUniformTypeIdentifiers = attribute.AppleUniformTypeIdentifiers
            })
            .ToArray();
        if (filters.Length > 0)
        {
            editor.OpenOptions.FileTypeFilter = filters;
        }
    }
}
