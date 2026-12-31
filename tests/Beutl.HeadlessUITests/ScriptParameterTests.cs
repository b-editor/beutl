using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.HeadlessUITests;

// The fields for the parameters of a script in the panel of what holds the script.
[TestFixture]
[NonParallelizable]
public sealed class ScriptParameterTests
{
    [AvaloniaTest]
    public async Task A_parameter_is_added_below_the_script_and_named_at_once()
    {
        var drawable = new CSharpScriptDrawable();
        using Host host = await Host.OpenAsync(drawable);
        PropertySectionViewModel[] sections = [.. host.Tab.Items[0].Fields.Sections];
        Assert.That(((FieldsSectionViewModel)sections[1]).Fields.Single(), Is.InstanceOf<ScriptParametersEditorViewModel>(),
            "The parameters are a section of their own, before the placement.");

        host.Add(GraphicsStrings.NumberScriptParameter);
        var parameter = (NumberScriptParameter)drawable.Parameters.Single();
        TextBox name = host.PopupTextBox;
        Assert.Multiple(() =>
        {
            Assert.That(host.Names, Is.EqualTo(new[] { "parameter1" }));
            Assert.That(name.SelectedText, Is.EqualTo("parameter1"), "What is typed takes the place of the name.");
        });

        name.Text = "Radius";
        TopLevel.GetTopLevel(name)!.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        host.Render();
        ((NumberEditorViewModel<float>)host.Field("Radius").DataContext!).SetValue(0, 12);
        Assert.Multiple(() =>
        {
            Assert.That(parameter.Name.Value, Is.EqualTo("Radius"));
            Assert.That(parameter.Value.Value, Is.EqualTo(12));
            Assert.That(host.History.HasPendingOperations, Is.False);
        });
    }

    [AvaloniaTest]
    public async Task The_menu_of_a_field_moves_and_deletes_its_parameter()
    {
        var drawable = new CSharpScriptDrawable
        {
            Parameters =
            {
                new NumberScriptParameter { Name = { Value = "Radius" } },
                new ColorScriptParameter { Name = { Value = "Ink" } },
            },
        };
        using Host host = await Host.OpenAsync(drawable);
        Assert.That(host.MenuItem("Radius", "moveNamedValueUpItem").IsVisible, Is.False, "It is the first one.");

        Host.Click(host.MenuItem("Ink", "moveNamedValueUpItem"));
        host.Render();
        Assert.That(host.Names, Is.EqualTo(new[] { "Ink", "Radius" }));

        Host.Click(host.MenuItem("Ink", "deleteNamedValueItem"));
        host.Render();
        Assert.That(host.Names, Is.EqualTo(new[] { "Radius" }));

        host.History.Undo();
        host.History.Undo();
        host.Render();
        Assert.That(host.Names, Is.EqualTo(new[] { "Radius", "Ink" }));
    }

