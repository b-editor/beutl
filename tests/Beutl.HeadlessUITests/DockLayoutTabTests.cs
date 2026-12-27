using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Beutl.Editor.Components.DockLayoutTab;
using Beutl.Editor.Components.DockLayoutTab.ViewModels;
using Beutl.Editor.Components.DockLayoutTab.Views;
using Beutl.Editor.Components.LibraryTab;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Dock;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class DockLayoutTabTests
{
    [AvaloniaTest]
    public async Task Tab_saves_the_current_arrangement_and_applies_it_back()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("tab-save-apply", 1920, 1080);

        var viewModel = new DockLayoutViewModel(editor, DockLayoutPresetTests.NewService());

        Assert.That(viewModel.Save("Default"), Is.Not.Null);
        string[] saved = DockLayoutPresetTests.ToolExtensionNames(editor);

        // Saving selects the new entry so the row actions act on it.
        Assert.That(viewModel.SelectedItem.Value?.Name.Value, Is.EqualTo("Default"));

        BeutlToolDockable library = editor.DockHost.Factory.EnumerateTools()
            .First(t => t.ToolContext.Extension is LibraryTabExtension);
        editor.DockHost.CloseToolTab(library.ToolContext);
        HeadlessTestHelpers.Settle();
        Assert.That(DockLayoutPresetTests.ToolExtensionNames(editor), Is.Not.EqualTo(saved));

        Assert.That(viewModel.Apply(viewModel.SelectedItem.Value!), Is.True);
        HeadlessTestHelpers.Settle();
        Assert.That(DockLayoutPresetTests.ToolExtensionNames(editor), Is.EqualTo(saved));

        viewModel.Dispose();
    }

    [AvaloniaTest]
    public async Task Saving_over_an_existing_name_replaces_it_and_blank_names_are_rejected()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("tab-overwrite", 1920, 1080);

        DockLayoutPresetService service = DockLayoutPresetTests.NewService();
        var viewModel = new DockLayoutViewModel(editor, service);

        viewModel.Save("Editing");

        // Case-insensitive: this overwrites rather than adding a second entry.
        viewModel.Save("editing");
        Assert.That(service.Items, Has.Count.EqualTo(1), "an overwrite must not add a second entry");

        Assert.That(viewModel.Save("   "), Is.Null);
        Assert.That(viewModel.Save(null), Is.Null);
        Assert.That(service.Items, Has.Count.EqualTo(1));

        viewModel.Dispose();
    }

    [AvaloniaTest]
    public async Task Suggested_name_avoids_colliding_with_a_saved_layout()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("tab-suggest", 1920, 1080);

        DockLayoutPresetService service = DockLayoutPresetTests.NewService();
        var viewModel = new DockLayoutViewModel(editor, service);

        string first = viewModel.SuggestName();
        Assert.That(first, Is.EqualTo(Strings.DockLayout));

        viewModel.Save(first);
        Assert.That(viewModel.SuggestName(), Is.EqualTo($"{Strings.DockLayout} 2"));

        viewModel.Dispose();
    }

    [AvaloniaTest]
    public async Task Tab_renames_and_removes_a_saved_layout()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("tab-manage", 1920, 1080);

        DockLayoutPresetService service = DockLayoutPresetTests.NewService();
        var viewModel = new DockLayoutViewModel(editor, service);

        viewModel.Save("Editing");
        viewModel.Save("Grading");

        DockLayoutPresetItem editing = service.Items[0];

        // A name already taken by another layout is refused; an unchanged one is a no-op.
        Assert.That(viewModel.Rename(editing, "Grading"), Is.False);
        Assert.That(viewModel.Rename(editing, "  "), Is.False);
        Assert.That(viewModel.Rename(editing, "Editing"), Is.True);
        Assert.That(service.Items[0].Name.Value, Is.EqualTo("Editing"));

        Assert.That(viewModel.Rename(editing, "Rough cut"), Is.True);
        Assert.That(service.Items[0].Name.Value, Is.EqualTo("Rough cut"));

        // Re-saving under an existing name is how a layout gets refreshed.
        BeutlToolDockable library = editor.DockHost.Factory.EnumerateTools()
            .First(t => t.ToolContext.Extension is LibraryTabExtension);
        editor.DockHost.CloseToolTab(library.ToolContext);
        HeadlessTestHelpers.Settle();

        Assert.That(viewModel.Save("Rough cut"), Is.Not.Null);
        Assert.That(service.Items, Has.Count.EqualTo(2));
        Assert.That(viewModel.SelectedItem.Value?.Name.Value, Is.EqualTo("Rough cut"));

        string[] afterClose = DockLayoutPresetTests.ToolExtensionNames(editor);
        editor.DockHost.ResetLayout();
        HeadlessTestHelpers.Settle();
        Assert.That(viewModel.Apply(viewModel.SelectedItem.Value!), Is.True);
        HeadlessTestHelpers.Settle();
        Assert.That(DockLayoutPresetTests.ToolExtensionNames(editor), Is.EqualTo(afterClose));

        viewModel.Remove(service.Items[0]);
        Assert.That(service.Items.Select(i => i.Name.Value), Is.EqualTo(new[] { "Grading" }));
        Assert.That(viewModel.SelectedItem.Value, Is.Null, "removing the selected layout clears the selection");

        viewModel.Dispose();
    }

    [AvaloniaTest]
    public async Task Tab_extension_creates_its_view_and_context()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("tab-extension", 1920, 1080);

        Assert.That(
            DockLayoutTabExtension.Instance.TryCreateContext(editor, out IToolContext? context), Is.True);
        Assert.That(context, Is.InstanceOf<DockLayoutViewModel>());
        Assert.That(context!.Extension, Is.SameAs(DockLayoutTabExtension.Instance));
        Assert.That(context.Header.Value, Is.EqualTo(Strings.DockLayout));

        Assert.That(DockLayoutTabExtension.Instance.TryCreateContent(editor, out Control? control), Is.True);
        Assert.That(control, Is.InstanceOf<DockLayoutView>());

        DockLayoutPresetService service = DockLayoutPresetTests.NewService();
        var viewModel = new DockLayoutViewModel(editor, service);
        control!.DataContext = viewModel;

        ListBox list = control.GetLogicalDescendants().OfType<ListBox>().Single(list => list.Name == "SavedList");
        Assert.That(list.ItemsSource, Is.SameAs(service.Items));

        context.Dispose();
        viewModel.Dispose();
    }

    [AvaloniaTest]
    public async Task Row_actions_target_the_row_they_belong_to()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("tab-row-actions", 1920, 1080);

        DockLayoutPresetService service = DockLayoutPresetTests.NewService();
        var viewModel = new DockLayoutViewModel(editor, service);
        viewModel.Save("Editing");
        viewModel.Save("Grading");

        // Row actions must follow their own row, not the selection.
        viewModel.SelectedItem.Value = service.Items[1];

        Assert.That(viewModel.Rename(service.Items[0], "Rough cut"), Is.True);
        Assert.That(service.Items[0].Name.Value, Is.EqualTo("Rough cut"));
        Assert.That(viewModel.SelectedItem.Value?.Name.Value, Is.EqualTo("Grading"));

        viewModel.Remove(service.Items[0]);
        Assert.That(service.Items.Select(i => i.Name.Value), Is.EqualTo(new[] { "Grading" }));
        Assert.That(
            viewModel.SelectedItem.Value, Is.Not.Null,
            "removing another row must not clear the selection");

        viewModel.Dispose();
    }

    [AvaloniaTest]
    public async Task Apply_button_applies_the_row_it_belongs_to()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("tab-apply-row", 1920, 1080);

        DockLayoutPresetService service = DockLayoutPresetTests.NewService();
        var viewModel = new DockLayoutViewModel(editor, service);

        viewModel.Save("Full");
        string[] full = DockLayoutPresetTests.ToolExtensionNames(editor);

        BeutlToolDockable library = editor.DockHost.Factory.EnumerateTools()
            .First(t => t.ToolContext.Extension is LibraryTabExtension);
        editor.DockHost.CloseToolTab(library.ToolContext);
        HeadlessTestHelpers.Settle();

        viewModel.Save("No library");
        string[] reduced = DockLayoutPresetTests.ToolExtensionNames(editor);
        Assert.That(reduced, Is.Not.EqualTo(full));

        // Saving selected "No library", so applying the other row proves the button follows it.
        Assert.That(viewModel.SelectedItem.Value?.Name.Value, Is.EqualTo("No library"));

        DockLayoutPresetItem fullItem = service.Items.First(i => i.Name.Value == "Full");
        Assert.That(viewModel.Apply(fullItem), Is.True);
        HeadlessTestHelpers.Settle();

        Assert.That(DockLayoutPresetTests.ToolExtensionNames(editor), Is.EqualTo(full));

        viewModel.Dispose();
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_click_or_Enter_on_a_row_applies_its_layout(bool byKey)
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("tab-choose-row", 1920, 1080);
        editor.DockHost.ApplyBuiltInLayout(BuiltInDockLayout.Landscape);
        HeadlessTestHelpers.Settle();
        var viewModel = new DockLayoutViewModel(editor, DockLayoutPresetTests.NewService());
        viewModel.Save("Full");
        string[] full = DockLayoutPresetTests.ToolExtensionNames(editor);

        void CloseLibrary()
        {
            BeutlToolDockable library = editor.DockHost.Factory.EnumerateTools()
                .First(t => t.ToolContext.Extension is LibraryTabExtension);
            editor.DockHost.CloseToolTab(library.ToolContext);
            HeadlessTestHelpers.Settle();
        }

        var view = new DockLayoutView { DataContext = viewModel };
        var window = new Window { Content = view, Width = 300, Height = 420 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();

            ListBoxItem Row(string name) => view.GetVisualDescendants().OfType<ListBoxItem>()
                .Single(row => row.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == name));

            void Choose(string name)
            {
                if (byKey)
                {
                    Row(name).Focus(NavigationMethod.Tab);
                    window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                }
                else
                {
                    HeadlessTestHelpers.Click(Row(name));
                }

                HeadlessTestHelpers.Settle();
            }

            CloseLibrary();
            Assert.That(DockLayoutPresetTests.ToolExtensionNames(editor), Is.Not.EqualTo(full));
            Choose("Full");
            Assert.That(DockLayoutPresetTests.ToolExtensionNames(editor), Is.EqualTo(full));

            CloseLibrary();
            Choose(BuiltInDockLayouts.GetDisplayName(BuiltInDockLayout.Landscape));
            Assert.That(editor.DockHost.Factory.EnumerateTools().Any(t => t.ToolContext.Extension is LibraryTabExtension), Is.True);

            // An action of a row leaves the arrangement alone.
            CloseLibrary();
            string[] reduced = DockLayoutPresetTests.ToolExtensionNames(editor);
            viewModel.SelectedItem.Value = viewModel.Items[0];
            HeadlessTestHelpers.Render();
            HeadlessTestHelpers.Click(Row("Full").GetVisualDescendants().OfType<Button>().Last());
            Assert.That(viewModel.Items, Is.Empty, "the last action removes the layout");
            Assert.That(DockLayoutPresetTests.ToolExtensionNames(editor), Is.EqualTo(reduced));
        }
        finally
        {
            window.Close();
            // A new scene opens in the arrangement that was used last.
            editor.DockHost.ApplyBuiltInLayout(BuiltInDockLayout.Landscape);
            HeadlessTestHelpers.Settle();
            viewModel.Dispose();
        }
    }

    [AvaloniaTest]
    public async Task A_failed_remove_keeps_the_layout_and_the_selection()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("tab-remove-failure", 1920, 1080);

        string path = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"presets-{Guid.NewGuid():N}.json");
        var service = new DockLayoutPresetService(path);
        var viewModel = new DockLayoutViewModel(editor, service);
        viewModel.Save("Editing");

        // Replacing the store file with a directory makes the next write throw.
        File.Delete(path);
        Directory.CreateDirectory(path);

        try
        {
            DockLayoutPresetItem target = service.Items[0];
            viewModel.SelectedItem.Value = target;

            viewModel.Remove(target);

            // The service rolled the delete back, so clearing the selection would leave the tab
            // claiming nothing is selected while the row is still listed.
            Assert.That(service.Items, Has.Count.EqualTo(1));
            Assert.That(viewModel.SelectedItem.Value, Is.SameAs(target));
        }
        finally
        {
            Directory.Delete(path, recursive: true);
            viewModel.Dispose();
        }
    }

    [AvaloniaTest]
    public async Task Revealing_the_row_actions_does_not_change_the_row_height()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("tab-row-height", 1920, 1080);

        DockLayoutPresetService service = DockLayoutPresetTests.NewService();
        var viewModel = new DockLayoutViewModel(editor, service);
        viewModel.Save("Editing");
        viewModel.Save("Color grading");
        viewModel.Save("Audio mixing");
        viewModel.SelectedItem.Value = null;

        var view = new DockLayoutView { DataContext = viewModel };
        var window = new Window { Content = view, Width = 300, Height = 420 };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render();

            ListBoxItem[] rows = view.GetVisualDescendants().OfType<ListBoxItem>()
                .Where(row => row.DataContext is DockLayoutPresetItem).ToArray();
            Assert.That(rows, Has.Length.EqualTo(3));

            double[] resting = rows.Select(r => r.Bounds.Height).ToArray();
            Assert.That(resting, Has.All.GreaterThan(0));

            // Selection uses the same style trigger as hovering, without synthetic pointer input.
            viewModel.SelectedItem.Value = service.Items[1];
            HeadlessTestHelpers.Render();

            Assert.That(
                rows.Select(r => r.Bounds.Height).ToArray(), Is.EqualTo(resting),
                "rows must not grow when their actions become visible");

            foreach (ListBoxItem row in rows)
            {
                foreach (Button button in row.GetVisualDescendants().OfType<Button>())
                {
                    Assert.That(
                        button.TranslatePoint(new Point(0, button.Bounds.Height / 2), row)!.Value.Y,
                        Is.EqualTo(row.Bounds.Height / 2).Within(1.0),
                        "a row action must be vertically centered in its row");
                }
            }
        }
        finally
        {
            window.Close();
            viewModel.Dispose();
        }
    }

    [AvaloniaTest]
    public async Task Tab_is_registered_and_opens_from_the_extension_provider()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("tab-registered", 1920, 1080);

        Assert.That(
            editor.ExtensionProvider.AllExtensions.OfType<ToolTabExtension>(),
            Does.Contain(DockLayoutTabExtension.Instance),
            "the tab must be registered so it shows up in the tool tab menu");

        Assert.That(editor.DockHost.FindToolContext(typeof(DockLayoutTabExtension)), Is.Null);

        Assert.That(
            DockLayoutTabExtension.Instance.TryCreateContext(editor, out IToolContext? context), Is.True);
        Assert.That(editor.OpenToolTab(context!), Is.True);
        HeadlessTestHelpers.Settle();

        Assert.That(editor.DockHost.FindToolContext(typeof(DockLayoutTabExtension)), Is.SameAs(context));
    }
}
