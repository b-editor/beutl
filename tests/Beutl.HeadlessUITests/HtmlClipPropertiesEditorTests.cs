using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Api.Services;
using Beutl.Composition;
using Beutl.Controls.PropertyEditors;
using Beutl.Controls.Styling.Themes;
using Beutl.Editor;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.HtmlClipProperties;
using Beutl.Editor.Components.HtmlClipProperties.ViewModels;
using Beutl.Editor.Components.HtmlClipProperties.Views;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Observers;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Html;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Beutl.Services.StartupTasks;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using static Beutl.HeadlessUITests.PropertyEditorTestHost;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class HtmlClipPropertiesEditorTests
{
    private string _directory = null!;

    private static PropertyEditorExtension[] Extensions => LoadPrimitiveExtensionTask.PrimitiveExtensions
        .OfType<PropertyEditorExtension>().ToArray();

    [SetUp]
    public void SetUp()
    {
        _directory = Directory.CreateTempSubdirectory("html-clip-props-").FullName;
        WritePage(
            "sample",
            """[{"id":"title","type":"string","label":"Heading Title","default":"Hello World"},{"id":"size","type":"number","label":"Font Size","default":48},{"id":"accent","type":"color","label":"Accent Color","default":"#ff8800"},{"id":"visible","type":"boolean","label":"Show Badge","default":true}]""");
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, recursive: true);

    private string WritePage(string name, string declarations)
    {
        string folder = Path.Combine(_directory, name);
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, "index.html");
        File.WriteAllText(path, $"<!doctype html>\n<html data-composition-variables='{declarations}'>\n<body></body>\n</html>\n");
        return path;
    }

    private sealed class EditorHost : IDisposable
    {
        private readonly CoreObjectOperationObserver _observer;
        private readonly IDisposable _historySubscription;
        private readonly ControlHost _windowHost;

        public EditorHost(HtmlClip clip, double width = 360, double height = 760)
        {
            Clip = clip;
            var sequence = new OperationSequenceGenerator();
            History = new HistoryManager(sequence);
            _observer = new CoreObjectOperationObserver(null, clip, sequence);
            _historySubscription = History.Subscribe(_observer);

            IReadOnlyList<IPropertyAdapter> allAdapters = PropertyAdapterFactory.CreateAdapters(clip);
            var contexts = new List<IPropertyEditorContext>();
            PropertyEditorResolver.CreateContexts(
                [.. allAdapters],
                Extensions,
                PropertyEditorSurface.Panel,
                contexts.Add);
            Contexts = contexts;

            ViewModel = contexts.OfType<HtmlClipPropertiesViewModel>().Single();
            var services = new ServiceVisitor(
                (typeof(HistoryManager), History),
                (typeof(IPropertyEditorFactory), new PropertyEditorFactoryAdapter(TestShell.Extensions)),
                (typeof(ExtensionProvider), TestShell.Extensions));
            foreach (IPropertyEditorContext ctx in contexts)
            {
                ctx.Accept(services);
            }

            Editor = new HtmlClipPropertiesEditor { DataContext = ViewModel };
            Window = new Window
            {
                Width = width,
                Height = height,
                Content = new ScrollViewer
                {
                    Content = new Border
                    {
                        Padding = new Avalonia.Thickness(4),
                        Child = Editor,
                    }
                }
            };
            _windowHost = new ControlHost(Window);
            HeadlessTestHelpers.Render(3);
        }

        public HtmlClip Clip { get; }

        public HistoryManager History { get; }

        public IReadOnlyList<IPropertyEditorContext> Contexts { get; }

        public HtmlClipPropertiesViewModel ViewModel { get; }

        public HtmlClipPropertiesEditor Editor { get; }

        public Window Window { get; }

        public void Dispose()
        {
            _windowHost.Dispose();
            foreach (IPropertyEditorContext ctx in Contexts)
            {
                ctx.Dispose();
            }
            _historySubscription.Dispose();
            _observer.Dispose();
            History.Dispose();
        }
    }

    [AvaloniaTest]
    public void Extension_matches_HtmlClip_properties_and_leaves_Drawable_properties_intact()
    {
        var clip = new HtmlClip();
        using var host = new EditorHost(clip);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(host.Contexts[0], Is.InstanceOf<HtmlClipPropertiesViewModel>());
            Assert.That(host.ViewModel.SourceEditor.Value, Is.Not.Null);
            Assert.That(host.ViewModel.SizeEditor.Value, Is.Not.Null);
            Assert.That(host.Contexts.Count, Is.GreaterThan(1), "Inherited Drawable editors should follow.");
            Assert.That(host.ViewModel.IsVariablesExpanded.Value, Is.True);
        }
    }

    [AvaloniaTest]
    public void Declared_variables_display_labels_in_single_rows_and_reset_to_declared_defaults()
    {
        string path = Path.Combine(_directory, "sample", "index.html");
        var clip = new HtmlClip { Source = { Value = HtmlSource.Open(path) } };
        clip.SyncVariables(HtmlVariableDeclaration.ReadFile(path));

        using var host = new EditorHost(clip);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(host.ViewModel.Variables, Has.Count.EqualTo(4));
            Assert.That(host.ViewModel.Variables.All(v => v.IsDeclared), Is.True);
            Assert.That(
                host.ViewModel.Variables.Select(v => v.DisplayHeader),
                Is.EqualTo(new[] { "Heading Title", "Font Size", "Accent Color", "Show Badge" }));
            Assert.That(
                host.ViewModel.Variables.Select(v => v.Editor!.Header),
                Is.EqualTo(new[] { "Heading Title", "Font Size", "Accent Color", "Show Badge" }));
        }

        // Modify the number variable and reset it; it should return to the declared default (48), not 0.
        var sizeVar = (HtmlNumberVariable)clip.Variables.Single(v => v.Name.Value == "size");
        sizeVar.Value.Value = 120f;
        HtmlVariableItemViewModel sizeItem = host.ViewModel.Variables.Single(v => v.Name == "size");
        sizeItem.Editor!.Reset();

        Assert.That(sizeVar.Value.Value, Is.EqualTo(48f));
    }

    [AvaloniaTest]
    public void Declared_variables_cannot_be_renamed_or_deleted_while_custom_variables_can()
    {
        string path = Path.Combine(_directory, "sample", "index.html");
        var clip = new HtmlClip { Source = { Value = HtmlSource.Open(path) } };
        clip.SyncVariables(HtmlVariableDeclaration.ReadFile(path));

        using var host = new EditorHost(clip);

        HtmlVariableItemViewModel declaredItem = host.ViewModel.Variables[0];
        Assert.That(declaredItem.IsDeclared, Is.True);
        Assert.That(declaredItem.CanRename, Is.False);
        Assert.That(declaredItem.CanDelete, Is.False);

        // Add a custom variable
        HtmlVariable? added = host.ViewModel.AddVariable(typeof(HtmlNumberVariable));
        HeadlessTestHelpers.Render(2);

        HtmlVariableItemViewModel customItem = host.ViewModel.Variables.Single(v => !v.IsDeclared);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(added, Is.InstanceOf<HtmlNumberVariable>());
            Assert.That(host.ViewModel.Variables, Has.Count.EqualTo(5));
            Assert.That(customItem.Name, Is.EqualTo("variable1"));
            Assert.That(customItem.CanRename, Is.True);
            Assert.That(customItem.CanDelete, Is.True);
            Assert.That(host.History.UndoCount, Is.EqualTo(1));
        }

        // Verify PropertyEditorMenu shows Rename & Delete for custom variable and hides them for declared variable
        HtmlVariableItemView[] itemViews = [.. host.Editor.GetVisualDescendants().OfType<HtmlVariableItemView>()];
        HtmlVariableItemView declaredView = itemViews.First(v => ReferenceEquals(v.DataContext, declaredItem));
        HtmlVariableItemView customView = itemViews.First(v => ReferenceEquals(v.DataContext, customItem));

        PropertyEditorMenu declaredMenu = declaredView.GetVisualDescendants().OfType<PropertyEditorMenu>().Single();
        PropertyEditorMenu customMenu = customView.GetVisualDescendants().OfType<PropertyEditorMenu>().Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(declaredMenu.FindMenuItem("renameHtmlVariableItem")?.IsVisible, Is.False);
            Assert.That(declaredMenu.FindMenuItem("deleteHtmlVariableItem")?.IsVisible, Is.False);
            Assert.That(customMenu.FindMenuItem("renameHtmlVariableItem")?.IsVisible, Is.True);
            Assert.That(customMenu.FindMenuItem("deleteHtmlVariableItem")?.IsVisible, Is.True);
        }

        // Duplicate rename is rejected
        Assert.That(host.ViewModel.RenameVariable(added!, "title"), Is.False);
        Assert.That(added!.Name.Value, Is.EqualTo("variable1"));

        // Valid rename updates name and row header
        Assert.That(host.ViewModel.RenameVariable(added, "speed"), Is.True);
        HeadlessTestHelpers.Render(2);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(added.Name.Value, Is.EqualTo("speed"));
            Assert.That(customItem.Editor!.Header, Is.EqualTo("speed"));
            Assert.That(host.History.UndoCount, Is.EqualTo(2));
        }

        // Delete removes the custom variable and undo restores it
        Assert.That(host.ViewModel.DeleteVariable(added), Is.True);
        HeadlessTestHelpers.Render(2);
        Assert.That(host.ViewModel.Variables.Count(v => !v.IsDeclared), Is.Zero);

        Assert.That(host.History.Undo(), Is.True);
        HeadlessTestHelpers.Render(2);
        Assert.That(host.ViewModel.Variables.Single(v => !v.IsDeclared).Name, Is.EqualTo("speed"));
    }

    [AvaloniaTest]
    public void SyncVariables_picks_up_new_declarations_and_labels_while_preserving_custom_variables()
    {
        string path = Path.Combine(_directory, "sample", "index.html");
        var clip = new HtmlClip { Source = { Value = HtmlSource.Open(path) } };
        clip.SyncVariables(HtmlVariableDeclaration.ReadFile(path));

        using var host = new EditorHost(clip);
        host.ViewModel.AddVariable(typeof(HtmlTextVariable));
        Assert.That(host.ViewModel.Variables.Count(v => !v.IsDeclared), Is.EqualTo(1));

        // Edit the HTML file on disk: rename label of "title" and add "subtitle"
        WritePage(
            "sample",
            """[{"id":"title","type":"string","label":"Main Headline","default":"Hello World"},{"id":"subtitle","type":"string","label":"Subtitle","default":"Sub"},{"id":"size","type":"number","label":"Font Size","default":48},{"id":"accent","type":"color","label":"Accent Color","default":"#ff8800"},{"id":"visible","type":"boolean","label":"Show Badge","default":true}]""");

        host.ViewModel.SyncVariables();
        HeadlessTestHelpers.Render(2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(host.ViewModel.Variables.Where(v => v.IsDeclared).Select(v => v.Name), Contains.Item("subtitle"));
            Assert.That(
                host.ViewModel.Variables.Single(v => v.Name == "title").DisplayHeader,
                Is.EqualTo("Main Headline"));
            Assert.That(host.ViewModel.Variables.Count(v => !v.IsDeclared), Is.EqualTo(1), "Custom variables must be preserved.");
        }
    }

    [AvaloniaTest]
    public void ClipId_row_is_hidden_for_standalone_pages_and_shown_for_composition_clips()
    {
        string path = Path.Combine(_directory, "sample", "index.html");
        var clip = new HtmlClip { Source = { Value = HtmlSource.Open(path) } };

        using var host = new EditorHost(clip);
        var clipIdRow = host.Editor.FindControl<Panel>("clipIdRow")!;

        Assert.That(host.ViewModel.ClipIdEditor.Value, Is.Not.Null);
        Assert.That(host.ViewModel.IsCompositionClip.Value, Is.False);
        Assert.That(clipIdRow.IsVisible, Is.False);

        clip.ClipId.Value = "hero-title";
        HeadlessTestHelpers.Render(2);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(host.ViewModel.IsCompositionClip.Value, Is.True);
            Assert.That(clipIdRow.IsVisible, Is.True);
            StringEditor? editor = clipIdRow.GetVisualDescendants().OfType<StringEditor>().FirstOrDefault();
            Assert.That(editor, Is.Not.Null);
            Assert.That(editor!.Text, Is.EqualTo("hero-title"));
        }

        clip.ClipId.Value = "";
        HeadlessTestHelpers.Render(2);
        Assert.That(host.ViewModel.IsCompositionClip.Value, Is.True);
        Assert.That(clipIdRow.IsVisible, Is.True);
    }

    [AvaloniaTest]
    public void RenderError_and_RenderWarnings_banners_update_reactively()
    {
        string path = Path.Combine(_directory, "sample", "index.html");
        var clip = new HtmlClip { Source = { Value = HtmlSource.Open(path) } };

        using var host = new EditorHost(clip);
        var errorBanner = host.Editor.FindControl<FAInfoBar>("renderErrorBanner")!;
        var warningsBanner = host.Editor.FindControl<FAInfoBar>("renderWarningsBanner")!;
        var sourceHost = host.Editor.FindControl<ContentControl>("sourceEditorHost")!;
        var sizeHost = host.Editor.FindControl<ContentControl>("sizeEditorHost")!;

        Assert.That(errorBanner.IsOpen, Is.False);
        Assert.That(errorBanner.IsVisible, Is.False);
        Assert.That(warningsBanner.IsOpen, Is.False);
        Assert.That(warningsBanner.IsVisible, Is.False);
        Assert.That(sizeHost.Bounds.Top, Is.EqualTo(sourceHost.Bounds.Bottom).Within(0.5),
            "Closed diagnostic banners must not leave a vertical gap between Source and Size.");

        clip.ReportRenderError("The HTML file is not there.");
        HeadlessTestHelpers.Render(2);
        Assert.That(errorBanner.IsOpen, Is.True);
        Assert.That(errorBanner.Message, Is.EqualTo("The HTML file is not there."));

        clip.ReportRenderError(null);
        clip.ReportRenderWarnings(["ReferenceError: foo is not defined"]);
        HeadlessTestHelpers.Render(2);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(errorBanner.IsOpen, Is.False);
            Assert.That(warningsBanner.IsOpen, Is.True);
            Assert.That(host.ViewModel.RenderWarnings, Has.Count.EqualTo(1));
            Assert.That(warningsBanner.Message, Is.EqualTo("ReferenceError: foo is not defined"));
        }

        clip.ReportRenderWarnings([]);
        HeadlessTestHelpers.Render(2);
        Assert.That(warningsBanner.IsOpen, Is.False);
    }

    [AvaloniaTest]
    public void IsVariablesExpanded_round_trips_through_Json_and_ignores_invalid_values()
    {
        var clip = new HtmlClip();
        using var host = new EditorHost(clip);

        host.ViewModel.IsVariablesExpanded.Value = false;
        var json = new JsonObject();
        host.ViewModel.WriteToJson(json);

        using var restoredHost = new EditorHost(clip);
        Assert.That(restoredHost.ViewModel.IsVariablesExpanded.Value, Is.True);
        restoredHost.ViewModel.ReadFromJson(JsonNode.Parse(json.ToJsonString())!.AsObject());
        Assert.That(restoredHost.ViewModel.IsVariablesExpanded.Value, Is.False);

        foreach (string bad in new[] { "{}", "{\"IsVariablesExpanded\":null}", "{\"IsVariablesExpanded\":123}" })
        {
            restoredHost.ViewModel.ReadFromJson(JsonNode.Parse(bad)!.AsObject());
            Assert.That(restoredHost.ViewModel.IsVariablesExpanded.Value, Is.False);
        }
    }

    [AvaloniaTest]
    public async Task FindPropertyEditor_resolves_HtmlClipPropertiesViewModel_for_HtmlClip_properties()
    {
        await TestReset.ResetShellAsync();
        string path = Path.Combine(_directory, "sample", "index.html");
        var clip = new HtmlClip { Source = { Value = HtmlSource.Open(path) } };
        clip.SyncVariables(HtmlVariableDeclaration.ReadFile(path));

        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync($"html-clip-reveal-{Guid.NewGuid():N}");
        await TestShell.AddElementAsync(editor, () => clip, MediaTime.Zero, MediaTime.FromSeconds(2));
        Element element = editor.Scene.Children.Single();
        ((IEditorSelection)editor.GetService(typeof(IEditorSelection))!).Select(element);

        using var tab = new ElementPropertyTabViewModel(editor);
        tab.Element.Value = element;
        EngineObjectPropertyViewModel item = tab.Items.Single();

        IPropertyEditorContext? sourceFound = item.FindPropertyEditor(clip, nameof(HtmlClip.Source));
        IPropertyEditorContext? widthFound = item.FindPropertyEditor(clip, nameof(HtmlClip.Width));
        IPropertyEditorContext? varFound = item.FindPropertyEditor(clip.Variables[0], nameof(HtmlTextVariable.Value));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sourceFound, Is.InstanceOf<HtmlClipPropertiesViewModel>());
            Assert.That(widthFound, Is.SameAs(sourceFound));
            Assert.That(varFound, Is.SameAs(sourceFound));
        }
    }

    [AvaloniaTest]
    public async Task Multi_element_reset_uses_each_clips_own_declared_default()
    {
        await TestReset.ResetShellAsync();
        string firstPath = Path.Combine(_directory, "sample", "index.html");
        string secondPath = WritePage(
            "second",
            """[{"id":"size","type":"number","label":"Font Size","default":72}]""");

        var firstClip = new HtmlClip { Source = { Value = HtmlSource.Open(firstPath) } };
        firstClip.SyncVariables(HtmlVariableDeclaration.ReadFile(firstPath));
        ((HtmlNumberVariable)firstClip.Variables.Single(v => v.Name.Value == "size")).Value.Value = 120f;

        var secondClip = new HtmlClip { Source = { Value = HtmlSource.Open(secondPath) } };
        secondClip.SyncVariables(HtmlVariableDeclaration.ReadFile(secondPath));
        ((HtmlNumberVariable)secondClip.Variables.Single(v => v.Name.Value == "size")).Value.Value = 120f;

        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync($"html-clip-multi-reset-{Guid.NewGuid():N}");
        await TestShell.AddElementAsync(editor, () => firstClip, MediaTime.Zero, MediaTime.FromSeconds(2));
        await TestShell.AddElementAsync(editor, () => secondClip, MediaTime.FromSeconds(3), MediaTime.FromSeconds(2));

        Element[] elements = [.. editor.Scene.Children];
        using ElementPropertyTabViewModel tab = OpenMultiSelectionTab(editor, elements);

        HtmlClipPropertiesViewModel vm = tab.Items.Single().Properties.OfType<HtmlClipPropertiesViewModel>().Single();
        HtmlVariableItemViewModel sizeItem = vm.Variables.Single(v => v.Name == "size");
        sizeItem.Editor!.Reset();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(((HtmlNumberVariable)firstClip.Variables.Single(v => v.Name.Value == "size")).Value.Value, Is.EqualTo(48f));
            Assert.That(((HtmlNumberVariable)secondClip.Variables.Single(v => v.Name.Value == "size")).Value.Value, Is.EqualTo(72f));
        }
    }

    [AvaloniaTest]
    public async Task Multi_element_hides_unshared_variables_and_shows_empty_state()
    {
        await TestReset.ResetShellAsync();
        string firstPath = Path.Combine(_directory, "sample", "index.html");
        string secondPath = WritePage("empty", "[]");

        var firstClip = new HtmlClip { Source = { Value = HtmlSource.Open(firstPath) } };
        firstClip.SyncVariables(HtmlVariableDeclaration.ReadFile(firstPath));

        var secondClip = new HtmlClip { Source = { Value = HtmlSource.Open(secondPath) } };

        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync($"html-clip-multi-empty-{Guid.NewGuid():N}");
        await TestShell.AddElementAsync(editor, () => firstClip, MediaTime.Zero, MediaTime.FromSeconds(2));
        await TestShell.AddElementAsync(editor, () => secondClip, MediaTime.FromSeconds(3), MediaTime.FromSeconds(2));

        Element[] elements = [.. editor.Scene.Children];
        using ElementPropertyTabViewModel tab = OpenMultiSelectionTab(editor, elements);

        HtmlClipPropertiesViewModel vm = tab.Items.Single().Properties.OfType<HtmlClipPropertiesViewModel>().Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(vm.Variables, Is.Empty);
            Assert.That(vm.HasAnyVariables.Value, Is.False);
            Assert.That(vm.EmptyVariablesMessage.Value, Is.EqualTo(GraphicsStrings.HtmlClip_NoVariables));
        }
    }

    [AvaloniaTest]
    public void Empty_variables_message_distinguishes_undeclared_page_from_unsynced_page()
    {
        string declaredPath = Path.Combine(_directory, "sample", "index.html");
        var unsyncedClip = new HtmlClip { Source = { Value = HtmlSource.Open(declaredPath) } };
        using (var host = new EditorHost(unsyncedClip))
        {
            Assert.That(host.ViewModel.EmptyVariablesMessage.Value, Is.EqualTo(GraphicsStrings.HtmlClip_NoVariables));
        }

        string emptyPath = WritePage("no-decls", "[]");
        var emptyClip = new HtmlClip { Source = { Value = HtmlSource.Open(emptyPath) } };
        using (var host = new EditorHost(emptyClip))
        {
            Assert.That(host.ViewModel.EmptyVariablesMessage.Value, Is.EqualTo(GraphicsStrings.HtmlClip_NoDeclaredVariables));
        }
    }

    // A scene that does not follow the compositions of its clips: some time after they are added it would add an element for
    // each of their other clips, under the test.
    private static async Task<EditViewModel> OpenSceneWithoutCompositionSyncAsync(string name)
    {
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync(name);
        editor.HtmlCompositions?.Dispose();
        return editor;
    }

    private static ElementPropertyTabViewModel OpenMultiSelectionTab(EditViewModel editor, Element[] elements)
    {
        var selection = (IEditorSelection)editor.GetService(typeof(IEditorSelection))!;
        selection.Select(elements[0]);
        foreach (Element element in elements.Skip(1))
        {
            selection.SelectedElements.Add(element);
        }

        var tab = new ElementPropertyTabViewModel(editor);
        tab.Element.Value = elements[0];
        HeadlessTestHelpers.Settle();
        Assert.That(tab.MultipleElements.Value?.Elements, Is.EqualTo(elements));
        return tab;
    }

    [AvaloniaTest]
    public async Task Multi_element_does_not_pair_differently_named_variables_of_the_same_type()
    {
        await TestReset.ResetShellAsync();
        string firstPath = WritePage("page-a", """[{"id":"title","type":"string","default":"A"}]""");
        string secondPath = WritePage("page-b", """[{"id":"subtitle","type":"string","default":"B"}]""");

        var firstClip = new HtmlClip { Source = { Value = HtmlSource.Open(firstPath) } };
        firstClip.SyncVariables(HtmlVariableDeclaration.ReadFile(firstPath));
        var secondClip = new HtmlClip { Source = { Value = HtmlSource.Open(secondPath) } };
        secondClip.SyncVariables(HtmlVariableDeclaration.ReadFile(secondPath));

        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync($"html-clip-multi-names-{Guid.NewGuid():N}");
        await TestShell.AddElementAsync(editor, () => firstClip, MediaTime.Zero, MediaTime.FromSeconds(2));
        await TestShell.AddElementAsync(editor, () => secondClip, MediaTime.FromSeconds(3), MediaTime.FromSeconds(2));

        Element[] elements = [.. editor.Scene.Children];
        using ElementPropertyTabViewModel tab = OpenMultiSelectionTab(editor, elements);

        HtmlClipPropertiesViewModel vm = tab.Items.Single().Properties.OfType<HtmlClipPropertiesViewModel>().Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(vm.Variables, Is.Empty, "Variables with different names must not pair across clips.");
            Assert.That(vm.HasAnyVariables.Value, Is.False);
        }
    }

    [AvaloniaTest]
    public async Task Multi_element_rename_rejects_name_already_used_by_another_selected_clip()
    {
        await TestReset.ResetShellAsync();
        string emptyPath = WritePage("rename-multi", "[]");

        var firstClip = new HtmlClip { Source = { Value = HtmlSource.Open(emptyPath) } };
        firstClip.Variables.Add(new HtmlNumberVariable { Name = { Value = "speed" }, Value = { Value = 1f } });

        var secondClip = new HtmlClip { Source = { Value = HtmlSource.Open(emptyPath) } };
        secondClip.Variables.Add(new HtmlNumberVariable { Name = { Value = "speed" }, Value = { Value = 2f } });
        secondClip.Variables.Add(new HtmlNumberVariable { Name = { Value = "taken" }, Value = { Value = 3f } });

        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync($"html-clip-multi-rename-{Guid.NewGuid():N}");
        await TestShell.AddElementAsync(editor, () => firstClip, MediaTime.Zero, MediaTime.FromSeconds(2));
        await TestShell.AddElementAsync(editor, () => secondClip, MediaTime.FromSeconds(3), MediaTime.FromSeconds(2));

        Element[] elements = [.. editor.Scene.Children];
        using ElementPropertyTabViewModel tab = OpenMultiSelectionTab(editor, elements);

        HtmlClipPropertiesViewModel vm = tab.Items.Single().Properties.OfType<HtmlClipPropertiesViewModel>().Single();
        HtmlVariable speedVar = vm.Variables.Single(v => v.Name == "speed").Variable;

        Assert.That(vm.RenameVariable(speedVar, "taken"), Is.False);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstClip.Variables.Single().Name.Value, Is.EqualTo("speed"));
            Assert.That(secondClip.Variables.Select(v => v.Name.Value), Is.EqualTo(new[] { "speed", "taken" }));
        }
    }

    [AvaloniaTest]
    public async Task Multi_element_protects_variable_declared_in_another_selected_clip()
    {
        await TestReset.ResetShellAsync();
        string customPath = WritePage("custom-only", "[]");
        string declaredPath = WritePage("declared-speed", """[{"id":"speed","type":"number","default":2}]""");

        var firstClip = new HtmlClip { Source = { Value = HtmlSource.Open(customPath) } };
        firstClip.Variables.Add(new HtmlNumberVariable { Name = { Value = "speed" }, Value = { Value = 1f } });

        var secondClip = new HtmlClip { Source = { Value = HtmlSource.Open(declaredPath) } };
        secondClip.SyncVariables(HtmlVariableDeclaration.ReadFile(declaredPath));

        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync($"html-clip-multi-protect-{Guid.NewGuid():N}");
        await TestShell.AddElementAsync(editor, () => firstClip, MediaTime.Zero, MediaTime.FromSeconds(2));
        await TestShell.AddElementAsync(editor, () => secondClip, MediaTime.FromSeconds(3), MediaTime.FromSeconds(2));

        Element[] elements = [.. editor.Scene.Children];
        using ElementPropertyTabViewModel tab = OpenMultiSelectionTab(editor, elements);

        HtmlClipPropertiesViewModel vm = tab.Items.Single().Properties.OfType<HtmlClipPropertiesViewModel>().Single();
        HtmlVariableItemViewModel speedItem = vm.Variables.Single(v => v.Name == "speed");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(speedItem.CanRename, Is.False);
            Assert.That(speedItem.CanDelete, Is.False);
            Assert.That(vm.RenameVariable(speedItem.Variable, "rate"), Is.False);
            Assert.That(vm.DeleteVariable(speedItem.Variable), Is.False);
        }
    }

    [AvaloniaTest]
    public void Reset_preserves_last_known_declared_default_when_source_file_is_deleted()
    {
        string tempPath = WritePage("ephemeral", """[{"id":"size","type":"number","label":"Font Size","default":48}]""");
        var clip = new HtmlClip { Source = { Value = HtmlSource.Open(tempPath) } };
        clip.SyncVariables(HtmlVariableDeclaration.ReadFile(tempPath));

        using var host = new EditorHost(clip);
        var sizeVar = (HtmlNumberVariable)clip.Variables.Single(v => v.Name.Value == "size");
        sizeVar.Value.Value = 120f;

        // Delete the HTML file on disk; Reset should still use the last known declared default (48), not 0.
        File.Delete(tempPath);
        host.ViewModel.Variables.Single(v => v.Name == "size").Editor!.Reset();

        Assert.That(sizeVar.Value.Value, Is.EqualTo(48f));
    }

    [AvaloniaTest]
    public void Failed_read_is_not_cached_and_reset_retries_once_file_is_readable()
    {
        string lockedPath = WritePage("transient-lock", """[{"id":"size","type":"number","label":"Font Size","default":64}]""");
        var clip = new HtmlClip { Source = { Value = HtmlSource.Open(lockedPath) } };
        clip.Variables.Add(new HtmlNumberVariable { Name = { Value = "size" }, Value = { Value = 120f } });

        Func<string, string> originalReader = HtmlClipPropertiesViewModel.ReadFileText;
        try
        {
            // Simulate an exclusive file lock while the panel first opens.
            HtmlClipPropertiesViewModel.ReadFileText = _ => throw new IOException("Locked by another process.");
            using var host = new EditorHost(clip);

            // Release the lock without modifying the file's timestamp or length; Reset must retry and find 64.
            HtmlClipPropertiesViewModel.ReadFileText = originalReader;
            host.ViewModel.Variables.Single(v => v.Name == "size").Editor!.Reset();

            Assert.That(((HtmlNumberVariable)clip.Variables.Single()).Value.Value, Is.EqualTo(64f));
        }
        finally
        {
            HtmlClipPropertiesViewModel.ReadFileText = originalReader;
        }
    }

    [AvaloniaTest]
    public async Task Reset_retains_active_row_declared_defaults_across_declaration_cache_eviction()
    {
        await TestReset.ResetShellAsync();
        string firstPath = WritePage("evict-first", """[{"id":"size","type":"number","default":48}]""");
        string secondPath = WritePage("evict-second", """[{"id":"size","type":"number","default":72}]""");

        var firstClip = new HtmlClip { Source = { Value = HtmlSource.Open(firstPath) } };
        firstClip.SyncVariables(HtmlVariableDeclaration.ReadFile(firstPath));
        ((HtmlNumberVariable)firstClip.Variables.Single()).Value.Value = 120f;

        var secondClip = new HtmlClip { Source = { Value = HtmlSource.Open(secondPath) } };
        secondClip.SyncVariables(HtmlVariableDeclaration.ReadFile(secondPath));
        ((HtmlNumberVariable)secondClip.Variables.Single()).Value.Value = 160f;

        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync($"html-clip-evict-reset-{Guid.NewGuid():N}");
        await TestShell.AddElementAsync(editor, () => firstClip, MediaTime.Zero, MediaTime.FromSeconds(2));
        await TestShell.AddElementAsync(editor, () => secondClip, MediaTime.FromSeconds(3), MediaTime.FromSeconds(2));

        Element[] elements = [.. editor.Scene.Children];
        using ElementPropertyTabViewModel tab = OpenMultiSelectionTab(editor, elements);

        HtmlClipPropertiesViewModel vm = tab.Items.Single().Properties.OfType<HtmlClipPropertiesViewModel>().Single();

        // Populate more than MaxCachedDeclarationFiles distinct paths to evict both active clips from the shared cache.
        for (int i = 0; i <= HtmlClipPropertiesViewModel.MaxCachedDeclarationFiles; i++)
        {
            string fillerPath = WritePage($"evict-filler-{i}", """[{"id":"size","type":"number","default":99}]""");
            var fillerClip = new HtmlClip { Source = { Value = HtmlSource.Open(fillerPath) } };
            var fillerVar = new HtmlNumberVariable { Name = { Value = "size" } };
            fillerClip.Variables.Add(fillerVar);
            HtmlClipPropertiesViewModel.FindDeclarationFor(fillerClip, fillerVar);
        }

        File.Delete(firstPath);
        File.Delete(secondPath);

        vm.Variables.Single(v => v.Name == "size").Editor!.Reset();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(((HtmlNumberVariable)firstClip.Variables.Single()).Value.Value, Is.EqualTo(48f));
            Assert.That(((HtmlNumberVariable)secondClip.Variables.Single()).Value.Value, Is.EqualTo(72f));
        }
    }

    [AvaloniaTest]
    public async Task Multi_element_drops_retained_variable_pair_after_external_rename()
    {
        await TestReset.ResetShellAsync();
        string emptyPath = WritePage("ext-rename-empty", "[]");

        var firstClip = new HtmlClip { Source = { Value = HtmlSource.Open(emptyPath) } };
        firstClip.Variables.Add(new HtmlNumberVariable { Name = { Value = "speed" }, Value = { Value = 1f } });

        var secondClip = new HtmlClip { Source = { Value = HtmlSource.Open(emptyPath) } };
        secondClip.Variables.Add(new HtmlNumberVariable { Name = { Value = "speed" }, Value = { Value = 2f } });

        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync($"html-clip-ext-rename-{Guid.NewGuid():N}");
        await TestShell.AddElementAsync(editor, () => firstClip, MediaTime.Zero, MediaTime.FromSeconds(2));
        await TestShell.AddElementAsync(editor, () => secondClip, MediaTime.FromSeconds(3), MediaTime.FromSeconds(2));

        Element[] elements = [.. editor.Scene.Children];
        using ElementPropertyTabViewModel tab = OpenMultiSelectionTab(editor, elements);

        HtmlClipPropertiesViewModel vm = tab.Items.Single().Properties.OfType<HtmlClipPropertiesViewModel>().Single();
        HtmlVariableItemViewModel speedItem = vm.Variables.Single(v => v.Name == "speed");

        // Rename secondClip's variable directly outside the multi-selection copy while the session stays open.
        secondClip.Variables.Single().Name.Value = "other";

        // Editing the copy's "speed" must not write to secondClip's renamed "other" variable.
        ((HtmlNumberVariable)speedItem.Variable).Value.Value = 10f;
        Assert.That(((HtmlNumberVariable)firstClip.Variables.Single()).Value.Value, Is.EqualTo(10f));
        Assert.That(((HtmlNumberVariable)secondClip.Variables.Single()).Value.Value, Is.EqualTo(2f));

        // Refreshing the session must not retain the stale pair either.
        tab.MultipleElements.Value!.Refresh();
        HtmlClipPropertiesViewModel refreshedVm = tab.Items.Single().Properties.OfType<HtmlClipPropertiesViewModel>().Single();
        Assert.That(refreshedVm.Variables, Is.Empty);
    }

    [AvaloniaTest]
    public async Task Multi_element_rename_replicates_to_all_editable_selected_clips()
    {
        await TestReset.ResetShellAsync();
        string emptyPath = WritePage("multi-rename-ok", "[]");

        var firstClip = new HtmlClip { Source = { Value = HtmlSource.Open(emptyPath) } };
        firstClip.Variables.Add(new HtmlNumberVariable { Name = { Value = "speed" }, Value = { Value = 1f } });

        var secondClip = new HtmlClip { Source = { Value = HtmlSource.Open(emptyPath) } };
        secondClip.Variables.Add(new HtmlNumberVariable { Name = { Value = "speed" }, Value = { Value = 2f } });

        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync($"html-clip-multi-rename-ok-{Guid.NewGuid():N}");
        await TestShell.AddElementAsync(editor, () => firstClip, MediaTime.Zero, MediaTime.FromSeconds(2));
        await TestShell.AddElementAsync(editor, () => secondClip, MediaTime.FromSeconds(3), MediaTime.FromSeconds(2));

        Element[] elements = [.. editor.Scene.Children];
        using ElementPropertyTabViewModel tab = OpenMultiSelectionTab(editor, elements);

        HtmlClipPropertiesViewModel vm = tab.Items.Single().Properties.OfType<HtmlClipPropertiesViewModel>().Single();
        HtmlVariable speedVar = vm.Variables.Single(v => v.Name == "speed").Variable;

        Assert.That(vm.RenameVariable(speedVar, "rate"), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstClip.Variables.Single().Name.Value, Is.EqualTo("rate"));
            Assert.That(secondClip.Variables.Single().Name.Value, Is.EqualTo("rate"));
        }

        // Subsequent value edit on the renamed variable must still reach both clips.
        ((HtmlNumberVariable)speedVar).Value.Value = 5f;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(((HtmlNumberVariable)firstClip.Variables.Single()).Value.Value, Is.EqualTo(5f));
            Assert.That(((HtmlNumberVariable)secondClip.Variables.Single()).Value.Value, Is.EqualTo(5f));
        }
    }

    [AvaloniaTest]
    public async Task Multi_element_sync_syncs_each_clip_without_duplicating_existing_variables()
    {
        await TestReset.ResetShellAsync();
        string firstPage = WritePage("multi-sync-a", """[{"id":"size","type":"number","default":48}]""");
        string secondPage = WritePage("multi-sync-b", """[{"id":"size","type":"number","default":72},{"id":"title","type":"text","default":"Hi"}]""");

        // Clip A lacks "size"; Clip B already has "size" with a customized value (123) and lacks "title".
        var firstClip = new HtmlClip { Source = { Value = HtmlSource.Open(firstPage) } };
        var secondClip = new HtmlClip { Source = { Value = HtmlSource.Open(secondPage) } };
        secondClip.Variables.Add(new HtmlNumberVariable { Name = { Value = "size" }, Value = { Value = 123f } });

        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync($"html-clip-multi-sync-{Guid.NewGuid():N}");
        await TestShell.AddElementAsync(editor, () => firstClip, MediaTime.Zero, MediaTime.FromSeconds(2));
        await TestShell.AddElementAsync(editor, () => secondClip, MediaTime.FromSeconds(3), MediaTime.FromSeconds(2));

        Element[] elements = [.. editor.Scene.Children];
        using ElementPropertyTabViewModel tab = OpenMultiSelectionTab(editor, elements);

        HtmlClipPropertiesViewModel vm = tab.Items.Single().Properties.OfType<HtmlClipPropertiesViewModel>().Single();
        vm.SyncVariables();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstClip.Variables.Select(v => v.Name.Value), Is.EqualTo(new[] { "size" }));
            Assert.That(((HtmlNumberVariable)firstClip.Variables.Single()).Value.Value, Is.EqualTo(48f));
            Assert.That(secondClip.Variables.Select(v => v.Name.Value), Is.EqualTo(new[] { "size", "title" }));
            Assert.That(((HtmlNumberVariable)secondClip.Variables.Single(v => v.Name.Value == "size")).Value.Value, Is.EqualTo(123f));
            Assert.That(((HtmlTextVariable)secondClip.Variables.Single(v => v.Name.Value == "title")).Value.Value, Is.EqualTo("Hi"));
        }

        // Single undo reverts all clips' synced variables together.
        editor.HistoryManager.Undo();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstClip.Variables, Is.Empty);
            Assert.That(secondClip.Variables.Select(v => v.Name.Value), Is.EqualTo(new[] { "size" }));
            Assert.That(((HtmlNumberVariable)secondClip.Variables.Single()).Value.Value, Is.EqualTo(123f));
        }
    }

    private const string PromoVariables =
        """[{"id":"headline","type":"string","label":"Headline","default":"Spring sale"},{"id":"subtitle","type":"string","label":"Subtitle","default":"This week only"},{"id":"price","type":"number","label":"Price","default":24},{"id":"accent","type":"color","label":"Accent color","default":"#ff8800"},{"id":"badge","type":"boolean","label":"Show badge","default":true}]""";

    // Five variables, each tied to one clip: "title" uses one, "card" two, and "outro" none.
    private const string PromoClips = """
        <h1 id="title" data-start="0" data-duration="2" data-var-text="headline">Spring sale</h1>
        <p id="sub" data-start="2" data-duration="2" data-var-text="subtitle">This week only</p>
        <div id="cost" data-start="4" data-duration="2"><span data-var-text="price">24</span></div>
        <div id="card" data-start="6" data-duration="1" style="border-color: var(--accent)"><b data-var="badge">NEW</b></div>
        <div id="outro" data-start="7" data-duration="1">Thanks</div>
        """;

    private const string Header = "[others]";

    private string WritePromo(string clips = PromoClips, string declarations = PromoVariables, string name = "promo")
    {
        string folder = Path.Combine(_directory, name);
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, "index.html");
        File.WriteAllText(path, $$"""
            <!doctype html>
            <html data-composition-variables='{{declarations}}'>
            <body data-composition-id="promo" data-width="1920" data-height="1080" data-duration="8">
            {{clips}}
            </body>
            </html>
            """);
        return path;
    }

    private static HtmlClip ClipOf(string path, string? clipId)
    {
        var clip = new HtmlClip { Source = { Value = HtmlSource.Open(path) }, ClipId = { Value = clipId } };
        clip.SyncVariables(HtmlVariableDeclaration.ReadFile(path));
        return clip;
    }

    // The rows and the header of the other clips' variables as the panel has them, a row that is not shown marked with '~'.
    private static string[] Layout(HtmlClipPropertiesEditor editor)
        => [.. editor.FindControl<StackPanel>("variablesList")!.Children
            .Where(child => child is HtmlVariableItemView || child.IsVisible)
            .Select(child => child is HtmlVariableItemView { DataContext: HtmlVariableItemViewModel item }
                ? (child.IsVisible ? item.Name : "~" + item.Name)
                : Header)];

    private static ToggleButton OthersToggle(HtmlClipPropertiesEditor editor)
        => editor.FindControl<ToggleButton>("otherClipVariablesToggle")!;

    private static HtmlVariableItemView Row(HtmlClipPropertiesEditor editor, string name)
        => editor.FindControl<StackPanel>("variablesList")!.Children.OfType<HtmlVariableItemView>()
            .Single(row => ((HtmlVariableItemViewModel)row.DataContext!).Name == name);

    private static TextBox TextBoxOf(HtmlClipPropertiesEditor editor, string name)
        => Row(editor, name).GetVisualDescendants().OfType<TextBox>().First(box => box.IsEffectivelyVisible);

    private static HtmlVariableItemViewModel ItemOf(HtmlClipPropertiesEditor editor, string name)
        => (HtmlVariableItemViewModel)Row(editor, name).DataContext!;

    private static void Open(HtmlClipPropertiesEditor editor)
    {
        OthersToggle(editor).IsChecked = true;
        HeadlessTestHelpers.Render(3);
    }

    [AvaloniaTest]
    public void A_clip_of_a_composition_shows_its_variables_and_folds_those_of_the_other_clips()
    {
        using var host = new EditorHost(ClipOf(WritePromo(), "title"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Layout(host.Editor), Is.EqualTo(new[] { "headline", Header, "~subtitle", "~price", "~accent", "~badge" }));
            Assert.That(
                host.ViewModel.OtherClipVariables.Select(v => v.Name),
                Is.EqualTo(new[] { "subtitle", "price", "accent", "badge" }));
            Assert.That(OthersToggle(host.Editor).IsChecked, Is.False, "The group starts collapsed.");
            Assert.That(
                OthersToggle(host.Editor).Content,
                Is.EqualTo(string.Format(GraphicsStrings.HtmlClip_OtherClipVariablesFormat, 4)));
            Assert.That(host.Editor.FindControl<TextBlock>("usesNoVariablesText")!.IsVisible, Is.False);
            Assert.That(host.Editor.FindControl<TextBlock>("emptyVariablesText")!.IsVisible, Is.False);
            Assert.That(host.Clip.Variables, Has.Count.EqualTo(5), "Only the panel changes what a clip shows.");
        }
    }

    [TestCase("outro", TestName = "A_clip_that_uses_none_of_the_variables_says_so_before_the_others")]
    [TestCase("", TestName = "The_page_element_folds_the_variables_that_only_its_clips_use")]
    [AvaloniaTest]
    public void A_clip_that_uses_none_of_the_variables_says_so(string clipId)
    {
        using var host = new EditorHost(ClipOf(WritePromo(), clipId));

        TextBlock usesNone = host.Editor.FindControl<TextBlock>("usesNoVariablesText")!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Layout(host.Editor), Is.EqualTo(new[] { Header, "~headline", "~subtitle", "~price", "~accent", "~badge" }));
            Assert.That(usesNone.IsVisible, Is.True);
            Assert.That(usesNone.Text, Is.EqualTo(GraphicsStrings.HtmlClip_UsesNoVariables));
            Assert.That(
                OthersToggle(host.Editor).Content,
                Is.EqualTo(string.Format(GraphicsStrings.HtmlClip_OtherClipVariablesFormat, 5)));
        }
    }

    [AvaloniaTest]
    public void A_page_that_is_one_element_has_no_group()
    {
        using var host = new EditorHost(ClipOf(WritePromo(), null));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Layout(host.Editor), Is.EqualTo(new[] { "headline", "subtitle", "price", "accent", "badge" }));
            Assert.That(OthersToggle(host.Editor).IsVisible, Is.False);
            Assert.That(host.Editor.FindControl<TextBlock>("usesNoVariablesText")!.IsVisible, Is.False);
        }
    }

    [AvaloniaTest]
    public void Variables_that_the_page_ties_to_no_clip_and_ones_added_by_hand_stay_above()
    {
        string path = WritePromo(
            PromoClips + "<script>document.body.style.color = window.__hyperframes.getVariables().theme;</script>",
            PromoVariables[..^1] + """,{"id":"theme","type":"color","default":"#000000"}]""");
        HtmlClip clip = ClipOf(path, "title");
        // Its name is a variable of the page, but its type is not the one the page declares.
        clip.Variables.Remove(clip.Variables.Single(v => v.Name.Value == "price"));
        clip.Variables.Add(new HtmlTextVariable { Name = { Value = "price" } });
        using var host = new EditorHost(clip);

        host.ViewModel.AddVariable(typeof(HtmlNumberVariable));
        HeadlessTestHelpers.Render(2);

        Assert.That(
            Layout(host.Editor),
            Is.EqualTo(new[] { "headline", "theme", "price", "variable1", Header, "~subtitle", "~accent", "~badge" }));
    }

    [AvaloniaTest]
    public async Task The_group_opens_and_closes_and_is_remembered()
    {
        string path = WritePromo();
        HtmlClip clip = ClipOf(path, "title");
        var saved = new JsonObject();
        using (var host = new EditorHost(clip))
        {
            HeadlessTestHelpers.Click(OthersToggle(host.Editor));
            Assert.That(host.ViewModel.IsOtherClipVariablesExpanded.Value, Is.True);
            Assert.That(Layout(host.Editor), Is.EqualTo(new[] { "headline", Header, "subtitle", "price", "accent", "badge" }));

            HeadlessTestHelpers.Click(OthersToggle(host.Editor));
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                return Layout(host.Editor).SequenceEqual(["headline", Header, "~subtitle", "~price", "~accent", "~badge"]);
            });

            HeadlessTestHelpers.Click(OthersToggle(host.Editor));
            host.ViewModel.WriteToJson(saved);
        }

        using var restored = new EditorHost(clip);
        Assert.That(restored.ViewModel.IsOtherClipVariablesExpanded.Value, Is.False);
        restored.ViewModel.ReadFromJson(JsonNode.Parse(saved.ToJsonString())!.AsObject());
        HeadlessTestHelpers.Render(2);
        Assert.That(Layout(restored.Editor), Is.EqualTo(new[] { "headline", Header, "subtitle", "price", "accent", "badge" }));

        foreach (string bad in new[] { "{}", "{\"IsOtherClipVariablesExpanded\":null}", "{\"IsOtherClipVariablesExpanded\":1}" })
        {
            restored.ViewModel.ReadFromJson(JsonNode.Parse(bad)!.AsObject());
            Assert.That(restored.ViewModel.IsOtherClipVariablesExpanded.Value, Is.True);
        }
    }

    [AvaloniaTest]
    public void A_folded_row_is_edited_reset_and_undone()
    {
        HtmlClip clip = ClipOf(WritePromo(), "title");
        using var host = new EditorHost(clip);
        Open(host.Editor);
        var subtitle = (HtmlTextVariable)clip.Variables.Single(v => v.Name.Value == "subtitle");
        TextBox box = TextBoxOf(host.Editor, "subtitle");

        box.Focus();
        box.SelectAll();
        host.Window.KeyTextInput("Last day");
        OthersToggle(host.Editor).Focus();
        HeadlessTestHelpers.Render(2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(subtitle.Value.Value, Is.EqualTo("Last day"));
            Assert.That(host.History.UndoCount, Is.EqualTo(1));
        }

        Assert.That(host.History.Undo(), Is.True);
        HeadlessTestHelpers.Render(2);
        Assert.That(subtitle.Value.Value, Is.EqualTo("This week only"));
        Assert.That(TextBoxOf(host.Editor, "subtitle").Text, Is.EqualTo("This week only"));

        subtitle.Value.Value = "Changed";
        ItemOf(host.Editor, "subtitle").Editor!.Reset();
        Assert.That(subtitle.Value.Value, Is.EqualTo("This week only"));
        Assert.That(host.ViewModel.OtherClipVariables.Single(v => v.Name == "subtitle").CanDelete, Is.False);
    }

    [AvaloniaTest]
    public void Rows_move_between_the_groups_when_the_clip_id_changes()
    {
        HtmlClip clip = ClipOf(WritePromo(), "title");
        using var host = new EditorHost(clip);
        HtmlVariableItemView headline = Row(host.Editor, "headline");
        HtmlVariableItemView subtitle = Row(host.Editor, "subtitle");

        clip.ClipId.Value = "sub";
        HeadlessTestHelpers.Render(2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Layout(host.Editor), Is.EqualTo(new[] { "subtitle", Header, "~headline", "~price", "~accent", "~badge" }));
            Assert.That(Row(host.Editor, "headline"), Is.SameAs(headline), "A row that moves is the same control.");
            Assert.That(Row(host.Editor, "subtitle"), Is.SameAs(subtitle));
        }

        clip.ClipId.Value = "gone";
        HeadlessTestHelpers.Render(2);
        Assert.That(
            Layout(host.Editor),
            Is.EqualTo(new[] { "headline", "subtitle", "price", "accent", "badge" }),
            "A clip that the page does not have folds nothing.");
    }

    [AvaloniaTest]
    public async Task Rows_move_when_the_file_changes_while_the_panel_is_open()
    {
        string path = WritePromo();
        HtmlClip clip = ClipOf(path, "title");
        using var host = new EditorHost(clip);
        HtmlVariableItemView subtitle = Row(host.Editor, "subtitle");

        // The subtitle moves into the first clip.
        WritePromo(PromoClips
            .Replace(" data-var-text=\"headline\">", " data-var-text=\"headline\"><i data-var-text=\"subtitle\"></i>")
            .Replace("<p id=\"sub\" data-start=\"2\" data-duration=\"2\" data-var-text=\"subtitle\">", "<p id=\"sub\" data-start=\"2\" data-duration=\"2\">"));

        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return Layout(host.Editor).SequenceEqual(["headline", "subtitle", Header, "~price", "~accent", "~badge"]);
        });
        Assert.That(Row(host.Editor, "subtitle"), Is.SameAs(subtitle));
    }

    [AvaloniaTest]
    public async Task A_change_of_the_file_is_read_after_the_rows_were_sorted_again()
    {
        HtmlClip clip = ClipOf(WritePromo(), "title");
        using var host = new EditorHost(clip);

        // The subtitle moves to the third clip, and the rows are sorted again before the change is read.
        WritePromo(PromoClips
            .Replace(" data-var-text=\"subtitle\">", ">")
            .Replace("<span data-var-text=\"price\">", "<i data-var-text=\"subtitle\"></i><span data-var-text=\"price\">"));
        clip.ClipId.Value = "sub";

        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return Layout(host.Editor).SequenceEqual([Header, "~headline", "~subtitle", "~price", "~accent", "~badge"]);
        });
    }

    [AvaloniaTest]
    public async Task A_change_that_could_not_be_read_is_read_once_it_can_be()
    {
        string path = WritePromo();
        HtmlClip clip = ClipOf(path, "title");
        using var host = new EditorHost(clip);
        int failures = 0;
        Func<string, string> read = HtmlClipPropertiesViewModel.ReadFileText;
        try
        {
            HtmlClipPropertiesViewModel.ReadFileText = file =>
                file == path && ++failures <= 2 ? throw new IOException("Locked.") : read(file);
            WritePromo(declarations: PromoVariables.Replace("Headline", "Main headline"));

            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                return ItemOf(host.Editor, "headline").DisplayHeader == "Main headline";
            });
        }
        finally
        {
            HtmlClipPropertiesViewModel.ReadFileText = read;
        }

        Assert.That(failures, Is.GreaterThan(2));
    }

    [AvaloniaTest]
    public async Task A_focused_row_keeps_its_focus_while_rows_move()
    {
        string path = WritePromo();
        HtmlClip clip = ClipOf(path, "sub");
        using var host = new EditorHost(clip);
        Open(host.Editor);
        TextBox headline = TextBoxOf(host.Editor, "headline");
        headline.Focus();
        host.Window.KeyTextInput("!");

        // To the top, and back into the open group.
        foreach (string clipId in new[] { "title", "sub" })
        {
            clip.ClipId.Value = clipId;
            HeadlessTestHelpers.Render(2);
            Assert.That(headline.IsFocused, Is.True, clipId);
            Assert.That(TextBoxOf(host.Editor, "headline"), Is.SameAs(headline), clipId);
        }

        // Into the closed group, which opens for it.
        clip.ClipId.Value = "title";
        OthersToggle(host.Editor).IsChecked = false;
        HeadlessTestHelpers.Render(2);
        headline.Focus();
        clip.ClipId.Value = "sub";
        HeadlessTestHelpers.Render(2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(host.ViewModel.IsOtherClipVariablesExpanded.Value, Is.True);
            Assert.That(headline.IsFocused, Is.True);
            Assert.That(headline.IsEffectivelyVisible, Is.True);
        }

        // A change of the file that only changes a default leaves the row as it is.
        int reads = 0;
        Func<string, string> read = HtmlClipPropertiesViewModel.ReadFileText;
        try
        {
            HtmlClipPropertiesViewModel.ReadFileText = file =>
            {
                reads += file == path ? 1 : 0;
                return read(file);
            };
            WritePromo(declarations: PromoVariables.Replace("\"default\":\"Spring sale\"", "\"default\":\"Summer sale\""));
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                return reads > 0;
            });
            HeadlessTestHelpers.Render(2);
        }
        finally
        {
            HtmlClipPropertiesViewModel.ReadFileText = read;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(headline.IsFocused, Is.True);
            Assert.That(TextBoxOf(host.Editor, "headline"), Is.SameAs(headline));
        }
    }

    [AvaloniaTest]
    public async Task The_file_is_read_once_for_each_change()
    {
        string path = WritePromo();
        int reads = 0;
        Func<string, string> read = HtmlClipPropertiesViewModel.ReadFileText;
        try
        {
            HtmlClipPropertiesViewModel.ReadFileText = file =>
            {
                reads += file == path ? 1 : 0;
                return read(file);
            };
            HtmlClip clip = ClipOf(path, "title");
            using (var first = new EditorHost(clip))
            {
                Assert.That(reads, Is.EqualTo(1));
            }

            using var second = new EditorHost(clip);
            clip.ClipId.Value = "sub";
            clip.ClipId.Value = "title";
            HeadlessTestHelpers.Render(2);
            Assert.That(reads, Is.EqualTo(1), "Another selection of an unchanged file, and another clip of it, read nothing.");

            WritePromo(declarations: PromoVariables.Replace("Headline", "Main headline"));
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                return ItemOf(second.Editor, "headline").DisplayHeader == "Main headline";
            });
            await Task.Delay(1200);
            HeadlessTestHelpers.Render(2);
            Assert.That(reads, Is.EqualTo(2));
        }
        finally
        {
            HtmlClipPropertiesViewModel.ReadFileText = read;
        }
    }

    [TestCase("sub", new[] { "headline", "subtitle" }, false)]
    [TestCase("sub", new[] { "headline", "subtitle" }, true)]
    [TestCase(null, new[] { "headline", "subtitle", "price", "accent", "badge" }, false)]
    [AvaloniaTest]
    public async Task Several_selected_clips_show_what_any_of_them_uses(string? secondClipId, string[] above, bool lockSecond)
    {
        await TestReset.ResetShellAsync();
        string path = WritePromo();
        HtmlClip first = ClipOf(path, "title");
        HtmlClip second = ClipOf(path, secondClipId);

        EditViewModel editor = await OpenSceneWithoutCompositionSyncAsync($"html-clip-multi-folded-{Guid.NewGuid():N}");
        await TestShell.AddElementAsync(editor, () => first, MediaTime.Zero, MediaTime.FromSeconds(2));
        await TestShell.AddElementAsync(editor, () => second, MediaTime.FromSeconds(3), MediaTime.FromSeconds(2));
        Element[] elements = [.. editor.Scene.Children];
        elements[1].IsLocked.Value = lockSecond;
        using ElementPropertyTabViewModel tab = OpenMultiSelectionTab(editor, elements);
        HtmlClipPropertiesViewModel vm = tab.Items.Single().Properties.OfType<HtmlClipPropertiesViewModel>().Single();
        var view = new HtmlClipPropertiesEditor { DataContext = vm };
        using var host = new ControlHost(new Window { Width = 360, Height = 760, Content = new ScrollViewer { Content = view } });
        HeadlessTestHelpers.Render(3);

        string[] folded = [.. new[] { "headline", "subtitle", "price", "accent", "badge" }.Except(above)];
        Assert.That(
            Layout(view),
            Is.EqualTo(folded.Length == 0 ? above : [.. above, Header, .. folded.Select(name => "~" + name)]));
    }

    [AvaloniaTest]
    public async Task Changing_the_clip_id_of_several_selected_clips_moves_their_rows()
    {
        await TestReset.ResetShellAsync();
        string path = WritePromo();
        HtmlClip first = ClipOf(path, "title");
        HtmlClip second = ClipOf(path, "sub");

        EditViewModel editor = await OpenSceneWithoutCompositionSyncAsync($"html-clip-multi-move-{Guid.NewGuid():N}");
        await TestShell.AddElementAsync(editor, () => first, MediaTime.Zero, MediaTime.FromSeconds(2));
        await TestShell.AddElementAsync(editor, () => second, MediaTime.FromSeconds(3), MediaTime.FromSeconds(2));
        using ElementPropertyTabViewModel tab = OpenMultiSelectionTab(editor, [.. editor.Scene.Children]);
        HtmlClipPropertiesViewModel vm = tab.Items.Single().Properties.OfType<HtmlClipPropertiesViewModel>().Single();
        Assert.That(vm.OtherClipVariables.Select(v => v.Name), Is.EqualTo(new[] { "price", "accent", "badge" }));

        vm.Clip.ClipId.Value = "cost";

        using (Assert.EnterMultipleScope())
        {
            Assert.That(second.ClipId.Value, Is.EqualTo("cost"), "The edit reaches the selected clips first.");
            Assert.That(vm.OtherClipVariables.Select(v => v.Name), Is.EqualTo(new[] { "headline", "subtitle", "accent", "badge" }));
        }
    }

    [AvaloniaTest]
    public async Task A_change_of_another_selected_page_that_could_not_be_read_is_read_once_it_can_be()
    {
        await TestReset.ResetShellAsync();
        string first = WritePromo();
        // Its subtitle is tied to a third clip, as in the first page.
        const string OtherClips = """
            <div id="b" data-start="0">b</div>
            <div id="c" data-start="1" data-var-text="subtitle">c</div>
            """;
        string second = WritePromo(OtherClips, name: "second");

        EditViewModel editor = await OpenSceneWithoutCompositionSyncAsync($"html-clip-multi-retry-{Guid.NewGuid():N}");
        await TestShell.AddElementAsync(editor, () => ClipOf(first, "title"), MediaTime.Zero, MediaTime.FromSeconds(2));
        await TestShell.AddElementAsync(editor, () => ClipOf(second, "b"), MediaTime.FromSeconds(3), MediaTime.FromSeconds(2));
        using ElementPropertyTabViewModel tab = OpenMultiSelectionTab(editor, [.. editor.Scene.Children]);
        var view = new HtmlClipPropertiesEditor
        {
            DataContext = tab.Items.Single().Properties.OfType<HtmlClipPropertiesViewModel>().Single(),
        };
        using var host = new ControlHost(new Window { Width = 360, Height = 760, Content = new ScrollViewer { Content = view } });
        HeadlessTestHelpers.Render(3);
        Assert.That(Layout(view), Is.EqualTo(new[] { "headline", "price", "accent", "badge", Header, "~subtitle" }));

        int failures = 0;
        bool locked = true;
        Func<string, string> read = HtmlClipPropertiesViewModel.ReadFileText;
        try
        {
            HtmlClipPropertiesViewModel.ReadFileText = file =>
            {
                if (file == second && locked)
                {
                    failures++;
                    throw new IOException("Locked.");
                }

                return read(file);
            };
            WritePromo(OtherClips.Replace("data-start=\"0\">b", "data-start=\"0\" data-var-text=\"subtitle\">b"), name: "second");

            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                return failures >= 2;
            });
            locked = false;
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                return Layout(view).SequenceEqual(["headline", "subtitle", "price", "accent", "badge"]);
            });
        }
        finally
        {
            HtmlClipPropertiesViewModel.ReadFileText = read;
        }
    }

    [TestCase("en-US", false)]
    [TestCase("en-US", true)]
    [TestCase("ja-JP", false)]
    [TestCase("ja-JP", true)]
    [AvaloniaTest]
    public async Task Capture_folded_HtmlClip_variables_for_visual_review(string language, bool light)
    {
        if (!HeadlessCapture.IsRequested) return;

        CultureInfo culture = CultureInfo.CurrentUICulture;
        ThemeVariant? variant = Application.Current!.RequestedThemeVariant;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
            ThemeCaptureTests.UseCaptureTheme(
                light ? ThemeVariant.Light : ThemeVariant.Dark, light ? null : BeutlDarkBorderTheme.AccentColor);
            string path = WritePromo(declarations: language == "ja-JP"
                ? PromoVariables
                    .Replace("Headline", "見出し").Replace("Subtitle", "副題").Replace("Price", "価格")
                    .Replace("Accent color", "強調色").Replace("Show badge", "バッジを表示")
                : PromoVariables);

            foreach ((string name, string? clipId, bool open) in new[]
                     {
                         ("uses-one", "title", false),
                         ("uses-none", "outro", false),
                         ("group-open", "title", true),
                         ("ordinary-page", (string?)null, false),
                     })
            {
                using var host = new EditorHost(ClipOf(path, clipId), width: 360, height: open || clipId is null ? 480 : 300);
                // The source row shows the path of the page on this machine.
                host.Editor.FindControl<ContentControl>("sourceEditorHost")!.IsVisible = false;
                if (open)
                {
                    Open(host.Editor);
                }

                await Task.Delay(400);
                HeadlessTestHelpers.Render(5);
                HeadlessCapture.SaveIfRequested(host.Window, "HtmlClipVariables", $"{name}-{language}-{(light ? "light" : "dark")}");
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = culture;
            ThemeCaptureTests.UseCaptureTheme(variant ?? ThemeVariant.Default, null);
        }
    }

    [AvaloniaTest]
    public async Task Capture_improved_HtmlClip_property_editor_for_visual_review()
    {
        ThemeCaptureTests.UseCaptureTheme(ThemeVariant.Dark, BeutlDarkBorderTheme.AccentColor);
        string path = Path.Combine(_directory, "sample", "index.html");
        var clip = new HtmlClip
        {
            Source = { Value = HtmlSource.Open(path) },
            ClipId = { Value = "hero-title" },
        };
        clip.SyncVariables(HtmlVariableDeclaration.ReadFile(path));
        clip.Variables.Add(new HtmlNumberVariable { Name = { Value = "customSpeed" }, Value = { Value = 1.5f } });
        clip.ReportRenderWarnings(["Console error: Failed to load optional font"]);

        using var host = new EditorHost(clip, width: 380, height: 700);
        await Task.Delay(250);
        HeadlessTestHelpers.Render(3);
        HeadlessCapture.SaveIfRequested(host.Window, "HtmlClipProperties", "full-panel");
    }
}