    [AvaloniaTest]
    public async Task Fields_for_several_elements_reach_the_parameters_with_their_names()
    {
        CSharpScriptEffect first = CreateEffect("Size", "Radius");
        CSharpScriptEffect second = CreateEffect("Radius", "Other");
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("script-parameters-of-several");
        foreach ((CSharpScriptEffect effect, int start) in new[] { (first, 0), (second, 3) })
        {
            var shape = new RectShape { FilterEffect = { Value = effect } };
            await TestShell.AddElementAsync(editor, () => shape, MediaTime.FromSeconds(start), MediaTime.FromSeconds(2));
        }

        var selection = editor.GetRequiredService<IEditorSelection>();
        selection.Select(editor.Scene.Children[0]);
        selection.SelectedElements.Add(editor.Scene.Children[1]);
        using var tab = new ElementPropertyTabViewModel(editor);
        tab.Element.Value = editor.Scene.Children[0];
        HeadlessTestHelpers.Settle();
        var shown = (CSharpScriptEffect)((RectShape)tab.Items.Single().Model).FilterEffect.Value!;
        var fields = (ScriptParametersEditorViewModel)PropertyEditorResolver.CreateContext(
            PropertyAdapterFactory.CreateAdapter(shown.Parameters, shown), [PropertyEditorExtension.Instance], PropertyEditorSurface.Field)!;
        fields.Accept(new ChildVisitor(tab.Items.Single()));

        var radius = (NumberEditorViewModel<float>)fields.Fields.Single();
        Assert.That(radius.Header, Is.EqualTo("Radius"), "Only what every script has is shown.");
        radius.SetValue(0, 12);
        radius.GetRequiredService<INamedValueCommands>().Rename("Width");
        fields.Dispose();
        Assert.Multiple(() =>
        {
            Assert.That(Describe(first), Is.EqualTo(new[] { ("Size", 0f), ("Width", 12f) }));
            Assert.That(Describe(second), Is.EqualTo(new[] { ("Width", 12f), ("Other", 0f) }));
        });

        static CSharpScriptEffect CreateEffect(params string[] names)
        {
            var effect = new CSharpScriptEffect();
            foreach (string name in names)
                effect.Parameters.Add(new NumberScriptParameter { Name = { Value = name } });
            return effect;
        }

        static IEnumerable<(string, float)> Describe(CSharpScriptEffect effect)
            => effect.Parameters.Cast<NumberScriptParameter>().Select(parameter => (parameter.Name.Value, parameter.Value.Value));
    }

    private sealed class Host : IDisposable
    {
        private Host(EditViewModel editor, Element element)
        {
            Editor = editor;
            Tab = new ElementPropertyTabViewModel(editor);
            Tab.Element.Value = element;
            Window = new Window { Content = new ElementPropertyTabView { DataContext = Tab }, Width = 400, Height = 1000 };
            Window.Show();
            Render();
        }

        public EditViewModel Editor { get; }

        public ElementPropertyTabViewModel Tab { get; }

        public Window Window { get; }

        public HistoryManager History => Editor.HistoryManager;

        private ScriptParametersEditor View => Window.GetVisualDescendants().OfType<ScriptParametersEditor>().Single();

        public IEnumerable<string> Names
            => ((ScriptParametersEditorViewModel)View.DataContext!).Fields.Cast<PropertyEditorViewModel>().Select(editor => editor.Header);

        public TextBox PopupTextBox
            => Window.OpenedPopups.Select(popup => popup.Child).OfType<Visual>()
                .SelectMany(popup => popup.GetSelfAndVisualDescendants()).OfType<TextBox>().Single();

        public static async Task<Host> OpenAsync(Drawable drawable)
        {
            await TestReset.ResetShellAsync();
            EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("script-parameters");
            Element element = (await TestShell.AddElementAsync(editor, () => drawable, MediaTime.Zero, MediaTime.FromSeconds(4)))
                .Elements.Single();
            editor.GetRequiredService<IEditorSelection>().Select(element);
            HeadlessTestHelpers.Settle();
            return new Host(editor, element);
        }

        public void Add(string type)
        {
            Button button = View.FindControl<Button>("addButton")!;
            var menu = (FAMenuFlyout)button.Flyout!;
            menu.ShowAt(button);
            Render();
            Click(menu.Items.OfType<FAMenuFlyoutItem>().Single(item => item.Text == type));
            menu.Hide();
            Render();
        }

        public PropertyEditor Field(string name)
            => View.GetVisualDescendants().OfType<PropertyEditor>().First(editor => editor.Header == name);

        public FAMenuFlyoutItem MenuItem(string name, string item)
        {
            PropertyEditor field = Field(name);
            var menu = (FAMenuFlyout)field.ContextFlyout!;
            menu.ShowAt(field);
            Render();
            FAMenuFlyoutItem found = menu.Items.OfType<FAMenuFlyoutItem>().Single(entry => entry.Name == item);
            menu.Hide();
            return found;
        }

        public static void Click(FAMenuFlyoutItem item) => item.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));

        public void Render() => HeadlessTestHelpers.Render(3);

        public void Dispose()
        {
            foreach (Popup popup in Window.OpenedPopups.ToArray())
                popup.Close();
            Window.Close();
            Tab.Dispose();
        }
    }
}
