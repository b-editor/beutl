using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using static Beutl.HeadlessUITests.PropertyLinkTestSupport;
using FluentIcon = FluentIcons.Avalonia.Fluent.FluentIcon;

namespace Beutl.HeadlessUITests;

[TestFixture]
[NonParallelizable]
public sealed class SceneInputRowTests
{
    [AvaloniaTest]
    public async Task Choosing_New_Input_creates_and_links_the_input_and_two_undos_restore_it()
    {
        using CrossElementHost host = await CrossElementHost.OpenAsync();
        var (window, editor, sourceElement, source, _, _, _, view) = host;
        sourceElement.Name.Value = "Source";
        editor.HistoryManager.Commit("test setup");
        HeadlessTestHelpers.Settle();
        int count = editor.HistoryManager.UndoCount;

        Control displayed = await ScrollToEditorAsync(view, source.Opacity);
        FAMenuFlyout flyout = OpenMenu(MenuOf(displayed));
        FAMenuFlyoutSubItem submenu = SceneInputMenu(flyout);
        Assert.Multiple(() =>
        {
            Assert.That(submenu.IsVisible, Is.True);
            Assert.That(InputItems(submenu), Is.Empty);
            Assert.That(submenu.Items.OfType<FAMenuFlyoutSeparator>(), Is.Empty);
            Assert.That(NewInputItem(submenu).Text, Is.EqualTo(Strings.NewSceneInput));
        });
        NewInputItem(submenu).RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        flyout.Hide();
        HeadlessTestHelpers.Settle();

        SceneInput input = editor.Scene.Inputs.Single();
        string propertyName = Property.GetLocalizedName(source.Opacity);
        Assert.Multiple(() =>
        {
            Assert.That(input.Name.Value, Is.EqualTo($"Source {propertyName}"));
            Assert.That(input.PropertyNames, Is.EqualTo(new[] { nameof(RectShape.Opacity) }));
            Assert.That(input.Holder.Value, Is.InstanceOf<RectShape>());
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(count + 1));
        });

        Control linkedControl = await ScrollToEditorAsync(view, source.Opacity);
        PropertyEditorMenu linkedMenu = MenuOf(linkedControl);
        FluentIcon icon = linkedMenu
            .GetVisualDescendants()
            .OfType<FluentIcon>()
            .Single(candidate => candidate.Name == "symbolIcon");
        string expectedTip = string.Format(
            CultureInfo.CurrentCulture,
            MessageStrings.LinkedToSceneInput,
            input.Name.Value
        );
        Assert.Multiple(() =>
        {
            Assert.That(icon.Classes.Contains("linked"), Is.True);
            Assert.That(ToolTip.GetTip(linkedMenu) as string, Does.Contain(expectedTip));
        });

        input.Name.Value = "Renamed input";
        HeadlessTestHelpers.Settle();
        Control renamedControl = await ScrollToEditorAsync(view, source.Opacity);
        Assert.That(
            ToolTip.GetTip(MenuOf(renamedControl)) as string,
            Does.Contain(string.Format(CultureInfo.CurrentCulture, MessageStrings.LinkedToSceneInput, "Renamed input"))
        );

        var holder = (RectShape)input.Holder.Value!;
        await TypeNumberAsync(window, (PropertyEditor)renamedControl, "42");
        Assert.That(holder.Opacity.Value, Is.EqualTo(42f));

