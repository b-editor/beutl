using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using static Beutl.HeadlessUITests.PropertyEditorTestHost;
using static Beutl.HeadlessUITests.PropertyLinkTestSupport;
using Point = Beutl.Graphics.Point;

namespace Beutl.HeadlessUITests;

// Editing a Puppet pin's linked Position in its row, the way any linked property row is edited.
[TestFixture]
[NonParallelizable]
public sealed class PuppetPinLinkRowTests
{
    [AvaloniaTest]
    public async Task Typing_in_a_linked_pin_row_edits_the_followed_property_and_keeps_the_link()
    {
        using PinLinkHost host = await PinLinkHost.OpenAsync("puppet-pin-link-edit", pinCount: 1);
        var (window, editor, _, _, _, pins, holder, _, view, _) = host;
        PuppetPin pin = pins[0];
        await LinkAsync(view, pin.Position, holder.Position);

        PropertyLinkRow row = RowWrapperOf(view, pin.Position);
        Vector2Editor<float> linkedEditor = (Vector2Editor<float>)DisplayedEditorOf(view, pin.Position);
        var linked = (PropertyEditorViewModel)linkedEditor.DataContext!;
        Assert.Multiple(() =>
        {
            Assert.That(row.PresentedControl, Is.SameAs(linkedEditor));
            Assert.That(row.Editor.IsEffectivelyVisible, Is.False);
            Assert.That(linked.LinkedFrom?.PropertyAdapter.GetEngineProperty(), Is.SameAs(pin.Position));
            Assert.That(linked.PropertyAdapter.GetEngineProperty(), Is.SameAs(holder.Position));
            Assert.That(linkedEditor.EditorStyle, Is.EqualTo(PropertyEditorStyle.ListItem));
        });

        int before = editor.HistoryManager.UndoCount;
        const float next = 0.8f;
        await TypeComponentAsync(
            window,
            linkedEditor,
            "PART_InnerFirstTextBox",
            next.ToString(CultureInfo.CurrentCulture)
        );

        Assert.Multiple(() =>
        {
            Assert.That(holder.Position.Value.X, Is.EqualTo(next).Within(0.0001f));
            Assert.That(holder.Position.Value.Y, Is.EqualTo(0.2f).Within(0.0001f));
            Assert.That(
                pin.Position.Expression?.ExpressionString,
                Is.EqualTo(PropertyPaths.GetPropertyCode(holder, holder.Position)),
                "Editing the linked row leaves the link naming the followed property."
            );
            Assert.That(
                pin.Position.Evaluate(new EvaluationContext(MediaTime.Zero)).X,
                Is.EqualTo(next).Within(0.0001f)
            );
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
        });

        editor.HistoryManager.Undo();
        HeadlessTestHelpers.Settle();
        Assert.That(holder.Position.Value.X, Is.EqualTo(0.1f).Within(0.0001f));
    }