        Assert.That(editor.HistoryManager.Undo(), Is.True);
        HeadlessTestHelpers.Settle();
        Assert.That(editor.HistoryManager.Undo(), Is.True);
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(editor.Scene.Inputs, Is.Empty);
            Assert.That(source.Opacity.HasExpression, Is.False);
            Assert.That(source.Opacity.Value, Is.EqualTo(100f));
        });
        Control own = await ScrollToEditorAsync(view, source.Opacity);
        Assert.That(((PropertyEditorViewModel)own.DataContext!).LinkedFrom, Is.Null);
    }

    [AvaloniaTest]
    public async Task Another_elements_row_lists_links_and_shares_the_input_and_a_checked_item_does_nothing()
    {
        using CrossElementHost host = await CrossElementHost.OpenAsync();
        var (window, editor, _, source, targetElement, target, _, view) = host;
        SceneInput input = await CreateInputFromRowAsync(editor, view, source.Opacity);

        editor.GetRequiredService<IEditorSelection>().Select(targetElement);
        HeadlessTestHelpers.Settle();
        Control targetControl = await ScrollToEditorAsync(view, target.Opacity);
        FAMenuFlyout flyout = OpenMenu(MenuOf(targetControl));
        FAMenuFlyoutSubItem submenu = SceneInputMenu(flyout);
        FARadioMenuFlyoutItem item = InputItems(submenu).Single();
        Assert.Multiple(() =>
        {
            Assert.That(item.Text, Is.EqualTo(input.Name.Value));
            Assert.That(item.IsChecked, Is.False);
        });
        item.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        flyout.Hide();
        HeadlessTestHelpers.Settle();
        Assert.That(
            ((IReferenceExpression)target.Opacity.Expression!).ObjectId,
            Is.EqualTo(input.Holder.Value!.Id.Value)
        );

        var holder = (RectShape)input.Holder.Value!;
        editor.GetRequiredService<IEditorSelection>().Select(host.SourceElement);
        HeadlessTestHelpers.Settle();
        Control sourceRow = await ScrollToEditorAsync(view, source.Opacity);
        await TypeNumberAsync(window, (PropertyEditor)sourceRow, "36");
        Assert.That(holder.Opacity.Value, Is.EqualTo(36f));

        editor.GetRequiredService<IEditorSelection>().Select(targetElement);
        HeadlessTestHelpers.Settle();
        Control targetRow = await ScrollToEditorAsync(view, target.Opacity);
        await TypeNumberAsync(window, (PropertyEditor)targetRow, "57");
        Assert.Multiple(() =>
        {
            Assert.That(holder.Opacity.Value, Is.EqualTo(57f));
            Assert.That(source.Opacity.Evaluate(new EvaluationContext(MediaTime.Zero)), Is.EqualTo(57f));
            Assert.That(target.Opacity.Evaluate(new EvaluationContext(MediaTime.Zero)), Is.EqualTo(57f));
        });

        targetRow = await ScrollToEditorAsync(view, target.Opacity);
        flyout = OpenMenu(MenuOf(targetRow));
        submenu = SceneInputMenu(flyout);
        item = InputItems(submenu).Single();
        Assert.That(item.IsChecked, Is.True);
        int before = editor.HistoryManager.UndoCount;
        item.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        flyout.Hide();
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before));
            Assert.That(
                ((IReferenceExpression)target.Opacity.Expression!).ObjectId,
                Is.EqualTo(input.Holder.Value!.Id.Value)
            );
        });
    }

    [AvaloniaTest]
    public async Task A_linked_row_hides_the_expression_items_and_Unlink_keeps_the_shown_value()
    {
        using CrossElementHost host = await CrossElementHost.OpenAsync();
        var (_, editor, _, source, _, _, _, view) = host;
        SceneInput input = await CreateInputFromRowAsync(editor, view, source.Opacity);
        var holder = (RectShape)input.Holder.Value!;
        holder.Opacity.Value = 65;
        editor.HistoryManager.Commit("holder value");
        HeadlessTestHelpers.Settle();

        Control displayed = await ScrollToEditorAsync(view, source.Opacity);
        FAMenuFlyout flyout = OpenMenu(MenuOf(displayed));
        FAMenuFlyoutItem edit = flyout
            .Items.OfType<FAMenuFlyoutItem>()
            .Single(item => item.Name == "editExpressionItem");
        FAMenuFlyoutItem remove = flyout
            .Items.OfType<FAMenuFlyoutItem>()
            .Single(item => item.Name == "removeExpressionItem");
        FAMenuFlyoutItem unlink = UnlinkItem(flyout);
        Assert.Multiple(() =>
        {
            Assert.That(edit.IsVisible, Is.False);
            Assert.That(remove.IsVisible, Is.False);
            Assert.That(unlink.IsVisible, Is.True);
        });
        unlink.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        flyout.Hide();
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(source.Opacity.HasExpression, Is.False);
            Assert.That(source.Opacity.Value, Is.EqualTo(65f));
            Assert.That(editor.Scene.Inputs, Does.Contain(input));
        });
        Control own = await ScrollToEditorAsync(view, source.Opacity);
        Assert.That(((PropertyEditorViewModel)own.DataContext!).LinkedFrom, Is.Null);
    }

    [AvaloniaTest]
    public async Task A_joined_row_creates_links_and_unlinks_one_input()
    {
        using CrossElementHost host = await CrossElementHost.OpenAsync();
        var (window, editor, sourceElement, source, targetElement, target, _, view) = host;
        sourceElement.Name.Value = "Source";
        editor.HistoryManager.Commit("test setup");
        HeadlessTestHelpers.Settle();

        Control sizeRow = await ScrollToEditorAsync(view, source.Width);
        Assert.That(sizeRow, Is.InstanceOf<Vector2Editor<float>>());
        FAMenuFlyout flyout = OpenMenu(MenuOf(sizeRow));
        FAMenuFlyoutSubItem submenu = SceneInputMenu(flyout);
        Assert.That(submenu.IsVisible, Is.True);
        NewInputItem(submenu).RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        flyout.Hide();
        HeadlessTestHelpers.Settle();

        SceneInput input = editor.Scene.Inputs.Single();
        var holder = (RectShape)input.Holder.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(input.PropertyNames, Is.EqualTo(new[] { nameof(RectShape.Width), nameof(RectShape.Height) }));
            Assert.That(input.Name.Value, Is.EqualTo($"Source {Strings.Size}"));
        });

        Control linkedSize = await ScrollToEditorAsync(view, source.Width);
        Vector2Editor<float> linkedVector = linkedSize.GetVisualDescendants().OfType<Vector2Editor<float>>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(linkedVector.IsEffectivelyVisible, Is.True, "It stays one row.");
            Assert.That(
                view.GetVisualDescendants().OfType<Vector2Editor<float>>().Count(editor => editor.IsEffectivelyVisible),
                Is.EqualTo(1)
            );
        });
        await TypeComponentAsync(window, linkedVector, "PART_InnerFirstTextBox", "42");
        Assert.That(holder.Width.Value, Is.EqualTo(42f));

        editor.GetRequiredService<IEditorSelection>().Select(targetElement);
        HeadlessTestHelpers.Settle();
        Control targetSize = await ScrollToEditorAsync(view, target.Width);
        Assert.That(targetSize, Is.InstanceOf<Vector2Editor<float>>());
        flyout = OpenMenu(MenuOf(targetSize));
        submenu = SceneInputMenu(flyout);
        FARadioMenuFlyoutItem item = InputItems(submenu).Single();
        Assert.Multiple(() =>
        {
            Assert.That(item.Text, Is.EqualTo(input.Name.Value));
            Assert.That(item.IsChecked, Is.False);
        });
        item.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        flyout.Hide();
        HeadlessTestHelpers.Settle();
        Assert.That(
            ((IReferenceExpression)target.Width.Expression!).ObjectId,
            Is.EqualTo(input.Holder.Value!.Id.Value)
        );

        Control targetLinkedSize = await ScrollToEditorAsync(view, target.Width);
        Vector2Editor<float> targetVector = targetLinkedSize
            .GetVisualDescendants()
            .OfType<Vector2Editor<float>>()
            .Single();
        await TypeComponentAsync(window, targetVector, "PART_InnerFirstTextBox", "55");
        Assert.That(holder.Width.Value, Is.EqualTo(55f));

        editor.GetRequiredService<IEditorSelection>().Select(sourceElement);
        HeadlessTestHelpers.Settle();
        Control opacityRow = await ScrollToEditorAsync(view, source.Opacity);
        flyout = OpenMenu(MenuOf(opacityRow));
        submenu = SceneInputMenu(flyout);
        Assert.That(InputItems(submenu), Is.Empty, "A single number row does not list a joined input.");
        flyout.Hide();
        HeadlessTestHelpers.Settle();

        editor.GetRequiredService<IEditorSelection>().Select(targetElement);
        HeadlessTestHelpers.Settle();
        targetLinkedSize = await ScrollToEditorAsync(view, target.Width);
        flyout = OpenMenu(MenuOf(targetLinkedSize));
        FAMenuFlyoutItem unlink = UnlinkItem(flyout);
        Assert.That(unlink.IsVisible, Is.True);
        unlink.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        flyout.Hide();
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(target.Width.HasExpression, Is.False);
            Assert.That(target.Height.HasExpression, Is.False);
            Assert.That(target.Width.Value, Is.EqualTo(holder.Width.Value));
            Assert.That(target.Height.Value, Is.EqualTo(holder.Height.Value));
            Assert.That(editor.Scene.Inputs, Does.Contain(input));
        });
    }

    [AvaloniaTest]
    public async Task A_joined_row_separates_and_joins_with_the_input_pair()
    {
        using CrossElementHost host = await CrossElementHost.OpenAsync();
        var (_, editor, _, source, targetElement, target, _, view) = host;
        SceneInput input = await CreateInputFromRowAsync(editor, view, source.Width);
        editor.GetRequiredService<IEditorSelection>().Select(targetElement);
        HeadlessTestHelpers.Settle();
        await LinkToInputAsync(view, target.Width, input);

        var holder = (RectShape)input.Holder.Value!;
        PropertyPair holderPair = PropertyPair.Find(holder.Width)!;
        PropertyPair targetPair = PropertyPair.Find(target.Width)!;
        holderPair.SetKeepsSeparated(true);
        await HeadlessTestHelpers.WaitUntilAsync(
            () => targetPair.IsSeparated.Value,
            message: "The joined rows did not separate with the input's pair."
        );
        Assert.That(holderPair.IsSeparated.Value, Is.True);

        Control widthRow = await ScrollToEditorAsync(view, target.Width);
        Control heightRow = await ScrollToEditorAsync(view, target.Height);
        Assert.Multiple(() =>
        {
            Assert.That(widthRow, Is.Not.SameAs(heightRow));
            Assert.That(widthRow.IsEffectivelyVisible, Is.True);
            Assert.That(heightRow.IsEffectivelyVisible, Is.True);
        });

        holderPair.SetKeepsSeparated(false);
        await HeadlessTestHelpers.WaitUntilAsync(
            () => !targetPair.IsSeparated.Value,
            message: "The joined rows did not join with the input's pair."
        );
        Control joinedRow = await ScrollToEditorAsync(view, target.Width);
        Assert.That(
            joinedRow.GetVisualDescendants().OfType<Vector2Editor<float>>().Single().IsEffectivelyVisible,
            Is.True
        );
    }

    [AvaloniaTest]
    public async Task The_new_items_are_disabled_on_a_locked_element_and_hidden_elsewhere()
    {
        using CrossElementHost host = await CrossElementHost.OpenAsync();
        var (_, editor, sourceElement, source, targetElement, _, _, view) = host;
        SceneInput input = await CreateInputFromRowAsync(editor, view, source.Opacity);

        sourceElement.IsLocked.Value = true;
        HeadlessTestHelpers.Settle();
        Control displayed = await ScrollToEditorAsync(view, source.Opacity);
        FAMenuFlyout flyout = OpenMenu(MenuOf(displayed));
        FAMenuFlyoutSubItem submenu = SceneInputMenu(flyout);
        FAMenuFlyoutItem unlink = UnlinkItem(flyout);
        Assert.Multiple(() =>
        {
            Assert.That(submenu.IsVisible, Is.True);
            Assert.That(unlink.IsVisible, Is.True);
            Assert.That(submenu.IsEnabled, Is.False);
            Assert.That(unlink.IsEnabled, Is.False);
        });
        flyout.Hide();
        sourceElement.IsLocked.Value = false;
        HeadlessTestHelpers.Settle();

        IEditorSelection selection = editor.GetRequiredService<IEditorSelection>();
        selection.SelectedElements.Add(targetElement);
        await HeadlessTestHelpers.WaitUntilAsync(
            () => host.Tab.MultipleElements.Value != null,
            message: "The multiple-element view did not open."
        );
        HeadlessTestHelpers.Settle();
        var copy = (RectShape)host.Tab.DisplayedElement.Value!.Objects[0];
        Control copyRow = await ScrollToEditorAsync(view, copy.Opacity);
        var copyModel = (PropertyEditorViewModel)copyRow.DataContext!;
        Assert.That(copyModel.EditsSeveralElements, Is.True);
        flyout = OpenMenu(MenuOf(copyRow));
        submenu = SceneInputMenu(flyout);
        unlink = UnlinkItem(flyout);
        Assert.Multiple(() =>
        {
            Assert.That(submenu.IsVisible, Is.False);
            Assert.That(unlink.IsVisible, Is.False);
        });
        flyout.Hide();
        HeadlessTestHelpers.Settle();

        var holder = (RectShape)input.Holder.Value!;
        var ownModel = new NumberEditorViewModel<float>(
            (IPropertyAdapter<float>)PropertyAdapterFactory.CreateAdapter(holder.Opacity, holder)
        );
        ownModel.Accept(
            new PropertyEditorTestHost.ServiceVisitor(
                (typeof(Scene), editor.Scene),
                (typeof(HistoryManager), editor.HistoryManager)
            )
        );
        var menu = new PropertyEditorMenu { DataContext = ownModel };
        var window = new Window
        {
            Content = menu,
            Width = 320,
            Height = 240,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(2);
            flyout = OpenMenu(menu);
            submenu = SceneInputMenu(flyout);
            unlink = UnlinkItem(flyout);
            Assert.Multiple(() =>
            {
                Assert.That(submenu.IsVisible, Is.False);
                Assert.That(unlink.IsVisible, Is.False);
            });
            flyout.Hide();
        }
        finally
        {
            window.Close();
            ownModel.Dispose();
        }
    }

    [AvaloniaTest]
    public async Task Captures_show_the_scene_input_submenu_and_linked_rows_in_light_and_dark()
    {
        foreach (
            (ThemeVariant theme, string name) in new[] { (ThemeVariant.Light, "light"), (ThemeVariant.Dark, "dark") }
        )
        {
            using PanelHost host = await PanelHost.OpenAsync(theme);
            var (window, editor, element, holder, tab, view) = host;
            await RevealHostTests.UntilSettled(view);

            Control numberControl = await ScrollToEditorAsync(view, holder.Number);
            PropertyEditorMenu menu = MenuOf(numberControl);
            Button button = MenuButtonOf(menu);
            button.ContextFlyout!.ShowAt(button);
            HeadlessTestHelpers.Render(2);
            var flyout = (FAMenuFlyout)button.ContextFlyout;
            FAMenuFlyoutSubItem submenu = SceneInputMenu(flyout);
            Assert.Multiple(() =>
            {
                Assert.That(submenu.IsVisible, Is.True);
                Assert.That(
                    InputItems(submenu).Select(item => item.Text),
                    Is.EqualTo(new[] { "Number A", "Number B" })
                );
            });
            OpenSubmenu(submenu);
            Popup[] popups = [.. window.OpenedPopups.Where(popup => popup.Child is FAMenuFlyoutPresenter)];
            Assert.That(popups, Is.Not.Empty, "The submenu opens.");
            HeadlessCapture.SaveIfRequested(
                popups[^1].Child!,
                nameof(SceneInputRowTests),
                $"{name}-scene-input-submenu"
            );
            flyout.Hide();
            HeadlessTestHelpers.Render(2);

            await RevealHostTests.UntilSettled(view);
            await ScrollToEditorAsync(view, holder.Other);
            PropertyLinkRow numberRow = RowWrapperOf(view, holder.Number);
            PropertyLinkRow sizeRow = RowWrapperOf(view, holder.Width);
            PropertyLinkRow otherRow = RowWrapperOf(view, holder.Other);
            double height = otherRow.Bounds.Height;
            double alignment = otherRow.TranslatePoint(new Point(0, 0), view)!.Value.X;
            Assert.Multiple(() =>
            {
                Assert.That(numberRow.Bounds.Height, Is.EqualTo(height).Within(1));
                Assert.That(sizeRow.Bounds.Height, Is.EqualTo(height).Within(1));
                Assert.That(numberRow.TranslatePoint(new Point(0, 0), view)!.Value.X, Is.EqualTo(alignment).Within(1));
                Assert.That(sizeRow.TranslatePoint(new Point(0, 0), view)!.Value.X, Is.EqualTo(alignment).Within(1));
            });
            HeadlessCapture.SaveIfRequested(window, nameof(SceneInputRowTests), $"{name}-scene-input-rows");
        }
    }

    private static FAMenuFlyoutSubItem SceneInputMenu(FAMenuFlyout menu) =>
        menu.Items.OfType<FAMenuFlyoutSubItem>().Single(item => item.Name == "linkToSceneInputMenu");

    private static FAMenuFlyoutItem UnlinkItem(FAMenuFlyout menu) =>
        menu.Items.OfType<FAMenuFlyoutItem>().Single(item => item.Name == "unlinkSceneInputItem");

    private static FAMenuFlyoutItem NewInputItem(FAMenuFlyoutSubItem submenu) =>
        submenu.Items.OfType<FAMenuFlyoutItem>().Single(item => item.Name == "newSceneInputItem");

    private static IEnumerable<FARadioMenuFlyoutItem> InputItems(FAMenuFlyoutSubItem submenu) =>
        submenu.Items.OfType<FARadioMenuFlyoutItem>();

    private static async Task<SceneInput> CreateInputFromRowAsync(EditViewModel editor, Visual view, IProperty property)
    {
        Control displayed = await ScrollToEditorAsync(view, property);
        FAMenuFlyout flyout = OpenMenu(MenuOf(displayed));
        FAMenuFlyoutSubItem submenu = SceneInputMenu(flyout);
        NewInputItem(submenu).RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        flyout.Hide();
        HeadlessTestHelpers.Settle();
        return editor.Scene.Inputs[^1];
    }

    private static async Task LinkToInputAsync(Visual view, IProperty property, SceneInput input)
    {
        Control displayed = await ScrollToEditorAsync(view, property);
        FAMenuFlyout flyout = OpenMenu(MenuOf(displayed));
        FAMenuFlyoutSubItem submenu = SceneInputMenu(flyout);
        FARadioMenuFlyoutItem item = InputItems(submenu).Single(candidate => ReferenceEquals(candidate.Tag, input));
        item.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        flyout.Hide();
        HeadlessTestHelpers.Settle();
    }

    [SuppressResourceClassGeneration]
    public sealed class SceneInputRowHolder : EngineObject
    {
        public SceneInputRowHolder()
        {
            ScanProperties<SceneInputRowHolder>();
        }

        public IExpressionProperty<float> Number { get; } = Property.CreateAnimatable(10f);

        [CombinedEditor(nameof(Height), Name = nameof(Strings.Size), ResourceType = typeof(Strings))]
        public IExpressionProperty<float> Width { get; } = Property.CreateAnimatable(100f);

        public IExpressionProperty<float> Height { get; } = Property.CreateAnimatable(100f);

        public IExpressionProperty<float> Other { get; } = Property.CreateAnimatable(20f);
    }

    private sealed class PanelHost : IDisposable
    {
        private PanelHost(
            Project project,
            Window window,
            EditViewModel editor,
            Element element,
            SceneInputRowHolder holder,
            ElementPropertyTabViewModel tab,
            ElementPropertyTabView view
        )
        {
            Project = project;
            Window = window;
            Editor = editor;
            Element = element;
            Holder = holder;
            Tab = tab;
            View = view;
        }

        public Project Project { get; }
        public Window Window { get; }
        public EditViewModel Editor { get; }
        public Element Element { get; }
        public SceneInputRowHolder Holder { get; }
        public ElementPropertyTabViewModel Tab { get; }
        public ElementPropertyTabView View { get; }

        public static async Task<PanelHost> OpenAsync(ThemeVariant theme)
        {
            (Project project, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
                "scene-input-rows",
                duration: MediaTime.FromSeconds(6)
            );
            var holder = new SceneInputRowHolder();
            await TestShell.AddElementAsync(editor, () => holder, MediaTime.Zero, MediaTime.FromSeconds(5));
            Element element = scene.Children.Single();
            element.Name.Value = "Element";

            SceneInput numberA = SceneInputOperations.Create(editor.Scene, [holder.Number], MediaTime.Zero);
            SceneInputOperations.Link(numberA, [holder.Number]);
            SceneInput numberB = SceneInputOperations.Create(editor.Scene, [holder.Number], MediaTime.Zero);
            numberA.Name.Value = "Number A";
            numberB.Name.Value = "Number B";
            SceneInput size = SceneInputOperations.Create(editor.Scene, [holder.Width, holder.Height], MediaTime.Zero);
            SceneInputOperations.Link(size, [holder.Width, holder.Height]);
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
                Height = 760,
                RequestedThemeVariant = theme,
            };
            try
            {
                window.Show();
                if (HeadlessCapture.IsRequested)
                    window.SetRenderScaling(1.5);
                HeadlessTestHelpers.Render(3);
                return new PanelHost(project, window, editor, element, holder, tab, view);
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
            out SceneInputRowHolder holder,
            out ElementPropertyTabViewModel tab,
            out ElementPropertyTabView view
        )
        {
            window = Window;
            editor = Editor;
            element = Element;
            holder = Holder;
            tab = Tab;
            view = View;
        }
    }
}