    [AvaloniaTest]
    public async Task A_linked_pin_row_keeps_its_number_decorations_selection_and_menu()
    {
        using PinLinkHost host = await PinLinkHost.OpenAsync("puppet-pin-link-decorations", pinCount: 2);
        var (window, editor, _, _, _, pins, holder, _, view, _) = host;
        PuppetPin pin = pins[0];
        PuppetPin other = pins[1];
        await LinkAsync(view, pin.Position, holder.Position);

        PropertyLinkRow row = RowWrapperOf(view, pin.Position);
        Vector2Editor<float> linkedEditor = (Vector2Editor<float>)DisplayedEditorOf(view, pin.Position);
        PropertyEditorMenu menu = MenuOf(linkedEditor);
        var pinRow = row.GetVisualAncestors().OfType<PuppetPinItemEditor>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(linkedEditor.Header, Is.EqualTo("1"));
            Assert.That(AutomationProperties.GetName(linkedEditor), Is.EqualTo($"{GraphicsStrings.Puppet_Pin} 1"));
            Assert.That(linkedEditor.Classes.Contains("numbered-list-item"), Is.True);
            Assert.That(linkedEditor.ReorderHandle, Is.Not.Null);
            Assert.That(pinRow.ReorderHandle, Is.SameAs(linkedEditor.ReorderHandle));
            Assert.That(menu.EditComponentsInFlyout, Is.True);
            Assert.That(menu.DataContext, Is.SameAs(linkedEditor.DataContext));
            Assert.That(
                ((PropertyEditorViewModel)menu.DataContext!).LinkedFrom?.PropertyAdapter.GetEngineProperty(),
                Is.SameAs(pin.Position)
            );
        });

        FAMenuFlyout flyout = OpenMenu(menu);
        FAMenuFlyoutItem removeExpression = flyout
            .Items.OfType<FAMenuFlyoutItem>()
            .Single(item => item.Name == "removeExpressionItem");
        FAMenuFlyoutItem linkToAnother = flyout
            .Items.OfType<FAMenuFlyoutItem>()
            .Single(item => item.Name == "linkToAnotherPropertyItem");
        Assert.Multiple(() =>
        {
            Assert.That(removeExpression.IsVisible, Is.True);
            Assert.That(removeExpression.IsEnabled, Is.True);
            Assert.That(linkToAnother.IsVisible, Is.True);
        });
        flyout.Hide();
        HeadlessTestHelpers.Render(2);

        TextBox xBox = linkedEditor
            .GetVisualDescendants()
            .OfType<TextBox>()
            .Single(box => box.Name == "PART_InnerFirstTextBox");
        xBox.Focus();
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(editor.Player.SelectedPuppetPin.Value, Is.SameAs(pin));
            Assert.That(linkedEditor.Classes.Contains("selected"), Is.True);
        });

        Control otherEditor = await ScrollToEditorAsync(view, other.Position);
        HeadlessTestHelpers.Click(otherEditor);
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(editor.Player.SelectedPuppetPin.Value, Is.SameAs(other));
            Assert.That(linkedEditor.Classes.Contains("selected"), Is.False);
            Assert.That(otherEditor.Classes.Contains("selected"), Is.True);
        });

        Control linkedAgain = await ScrollToEditorAsync(view, pin.Position);
        HeadlessTestHelpers.Click(linkedAgain);
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(editor.Player.SelectedPuppetPin.Value, Is.SameAs(pin));
            Assert.That(linkedEditor.Classes.Contains("selected"), Is.True);
            Assert.That(otherEditor.Classes.Contains("selected"), Is.False);
        });
    }

    [AvaloniaTest]
    public async Task Unlinking_a_linked_pin_restores_its_own_editor_without_doubling_handlers()
    {
        using PinLinkHost host = await PinLinkHost.OpenAsync("puppet-pin-link-unlink", pinCount: 2);
        var (window, editor, _, _, effect, pins, holder, _, view, _) = host;
        PuppetPin pin = pins[0];
        PuppetPin other = pins[1];

        PropertyLinkRow row = RowWrapperOf(view, pin.Position);
        var ownEditor = (PropertyEditor)row.Editor;
        var ownModel = (PropertyEditorViewModel)ownEditor.DataContext!;
        var pinRow = row.GetVisualAncestors().OfType<PuppetPinItemEditor>().Single();
        await LinkAsync(view, pin.Position, holder.Position);

        Vector2Editor<float> firstLinked = (Vector2Editor<float>)DisplayedEditorOf(view, pin.Position);
        var firstModel = (PropertyEditorViewModel)firstLinked.DataContext!;
        HeadlessTestHelpers.Click(firstLinked);
        HeadlessTestHelpers.Settle();
        Assert.That(editor.Player.SelectedPuppetPin.Value, Is.SameAs(pin));
        await UnlinkViaMenuAsync(firstLinked);

        Assert.Multiple(() =>
        {
            Assert.That(pin.Position.Expression, Is.Null);
            Assert.That(firstModel.IsDisposed, Is.True);
            Assert.That(row.PresentedControl, Is.SameAs(ownEditor));
            Assert.That(ownEditor.IsEffectivelyVisible, Is.True);
            Assert.That(ownModel.LinkedFrom, Is.Null);
            Assert.That(ownEditor.Header, Is.EqualTo("1"));
            Assert.That(AutomationProperties.GetName(ownEditor), Is.EqualTo($"{GraphicsStrings.Puppet_Pin} 1"));
            Assert.That(ownEditor.Classes.Contains("numbered-list-item"), Is.True);
            Assert.That(ownEditor.Classes.Contains("selected"), Is.True);
            Assert.That(ownEditor.ReorderHandle, Is.Not.Null);
            Assert.That(pinRow.ReorderHandle, Is.SameAs(ownEditor.ReorderHandle));
            Assert.That(MenuOf(ownEditor), Is.InstanceOf<PropertyEditorMenu>());
        });

        await LinkAsync(view, pin.Position, holder.Position);
        Vector2Editor<float> secondLinked = (Vector2Editor<float>)DisplayedEditorOf(view, pin.Position);
        Assert.Multiple(() =>
        {
            Assert.That(secondLinked, Is.Not.SameAs(firstLinked));
            Assert.That(secondLinked.Header, Is.EqualTo("1"));
            Assert.That(AutomationProperties.GetName(secondLinked), Is.EqualTo($"{GraphicsStrings.Puppet_Pin} 1"));
            Assert.That(secondLinked.Classes.Contains("numbered-list-item"), Is.True);
            Assert.That(secondLinked.Classes.Contains("selected"), Is.True);
            Assert.That(secondLinked.ReorderHandle, Is.Not.Null);
            Assert.That(pinRow.ReorderHandle, Is.SameAs(secondLinked.ReorderHandle));
        });

        await UnlinkViaMenuAsync(secondLinked);
        Assert.Multiple(() =>
        {
            Assert.That(pin.Position.Expression, Is.Null);
            Assert.That(row.PresentedControl, Is.SameAs(ownEditor));
            Assert.That(ownEditor.IsEffectivelyVisible, Is.True);
            Assert.That(ownEditor.Header, Is.EqualTo("1"));
            Assert.That(ownEditor.Classes.Contains("numbered-list-item"), Is.True);
            Assert.That(ownEditor.Classes.Contains("selected"), Is.True);
            Assert.That(pinRow.ReorderHandle, Is.SameAs(ownEditor.ReorderHandle));
        });

        int deleteRequests = 0;
        pinRow.DeleteRequested += (_, _) => deleteRequests++;
        Button deleteButton = ownEditor
            .GetVisualDescendants()
            .OfType<Button>()
            .First(button => button.Name == "PART_DeleteButton");
        int beforeDelete = editor.HistoryManager.UndoCount;
        deleteButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(deleteRequests, Is.EqualTo(1), "The pin row's delete handler is attached once.");
            Assert.That(effect.Pins, Is.EqualTo(new[] { other }));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(beforeDelete + 1));
        });
    }

    [AvaloniaTest]
    public async Task Reordering_and_deleting_a_linked_pin_updates_the_number_shown()
    {
        using PinLinkHost host = await PinLinkHost.OpenAsync("puppet-pin-link-number", pinCount: 2);
        var (window, editor, _, _, effect, pins, holder, _, view, pinsEditor) = host;
        PuppetPin pin = pins[0];
        PuppetPin other = pins[1];
        await LinkAsync(view, pin.Position, holder.Position);

        Vector2Editor<float> linkedEditor = (Vector2Editor<float>)DisplayedEditorOf(view, pin.Position);
        var beforeMoveModel = (PropertyEditorViewModel)linkedEditor.DataContext!;
        Assert.Multiple(() =>
        {
            Assert.That(linkedEditor.Header, Is.EqualTo("1"));
            Assert.That(AutomationProperties.GetName(linkedEditor), Is.EqualTo($"{GraphicsStrings.Puppet_Pin} 1"));
        });

        var list = (ListEditorViewModel<PuppetPin>)pinsEditor.DataContext!;
        int beforeMove = editor.HistoryManager.UndoCount;
        list.MoveItem(0, 1);
        await HeadlessTestHelpers.WaitUntilAsync(
            () =>
            {
                HeadlessTestHelpers.Render(2);
                return effect.Pins[0] == other
                    && RowWrapperOf(view, pin.Position).PresentedControl is Vector2Editor<float> moved
                    && moved.Header == "2";
            },
            message: "Reordering should move the linked pin's number to 2."
        );

        PropertyLinkRow pinRow = RowWrapperOf(view, pin.Position);
        var movedEditor = (Vector2Editor<float>)pinRow.PresentedControl;
        var pinRowOwner = pinRow.GetVisualAncestors().OfType<PuppetPinItemEditor>().Single();
        Control remainingEditor = DisplayedEditorOf(view, other.Position);
        Assert.Multiple(() =>
        {
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(beforeMove + 1));
            Assert.That(beforeMoveModel.IsDisposed, Is.True, "The row of the moved pin is disposed.");
            Assert.That(AutomationProperties.GetName(movedEditor), Is.EqualTo($"{GraphicsStrings.Puppet_Pin} 2"));
            Assert.That(movedEditor.Classes.Contains("numbered-list-item"), Is.True);
            Assert.That(movedEditor.ReorderHandle, Is.Not.Null);
            Assert.That(pinRowOwner.ReorderHandle, Is.SameAs(movedEditor.ReorderHandle));
            Assert.That(((PropertyEditor)remainingEditor).Header, Is.EqualTo("1"));
        });

        Button deleteButton = movedEditor
            .GetVisualDescendants()
            .OfType<Button>()
            .First(button => button.Name == "PART_DeleteButton");
        int beforeDelete = editor.HistoryManager.UndoCount;
        deleteButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await HeadlessTestHelpers.WaitUntilAsync(
            () =>
            {
                HeadlessTestHelpers.Render(2);
                return effect.Pins.Count == 1 && effect.Pins[0] == other;
            },
            message: "The linked pin's delete button should remove it."
        );

        Control lastEditor = DisplayedEditorOf(view, other.Position);
        Assert.Multiple(() =>
        {
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(beforeDelete + 1));
            Assert.That(((PropertyEditor)lastEditor).Header, Is.EqualTo("1"));
            Assert.That(AutomationProperties.GetName(lastEditor), Is.EqualTo($"{GraphicsStrings.Puppet_Pin} 1"));
        });
    }

    [AvaloniaTest]
    public void Non_PropertyEditor_linked_host_forwards_reorder_handle_and_delete_request()
    {
        var host = new ListItemEditorHost();
        var pinRow = new PuppetPinItemEditor();
        var window = new Window
        {
            Content = pinRow,
            Width = 400,
            Height = 200,
            RequestedThemeVariant = ThemeVariant.Light,
        };
        try
        {
            window.Show();
            pinRow.Content = host;
            HeadlessTestHelpers.Render(2);

            int deleteRequests = 0;
            pinRow.DeleteRequested += (_, _) => deleteRequests++;
            pinRow.AttachPresented(host, null, null);

            Assert.Multiple(() =>
            {
                Assert.That(pinRow.ReorderHandle, Is.Not.Null);
                Assert.That(pinRow.ReorderHandle, Is.SameAs(host.ReorderHandle));
            });

            Button deleteButton = host.GetVisualDescendants().OfType<Button>().Single();
            deleteButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(deleteRequests, Is.EqualTo(1));

            pinRow.AttachPresented(new Border(), null, null);
            Assert.That(pinRow.ReorderHandle, Is.Null);
            deleteButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(deleteRequests, Is.EqualTo(1));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Non_PropertyEditor_linked_host_keeps_pin_number_selection_and_delete()
    {
        using PinLinkHost linkHost = await PinLinkHost.OpenAsync("puppet-pin-host-path", pinCount: 2);
        var (window, editor, _, _, effect, pins, holder, _, view, pinsEditor) = linkHost;
        PuppetPin pin = pins[0];
        PropertyLinkRow row = RowWrapperOf(view, pin.Position);
        var pinRow = row.GetVisualAncestors().OfType<PuppetPinItemEditor>().Single();
        var model = (PuppetPinItemViewModel)pinRow.DataContext!;
        var host = new ListItemEditorHost();
        var child = new TextBox { Name = "PART_Child", Height = 24 };
        host.SetChild(child);
        var outside = new Button { Content = "outside", Height = 24 };
        var panel = new StackPanel { Children = { host, outside } };
        var hostWindow = new Window
        {
            Content = panel,
            Width = 400,
            Height = 200,
            RequestedThemeVariant = ThemeVariant.Light,
        };
        try
        {
            hostWindow.Show();
            HeadlessTestHelpers.Render(2);
            pinRow.AttachPresented(host, model, pin);
            HeadlessTestHelpers.Render(2);

            Assert.Multiple(() =>
            {
                Assert.That(host.Header, Is.EqualTo("1"));
                Assert.That(AutomationProperties.GetName(host), Is.EqualTo($"{GraphicsStrings.Puppet_Pin} 1"));
                Assert.That(host.Classes.Contains("numbered-list-item"), Is.True);
                Assert.That(pinRow.ReorderHandle, Is.Not.Null);
                Assert.That(pinRow.ReorderHandle, Is.SameAs(host.ReorderHandle));
            });

            editor.Player.SelectedPuppetPin.Value = null;
            HeadlessTestHelpers.Click(child);
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(editor.Player.SelectedPuppetPin.Value, Is.SameAs(pin));
                Assert.That(host.Classes.Contains("selected"), Is.True);
            });

            outside.Focus();
            HeadlessTestHelpers.Settle();
            editor.Player.SelectedPuppetPin.Value = null;
            HeadlessTestHelpers.Settle();
            Assert.That(host.Classes.Contains("selected"), Is.False);

            child.Focus();
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(editor.Player.SelectedPuppetPin.Value, Is.SameAs(pin));
                Assert.That(host.Classes.Contains("selected"), Is.True);
            });

            int deleteRequests = 0;
            pinRow.DeleteRequested += (_, _) => deleteRequests++;
            // The text box may bring buttons of its own scroll bars.
            Button deleteButton = host.GetVisualDescendants()
                .OfType<Button>()
                .Single(button => button is not RepeatButton);
            deleteButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Multiple(() =>
            {
                Assert.That(deleteRequests, Is.EqualTo(1));
            });
        }
        finally
        {
            hostWindow.Close();
        }
    }

    [AvaloniaTest]
    public async Task Direct_linked_list_item_editor_gets_pin_header_and_reorder_handle_updates()
    {
        using PinLinkHost linkHost = await PinLinkHost.OpenAsync("puppet-pin-direct-header", pinCount: 1);
        var (window, editor, _, _, effect, pins, holder, _, view, pinsEditor) = linkHost;
        PuppetPin pin = pins[0];
        PropertyLinkRow row = RowWrapperOf(view, pin.Position);
        var pinRow = row.GetVisualAncestors().OfType<PuppetPinItemEditor>().Single();
        var model = (PuppetPinItemViewModel)pinRow.DataContext!;
        var editorControl = new CustomListItemEditor();

        pinRow.AttachPresented(editorControl, model, pin);

        Assert.Multiple(() =>
        {
            Assert.That(editorControl.Header, Is.EqualTo("1"));
            Assert.That(AutomationProperties.GetName(editorControl), Is.EqualTo($"{GraphicsStrings.Puppet_Pin} 1"));
            Assert.That(editorControl.Classes.Contains("numbered-list-item"), Is.True);
            Assert.That(pinRow.ReorderHandle, Is.Null);
        });

        var handle = new Border();
        editorControl.ReorderHandle = handle;
        Assert.That(pinRow.ReorderHandle, Is.SameAs(handle));

        pinRow.AttachPresented(new Border(), null, null);

        Assert.Multiple(() =>
        {
            Assert.That(editorControl.Header, Is.Null);
            Assert.That(editorControl.Classes.Contains("numbered-list-item"), Is.False);
            Assert.That(pinRow.ReorderHandle, Is.Null);
        });
    }

    [AvaloniaTest]
    public void List_item_editor_host_preserves_non_editor_headers_and_optional_menu_content()
    {
        var host = new ListItemEditorHost();
        host.SetChild(new Border { Height = 24 });
        var context = new HeaderContext { Header = "Custom header" };
        host.DataContext = context;
        Assert.That(host.Header, Is.EqualTo("Custom header"));

        context.Header = "Updated header";
        Assert.That(host.Header, Is.EqualTo("Updated header"));

        host.Header = "Pin number";
        Assert.That(host.Header, Is.EqualTo("Pin number"));
        host.Header = null;
        Assert.That(host.Header, Is.EqualTo("Updated header"));

        var numericHost = new ListItemEditorHost();
        numericHost.DataContext = new IntegerHeaderContext { Header = 42 };
        Assert.That(numericHost.Header, Is.EqualTo("42"));

        var menu = new Border();
        host.MenuContent = menu;
        var window = new Window
        {
            Content = host,
            Width = 400,
            Height = 200,
            RequestedThemeVariant = ThemeVariant.Light,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(2);
            Assert.That(
                window
                    .GetVisualDescendants()
                    .OfType<ContentPresenter>()
                    .Any(presenter => ReferenceEquals(presenter.Content, menu)),
                Is.True
            );
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task UnlinkViaMenuAsync(PropertyEditor editor)
    {
        PropertyEditorMenu menu = MenuOf(editor);
        FAMenuFlyout flyout = OpenMenu(menu);
        FAMenuFlyoutItem removeExpression = flyout
            .Items.OfType<FAMenuFlyoutItem>()
            .Single(item => item.Name == "removeExpressionItem");
        Assert.That(removeExpression.IsVisible, Is.True);
        Assert.That(removeExpression.IsEnabled, Is.True);
        removeExpression.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        flyout.Hide();
        HeadlessTestHelpers.Settle();
    }

    [SuppressResourceClassGeneration]
    public sealed class PointHolder : EngineObject
    {
        public PointHolder()
        {
            ScanProperties<PointHolder>();
        }

        public IExpressionProperty<Point> Position { get; } = Property.CreateAnimatable<Point>();
    }

    private sealed class HeaderContext : INotifyPropertyChanged
    {
        private string? _header;

        public string? Header
        {
            get => _header;
            set
            {
                _header = value;
                RaiseHeaderChanged();
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public void RaiseHeaderChanged() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Header)));
    }

    private sealed class IntegerHeaderContext
    {
        public int Header { get; set; }
    }

    private sealed class CustomListItemEditor : Border, IListItemEditor, IListItemEditorHeader
    {
        private Control? _reorderHandle;
        private PropertyChangedEventHandler? _propertyChanged;

        public Control? ReorderHandle
        {
            get => _reorderHandle;
            set
            {
                _reorderHandle = value;
                _propertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ReorderHandle)));
            }
        }

        public string? Header { get; set; }

        event PropertyChangedEventHandler? INotifyPropertyChanged.PropertyChanged
        {
            add => _propertyChanged += value;
            remove => _propertyChanged -= value;
        }

        public event EventHandler? DeleteRequested;

        public void RaiseDelete() => DeleteRequested?.Invoke(this, EventArgs.Empty);
    }

    private sealed class PinLinkHost : IDisposable
    {
        private PinLinkHost(
            Project project,
            Window window,
            EditViewModel editor,
            Element element,
            RectShape shape,
            Puppet effect,
            PuppetPin[] pins,
            PointHolder holder,
            ElementPropertyTabViewModel tab,
            ElementPropertyTabView view,
            PuppetPinsEditor pinsEditor
        )
        {
            Project = project;
            Window = window;
            Editor = editor;
            Element = element;
            Shape = shape;
            Effect = effect;
            Pins = pins;
            Holder = holder;
            Tab = tab;
            View = view;
            PinsEditor = pinsEditor;
        }

        public Project Project { get; }
        public Window Window { get; }
        public EditViewModel Editor { get; }
        public Element Element { get; }
        public RectShape Shape { get; }
        public Puppet Effect { get; }
        public PuppetPin[] Pins { get; }
        public PointHolder Holder { get; }
        public ElementPropertyTabViewModel Tab { get; }
        public ElementPropertyTabView View { get; }
        public PuppetPinsEditor PinsEditor { get; }

        public static async Task<PinLinkHost> OpenAsync(string name, int pinCount)
        {
            (Project project, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(name);
            var effect = new Puppet();
            Point[] positions = [new(0.2f, 0.5f), new(0.7f, 0.4f)];
            var pins = new PuppetPin[pinCount];
            for (int i = 0; i < pinCount; i++)
            {
                Point position = positions[i];
                pins[i] = new PuppetPin { RestPosition = { Value = position }, Position = { Value = position } };
                effect.Pins.Add(pins[i]);
            }

            var shape = new RectShape { Width = { Value = 320 }, Height = { Value = 200 } };
            ((FilterEffectGroup)shape.FilterEffect.Value!).Children.Add(effect);
            var holder = new PointHolder { Position = { Value = new Point(0.1f, 0.2f) } };
            await TestShell.AddElementAsync(editor, () => shape, MediaTime.Zero, MediaTime.FromSeconds(4));
            Element element = scene.Children.Single();
            element.AddObject(holder);
            editor.HistoryManager.Commit("test setup");
            HeadlessTestHelpers.Settle();
            editor.GetRequiredService<IEditorSelection>().Select(element);
            HeadlessTestHelpers.Settle();

            var tab = new ElementPropertyTabViewModel(editor) { ShowsAllProperties = { Value = true } };
            tab.Element.Value = element;
            var view = new ElementPropertyTabView { DataContext = tab };
            var window = new Window
            {
                Content = view,
                Width = 720,
                Height = 900,
                RequestedThemeVariant = ThemeVariant.Light,
            };
            try
            {
                window.Show();
                HeadlessTestHelpers.Render(3);
                FilterEffectEditorViewModel group = tab
                    .Items.SelectMany(item => Flatten(item.Properties, includeGroups: false))
                    .OfType<FilterEffectEditorViewModel>()
                    .Single(item => ReferenceEquals(item.Value.Value, shape.FilterEffect.Value));
                group.IsExpanded.Value = true;
                PuppetPinsEditor? pinsEditor = null;
                await HeadlessTestHelpers.WaitUntilAsync(
                    () =>
                    {
                        HeadlessTestHelpers.Render(2);
                        FilterEffectListItemEditor? row = window
                            .GetVisualDescendants()
                            .OfType<FilterEffectListItemEditor>()
                            .FirstOrDefault(item =>
                                item.DataContext is FilterEffectEditorViewModel vm
                                && ReferenceEquals(vm.Value.Value, effect)
                            );
                        if (row?.DataContext is not FilterEffectEditorViewModel effectEditor)
                            return false;

                        effectEditor.IsExpanded.Value = true;
                        pinsEditor = row.GetVisualDescendants().OfType<PuppetPinsEditor>().FirstOrDefault();
                        return pinsEditor is not null
                            && pinsEditor.GetVisualDescendants().OfType<PuppetPinItemEditor>().Count() == pinCount
                            && pinsEditor
                                .GetVisualDescendants()
                                .OfType<Vector2Editor<float>>()
                                .Count(editor => editor.IsEffectivelyVisible) == pinCount;
                    },
                    message: $"The Puppet effect's {pinCount} pin rows should be shown."
                );
                return new(project, window, editor, element, shape, effect, pins, holder, tab, view, pinsEditor!);
            }
            catch
            {
                window.Close();
                tab.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            Window.Close();
            Tab.Dispose();
        }

        public void Deconstruct(
            out Window window,
            out EditViewModel editor,
            out Element element,
            out RectShape shape,
            out Puppet effect,
            out PuppetPin[] pins,
            out PointHolder holder,
            out ElementPropertyTabViewModel tab,
            out ElementPropertyTabView view,
            out PuppetPinsEditor pinsEditor
        )
        {
            window = Window;
            editor = Editor;
            element = Element;
            shape = Shape;
            effect = Effect;
            pins = Pins;
            holder = Holder;
            tab = Tab;
            view = View;
            pinsEditor = PinsEditor;
        }
    }
}
