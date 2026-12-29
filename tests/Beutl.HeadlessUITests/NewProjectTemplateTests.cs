using System.IO.Compression;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.DockLayoutTab;
using Beutl.Editor.Components.LibraryTab;
using Beutl.Editor.VersionControl;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Dialogs;
using Beutl.ViewModels.Dock;
using Beutl.Views.Dialogs;
using Dock.Model.Controls;
using FluentAvalonia.UI.Controls;
using FluentIcons.Avalonia.Fluent;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class NewProjectTemplateTests
{
    [AvaloniaTest]
    public void A_template_sets_the_format_and_the_size_picks_the_layout()
    {
        CreateNewProjectViewModel vm = CreateViewModel();

        vm.SelectTemplate(BuiltIn(vm, "portrait-short"));
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That((vm.Width.Value, vm.Height.Value), Is.EqualTo((1080, 1920)));
            Assert.That(vm.FrameRate.Value, Is.EqualTo("30"));
            Assert.That(vm.SampleRate.Value, Is.EqualTo(44100));
            Assert.That(vm.ChannelLayout.Value, Is.EqualTo(SpeakerLayout.Stereo));
            Assert.That(vm.AspectRatio.Value, Is.EqualTo("9:16"));
            Assert.That(vm.SelectedLayout.Value?.BuiltIn, Is.EqualTo(BuiltInDockLayout.Portrait));
            Assert.That(vm.CanEditFormat.Value, Is.True);
        });

        vm.SelectTemplate(BuiltIn(vm, "cinema"));
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(vm.AspectRatio.Value, Is.EqualTo("21:9"));
            Assert.That(vm.SelectedLayout.Value?.BuiltIn, Is.EqualTo(BuiltInDockLayout.Landscape));
        });
    }

    [AvaloniaTest]
    public void A_layout_the_user_picked_stays_when_the_size_changes()
    {
        CreateNewProjectViewModel vm = CreateViewModel();
        DockLayoutOption agent = vm.LayoutOptions.Single(o => o.BuiltIn == BuiltInDockLayout.Agent);

        vm.SelectedLayout.Value = agent;
        vm.SelectTemplate(BuiltIn(vm, "portrait-short"));
        vm.SwapSize();
        HeadlessTestHelpers.Settle();

        Assert.That(vm.SelectedLayout.Value, Is.SameAs(agent));
    }

    [AvaloniaTest]
    [TestCase("ＴｉｋＴｏｋ", new[] { "builtin:portrait-short" })]
    [TestCase("1080 60fps", new[] { "builtin:gameplay-60" })]
    [TestCase("2160P", new[] { "builtin:uhd-4k" })]
    [TestCase("no such template", new string[0])]
    public void The_search_needs_every_word_and_ignores_case_and_width(string search, string[] expected)
    {
        CreateNewProjectViewModel vm = CreateViewModel();

        vm.SearchText.Value = search;
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(vm.VisibleBuiltInTemplates.Select(t => t.Id), Is.EqualTo(expected));
            Assert.That(vm.ShowsNoMatch.Value, Is.EqualTo(expected.Length == 0));
            // Searching hides the hint on how to add a template, as it is not a template.
            Assert.That(vm.ShowsUserTemplatesHint.Value, Is.False);
        });
    }

    [AvaloniaTest]
    public async Task A_user_template_shows_its_own_format_and_layout_and_keeps_them()
    {
        string library = NewLibraryFolder();
        WriteTemplatePackage(Path.Combine(library, "Explainer.beutl"), ArrangedLayout());
        CreateNewProjectViewModel vm = CreateViewModel(templateLibrary: new ProjectTemplateLibrary(library));
        await vm.TemplatesLoading;

        ProjectTemplateItem template = vm.VisibleUserTemplates.Single();
        vm.SelectTemplate(template);
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(template.Name, Is.EqualTo("Explainer"));
            Assert.That(template.HasThumbnail, Is.True);
            Assert.That((vm.Width.Value, vm.Height.Value), Is.EqualTo((1280, 720)));
            Assert.That(vm.FrameRate.Value, Is.EqualTo("24"));
            Assert.That(vm.SampleRate.Value, Is.EqualTo(48000));
            Assert.That(vm.ChannelLayout.Value, Is.EqualTo(SpeakerLayout.Surround51));
            Assert.That(vm.CanEditFormat.Value, Is.False);
            Assert.That(vm.SelectedLayout.Value?.Layout, Is.Not.Null);
            Assert.That(vm.SelectedLayout.Value?.Name, Is.EqualTo(Strings.DockLayout_Template));
            Assert.That(Describe(vm.SelectedLayout.Value!.Sketch!), Is.EqualTo("H(0.25:Agent,0.5:V(0.6:Preview,0.4:Timeline),0.25:Tools)"));
            Assert.That(vm.ShowsUserTemplatesHint.Value, Is.False);
        });

        // The template's layout leaves with it.
        vm.SelectTemplate(BuiltIn(vm, "landscape-hd"));
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(vm.LayoutOptions.Select(o => o.Name), Does.Not.Contain(Strings.DockLayout_Template));
            Assert.That(vm.SelectedLayout.Value?.BuiltIn, Is.EqualTo(BuiltInDockLayout.Landscape));
            Assert.That(vm.CanEditFormat.Value, Is.True);
        });
    }

    [AvaloniaTest]
    public async Task A_template_that_opens_in_a_built_in_layout_selects_that_layout()
    {
        string library = NewLibraryFolder();
        WriteTemplatePackage(Path.Combine(library, "Explainer.beutl"), AgentLayoutViewState);
        CreateNewProjectViewModel vm = CreateViewModel(templateLibrary: new ProjectTemplateLibrary(library));
        await vm.TemplatesLoading;

        vm.SelectTemplate(vm.VisibleUserTemplates.Single());
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(vm.SelectedLayout.Value?.BuiltIn, Is.EqualTo(BuiltInDockLayout.Agent));
            Assert.That(vm.LayoutOptions.Select(o => o.Name), Does.Not.Contain(Strings.DockLayout_Template));
        });

        // The next template picks the layout for its size again.
        vm.SelectTemplate(BuiltIn(vm, "landscape-hd"));
        HeadlessTestHelpers.Settle();
        Assert.That(vm.SelectedLayout.Value?.BuiltIn, Is.EqualTo(BuiltInDockLayout.Landscape));
    }

    [AvaloniaTest]
    public async Task A_deleted_user_template_comes_back_on_undo_until_its_deletion_is_final()
    {
        string library = NewLibraryFolder();
        string package = Path.Combine(library, "Explainer.beutl");
        WriteTemplatePackage(package);
        CreateNewProjectViewModel vm = CreateViewModel(templateLibrary: new ProjectTemplateLibrary(library));
        await vm.TemplatesLoading;
        ProjectTemplateItem template = vm.VisibleUserTemplates.Single();
        vm.SelectTemplate(template);
        HeadlessTestHelpers.Settle();

        vm.DeleteUserTemplate(template);
        Assert.Multiple(() =>
        {
            Assert.That(vm.VisibleUserTemplates, Is.Empty);
            Assert.That(vm.SelectedTemplate.Value?.Id, Is.EqualTo(ProjectTemplateItem.DefaultId));
            Assert.That(vm.TemplateDeletedMessage.Value, Is.EqualTo(string.Format(Strings.ProjectTemplates_Deleted, "Explainer")));
            Assert.That(vm.ShowsUserSection.Value, Is.True);
            Assert.That(vm.ShowsUserTemplatesHint.Value, Is.False);
            Assert.That(File.Exists(package), Is.True, "The file stays while the deletion can be undone.");
        });

        vm.UndoTemplateDeletion();
        Assert.Multiple(() =>
        {
            Assert.That(vm.VisibleUserTemplates, Is.EqualTo(new[] { template }));
            Assert.That(vm.SelectedTemplate.Value, Is.SameAs(template));
            Assert.That(vm.TemplateDeletedMessage.Value, Is.Null);
        });

        // A template picked after the deletion stays picked when it is undone.
        vm.DeleteUserTemplate(template);
        vm.SelectTemplate(BuiltIn(vm, "square"));
        vm.UndoTemplateDeletion();
        Assert.Multiple(() =>
        {
            Assert.That(vm.VisibleUserTemplates, Is.EqualTo(new[] { template }));
            Assert.That(vm.SelectedTemplate.Value?.Id, Is.EqualTo("builtin:square"));
        });

        vm.DeleteUserTemplate(template);
        vm.FinishTemplateDeletion();
        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(package), Is.False);
            Assert.That(vm.TemplateDeletedMessage.Value, Is.Null);
            Assert.That(vm.ShowsUserTemplatesHint.Value, Is.True);
        });
    }

    [AvaloniaTest]
    public async Task Deleting_another_user_template_makes_the_last_deletion_final()
    {
        string library = NewLibraryFolder();
        WriteTemplatePackage(Path.Combine(library, "First.beutl"));
        WriteTemplatePackage(Path.Combine(library, "Second.beutl"));
        CreateNewProjectViewModel vm = CreateViewModel(templateLibrary: new ProjectTemplateLibrary(library));
        await vm.TemplatesLoading;

        vm.DeleteUserTemplate(vm.VisibleUserTemplates.Single(t => t.Name == "First"));
        vm.DeleteUserTemplate(vm.VisibleUserTemplates.Single(t => t.Name == "Second"));
        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(Path.Combine(library, "First.beutl")), Is.False);
            Assert.That(File.Exists(Path.Combine(library, "Second.beutl")), Is.True);
            Assert.That(vm.TemplateDeletedMessage.Value, Is.EqualTo(string.Format(Strings.ProjectTemplates_Deleted, "Second")));
        });

        // Only the last deletion comes back.
        vm.UndoTemplateDeletion();
        Assert.That(vm.VisibleUserTemplates.Select(t => t.Name), Is.EqualTo(new[] { "Second" }));
    }

    [AvaloniaTest]
    public async Task The_dialog_selects_the_template_the_last_project_was_made_from()
    {
        string library = NewLibraryFolder();
        WriteTemplatePackage(Path.Combine(library, "Explainer.beutl"));
        string? previous = TestShell.Configuration.ViewConfig.LastProjectTemplate.Value;
        try
        {
            TestShell.Configuration.ViewConfig.LastProjectTemplate.Value = "builtin:square";
            Assert.That(CreateViewModel().SelectedTemplate.Value?.Id, Is.EqualTo("builtin:square"));

            TestShell.Configuration.ViewConfig.LastProjectTemplate.Value = "user:Explainer.beutl";
            CreateNewProjectViewModel vm = CreateViewModel(templateLibrary: new ProjectTemplateLibrary(library));
            await vm.TemplatesLoading;
            HeadlessTestHelpers.Settle();
            Assert.That(vm.SelectedUserTemplate.Value?.Id, Is.EqualTo("user:Explainer.beutl"));
        }
        finally
        {
            TestShell.Configuration.ViewConfig.LastProjectTemplate.Value = previous;
        }
    }

    [AvaloniaTest]
    public async Task A_template_picked_while_the_templates_load_stays_picked()
    {
        string library = NewLibraryFolder();
        WriteTemplatePackage(Path.Combine(library, "Explainer.beutl"));
        string? previous = TestShell.Configuration.ViewConfig.LastProjectTemplate.Value;
        try
        {
            TestShell.Configuration.ViewConfig.LastProjectTemplate.Value = "user:Explainer.beutl";
            CreateNewProjectViewModel vm = CreateViewModel(templateLibrary: new ProjectTemplateLibrary(library));
            // Before the loading's continuation can run on this thread.
            vm.SelectTemplate(BuiltIn(vm, "square"));

            await vm.TemplatesLoading;
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(vm.SelectedTemplate.Value?.Id, Is.EqualTo("builtin:square"));
                Assert.That(vm.VisibleUserTemplates.Select(t => t.Name), Is.EqualTo(new[] { "Explainer" }));
            });
        }
        finally
        {
            TestShell.Configuration.ViewConfig.LastProjectTemplate.Value = previous;
        }
    }

    [AvaloniaTest]
    public async Task A_project_made_in_the_agent_layout_opens_in_it_with_the_project_list()
    {
        await TestReset.ResetShellAsync();
        try
        {
            CreateNewProjectViewModel vm = CreateViewModel(TestShell.Project, NewLocation());
            vm.Name.Value = "agent-layout";
            vm.SelectedLayout.Value = vm.LayoutOptions.Single(o => o.BuiltIn == BuiltInDockLayout.Agent);
            await vm.Checking;
            HeadlessTestHelpers.Settle();

            await vm.Create.ExecuteAsync();

            Project project = TestShell.Project.CurrentProject.Value!;
            TestShell.Editor.ActivateTabItem(project.Items.OfType<Scene>().Single());
            HeadlessTestHelpers.Settle();
            var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            Assert.Multiple(() =>
            {
                Assert.That(ProjectViewState.FindProjectListExpanded(project.Uri!.LocalPath), Is.True);
                Assert.That(ToolsIn(editor, DockAnchor.Left), Is.EqualTo(new[] { typeof(AgentTabExtension) }));
                Assert.That(ToolsIn(editor, DockAnchor.Bottom), Is.EqualTo(new[] { typeof(TimelineTabExtension) }));
                Assert.That(ToolsIn(editor, DockAnchor.Right), Is.Empty);
                Assert.That(TestShell.Configuration.ViewConfig.LastProjectTemplate.Value, Is.EqualTo(ProjectTemplateItem.DefaultId));
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    [TestCase(BuiltInDockLayout.Landscape, 1920, 1080)]
    [TestCase(BuiltInDockLayout.Portrait, 1080, 1920)]
    public async Task A_project_made_in_the_layout_for_its_size_opens_with_the_project_list_closed(
        BuiltInDockLayout layout, int width, int height)
    {
        await TestReset.ResetShellAsync();
        try
        {
            CreateNewProjectViewModel vm = CreateViewModel(TestShell.Project, NewLocation());
            vm.Name.Value = $"closed-list-{layout}";
            vm.Width.Value = width;
            vm.Height.Value = height;
            await vm.Checking;
            HeadlessTestHelpers.Settle();
            Assert.That(vm.SelectedLayout.Value?.BuiltIn, Is.EqualTo(layout));

            await vm.Create.ExecuteAsync();

            Project project = TestShell.Project.CurrentProject.Value!;
            Assert.That(ProjectViewState.FindProjectListExpanded(project.Uri!.LocalPath), Is.False);
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public void A_saved_layout_keeps_the_project_list_for_the_project_and_shows_it_in_its_picture()
    {
        const string docks = "H(0.25:Agent,0.5:V(0.6:Preview,0.4:Timeline),0.25:Tools)";
        DockLayoutOption open = Saved(true);
        DockLayoutOption closed = Saved(false);
        // A layout saved before layouts kept the project list.
        DockLayoutOption unsaid = Saved(null);

        Assert.Multiple(() =>
        {
            Assert.That(open.ShowsProjectList, Is.True);
            Assert.That(Describe(open.Sketch!), Is.EqualTo($"H(0.16:ProjectList,0.84:{docks})"));
            Assert.That(open.CreateSceneViewState().ContainsKey(DockLayoutProjectList.Key), Is.False,
                "The project keeps the project list, not the scene.");
            Assert.That(closed.ShowsProjectList, Is.False);
            Assert.That(Describe(closed.Sketch!), Is.EqualTo(docks));
            Assert.That(unsaid.ShowsProjectList, Is.Null);
            Assert.That(Describe(unsaid.Sketch!), Is.EqualTo(docks));
        });

        static DockLayoutOption Saved(bool? projectList)
        {
            var layout = (JsonObject)JsonNode.Parse(ArrangedLayout())!;
            if (projectList is { } expanded)
                layout[DockLayoutProjectList.Key] = expanded;

            return DockLayoutOption.ForPreset(new DockLayoutPresetItem("Saved", layout));
        }
    }

    [AvaloniaTest]
    public async Task A_project_made_from_a_user_template_is_a_copy_under_the_new_name()
    {
        await TestReset.ResetShellAsync();
        try
        {
            string library = NewLibraryFolder();
            await ExportTemplateAsync(Path.Combine(library, "Sample.beutl"));
            string location = NewLocation();
            CreateNewProjectViewModel vm = CreateViewModel(TestShell.Project, location, new ProjectTemplateLibrary(library));
            await vm.TemplatesLoading;
            vm.SelectTemplate(vm.VisibleUserTemplates.Single());
            vm.Name.Value = "from-template";
            await vm.Checking;
            HeadlessTestHelpers.Settle();

            await vm.Create.ExecuteAsync();

            Project project = TestShell.Project.CurrentProject.Value!;
            Assert.Multiple(() =>
            {
                Assert.That(project.Uri!.LocalPath, Is.EqualTo(Path.Combine(location, "from-template", "from-template.bep")));
                Assert.That(project.Items.OfType<Scene>().Single().FrameSize.Value, Is.EqualTo(new Beutl.Media.PixelSize(800, 600)));
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_project_from_a_template_is_prepared_inside_its_creation()
    {
        await TestReset.ResetShellAsync();
        try
        {
            string package = Path.Combine(NewLibraryFolder(), "Sample.beutl");
            await ExportTemplateAsync(package);
            ProjectTransitionContext? during = null;

            // Version control records the first version only inside the creation that wrote the project.
            Project? project = await TestShell.Project.CreateProjectFromTemplate(
                package,
                "prepared",
                NewLocation(),
                (_, _) =>
                {
                    during = TestShell.Project.CurrentTransition;
                    return Task.CompletedTask;
                });

            Assert.Multiple(() =>
            {
                Assert.That(project, Is.Not.Null);
                Assert.That(during?.Owner, Is.InstanceOf<ProjectService.ProjectCreation>());
                Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(project));
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_project_opens_in_the_layout_picked_over_its_template_layout()
    {
        await TestReset.ResetShellAsync();
        try
        {
            string library = NewLibraryFolder();
            string package = Path.Combine(library, "Sample.beutl");
            await ExportTemplateAsync(package);
            SetSceneViewState(package, AgentLayoutViewState);
            CreateNewProjectViewModel vm = CreateViewModel(TestShell.Project, NewLocation(), new ProjectTemplateLibrary(library));
            await vm.TemplatesLoading;
            vm.SelectTemplate(vm.VisibleUserTemplates.Single());
            HeadlessTestHelpers.Settle();
            Assert.That(vm.SelectedLayout.Value?.BuiltIn, Is.EqualTo(BuiltInDockLayout.Agent));

            // The layout an 800 x 600 project opens in without a view state.
            vm.SelectedLayout.Value = vm.LayoutOptions.Single(o => o.BuiltIn == BuiltInDockLayout.Landscape);
            vm.Name.Value = "picked-layout";
            await vm.Checking;
            HeadlessTestHelpers.Settle();
            await vm.Create.ExecuteAsync();

            Project project = TestShell.Project.CurrentProject.Value!;
            TestShell.Editor.ActivateTabItem(project.Items.OfType<Scene>().Single());
            HeadlessTestHelpers.Settle();
            var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            Assert.That(
                Describe(DockLayoutSketch.FromLayout(editor.DockHost.CaptureLayout())!),
                Is.EqualTo(Describe(DockLayoutSketch.For(BuiltInDockLayout.Landscape, agentShare: 0))));
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_built_in_layout_applied_to_a_scene_opens_or_closes_the_project_list()
    {
        await TestReset.ResetShellAsync();
        bool previous = TestShell.Configuration.ViewConfig.IsProjectListExpanded.Value;
        try
        {
            TestShell.Configuration.ViewConfig.IsProjectListExpanded.Value = false;
            EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("agent-apply", 1920, 1080);

            editor.DockHost.ApplyBuiltInLayout(BuiltInDockLayout.Agent);
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(TestShell.Configuration.ViewConfig.IsProjectListExpanded.Value, Is.True);
                Assert.That(ToolsIn(editor, DockAnchor.Left), Is.EqualTo(new[] { typeof(AgentTabExtension) }));
                Assert.That(ToolsIn(editor, DockAnchor.Bottom), Is.EqualTo(new[] { typeof(TimelineTabExtension) }));
            });

            // Back to the landscape layout, with the tools it opens by default and without the project list.
            editor.DockHost.ApplyBuiltInLayout(BuiltInDockLayout.Landscape);
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(TestShell.Configuration.ViewConfig.IsProjectListExpanded.Value, Is.False);
                Assert.That(ToolsIn(editor, DockAnchor.Left), Does.Contain(typeof(LibraryTabExtension)));
            });
        }
        finally
        {
            TestShell.Configuration.ViewConfig.IsProjectListExpanded.Value = previous;
            await TestReset.ResetShellAsync();
        }
    }

    // The picture of a built-in layout has to show what BeutlDockFactory makes in the same window.
    [AvaloniaTest]
    [TestCase(BuiltInDockLayout.Landscape, 1470)]
    [TestCase(BuiltInDockLayout.Portrait, 1470)]
    [TestCase(BuiltInDockLayout.Agent, 960)]
    [TestCase(BuiltInDockLayout.Agent, 1470)]
    [TestCase(BuiltInDockLayout.Agent, 1920)]
    public async Task A_built_in_layout_sketch_matches_the_layout_the_editor_makes(BuiltInDockLayout layout, double windowWidth)
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1);
        windows.WindowOf(windows[0]).Width = windowWidth;
        await TwoMainWindows.OpenProjectAsync(windows[0], TwoMainWindows.WriteProject("sketch"));
        DockHostViewModel dock = TwoMainWindows.EditorOf(windows[0]).DockHost;

        dock.ApplyBuiltInLayout(layout);
        HeadlessTestHelpers.Settle();

        DockSketchNode? captured = DockLayoutSketch.FromLayout(dock.CaptureLayout());
        using CreateNewProjectViewModel dialog = CreateViewModel(windowWidth: windowWidth);
        DockLayoutOption option = dialog.LayoutOptions.Single(o => o.BuiltIn == layout);
        Assert.That(captured, Is.Not.Null);
        Assert.That(Describe(captured!), Is.EqualTo(Describe(option.Sketch!)));
    }

    [AvaloniaTest]
    public async Task The_dialog_is_as_large_as_asked_and_puts_its_buttons_at_the_right()
    {
        var window = new Window { Width = 1200, Height = 800 };
        window.Show();
        var dialog = new CreateNewProject { DataContext = CreateViewModel() };
        Task<FAContentDialogResult> shown = dialog.ShowAsync(window);
        try
        {
            await SettleDialogAsync();

            Border box = dialog.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "BackgroundElement");
            Panel smoke = Part<Panel>(dialog, "LayoutRoot");
            Border well = Part<Border>(dialog, "TemplateWell");
            Button primary = Part<Button>(dialog, "PrimaryButton");
            Button close = Part<Button>(dialog, "CloseButton");
            Rect primaryBounds = Bounds(primary, box);
            Rect closeBounds = Bounds(close, box);
            Assert.Multiple(() =>
            {
                Assert.That(box.Bounds.Size, Is.EqualTo(new Size(920, 680)));
                Assert.That(closeBounds.Right, Is.LessThan(primaryBounds.Left));
                Assert.That(box.Bounds.Width - primaryBounds.Right, Is.EqualTo(24).Within(1));
                Assert.That(dialog.FooterContent, Is.InstanceOf<CheckBox>());
                Assert.That(((CheckBox)dialog.FooterContent!).Content, Is.EqualTo(Strings.VersionControl_TrackHistory));
            });

            // The dark.border theme, Beutl's default, dims the window more than FluentAvalonia's 30% black; the light
            // theme keeps it.
            window.RequestedThemeVariant = ThemeVariant.Dark;
            await SettleDialogAsync();
            byte? darkSmoke = (smoke.Background as ISolidColorBrush)?.Color.A;
            Color? darkWell = (well.Background as ISolidColorBrush)?.Color;
            window.RequestedThemeVariant = ThemeVariant.Light;
            await SettleDialogAsync();
            byte? lightSmoke = (smoke.Background as ISolidColorBrush)?.Color.A;
            Color? lightWell = (well.Background as ISolidColorBrush)?.Color;
            window.RequestedThemeVariant = null;
            Assert.Multiple(() =>
            {
                Assert.That(darkSmoke, Is.GreaterThan(0x4D));
                Assert.That(lightSmoke, Is.EqualTo(0x4D));
                // The templates sit in a well sunk into the dark dialog, and in a paler one in the light theme.
                Assert.That(darkWell, Is.EqualTo(ThemeColor("SolidBackgroundFillColorSecondary", ThemeVariant.Dark)));
                Assert.That(lightWell, Is.EqualTo(ThemeColor("SolidBackgroundFillColorTertiary", ThemeVariant.Light)));
            });

            // A smaller window shrinks the dialog instead of cutting it, and the settings scroll to the dock layouts.
            window.Width = 700;
            window.Height = 500;
            await SettleDialogAsync();
            Assert.That(box.Bounds.Size, Is.EqualTo(new Size(700 - 48, 500 - 48)));
            await AssertTheLastLayoutComesIntoViewAsync(dialog);
        }
        finally
        {
            dialog.Hide();
            await shown;
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Many_saved_layouts_scroll_inside_the_dialog()
    {
        DockLayoutPresetItem[] saved =
        [
            .. Enumerable.Range(1, 9).Select(i => new DockLayoutPresetItem($"Saved {i}", (JsonObject)JsonNode.Parse(ArrangedLayout())!)),
        ];
        var window = new Window { Width = 1000, Height = 760 };
        window.Show();
        var dialog = new CreateNewProject { DataContext = CreateViewModel(savedLayouts: saved) };
        Task<FAContentDialogResult> shown = dialog.ShowAsync(window);
        try
        {
            await SettleDialogAsync();
            Border box = Part<Border>(dialog, "BackgroundElement");
            ScrollViewer settings = Part<ScrollViewer>(dialog, "SettingsScroller");
            Assert.That(Bounds(settings, box).Bottom, Is.LessThanOrEqualTo(box.Bounds.Height), "The settings stay in the dialog.");
            await AssertTheLastLayoutComesIntoViewAsync(dialog);

            if (Environment.GetEnvironmentVariable("BEUTL_NEW_PROJECT_CAPTURE") is { Length: > 0 } directory)
                await CaptureAsync(window, directory, "new-project-many-layouts");
        }
        finally
        {
            dialog.Hide();
            await shown;
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task The_fields_show_their_units_and_bind_to_the_view_model()
    {
        var window = new Window { Width = 1200, Height = 800 };
        window.Show();
        CreateNewProjectViewModel vm = CreateViewModel();
        var dialog = new CreateNewProject { DataContext = vm };
        Task<FAContentDialogResult> shown = dialog.ShowAsync(window);
        try
        {
            await SettleDialogAsync();

            string?[] units = dialog.GetVisualDescendants().OfType<ComboBox>()
                .Where(c => c.IsEditable)
                .Select(c => c.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "PART_EditableTextBox"))
                .Select(t => (t.InnerRightContent as TextBlock)?.Text)
                .ToArray();
            var size = dialog.GetVisualDescendants().OfType<Vector2Editor<int>>().Single();
            TextBox[] sizeBoxes = [.. size.GetVisualDescendants().OfType<TextBox>()];
            ComboBox channels = dialog.GetVisualDescendants().OfType<ComboBox>().Single(c => !c.IsEditable);
            channels.SelectedIndex = 2;
            // The boxes with the names inside them, from the name of the project down to the channels.
            Border[] fields =
            [
                .. Part<ScrollViewer>(dialog, "SettingsScroller").GetVisualDescendants().OfType<Border>()
                    .Where(border => border.Name == "FieldBorder" && border.BorderThickness != default),
                (Border)channels.Parent!,
            ];
            // What a press at the end of a field opens or does.
            Control[] ends =
            [
                .. dialog.GetVisualDescendants().OfType<Button>().Where(button => button.Classes.Contains("field-button")),
                .. dialog.GetVisualDescendants().OfType<FluentIcon>().Where(icon => icon.Name == "DropDownGlyph"),
            ];

            Assert.Multiple(() =>
            {
                Assert.That(units, Is.EqualTo(new[] { "fps", "Hz" }));
                Assert.That(sizeBoxes.Select(t => t.Text), Is.EqualTo(new[] { "1920", "1080" }));
                Assert.That(sizeBoxes.Select(t => AutomationProperties.GetName(t)), Is.EqualTo(new[] { $"{Strings.Size} {Strings.Width}", $"{Strings.Size} {Strings.Height}" }));
                Assert.That(vm.ChannelLayout.Value, Is.EqualTo(SpeakerLayout.Surround51));
                Assert.That(fields, Has.Length.EqualTo(6));
                Assert.That(fields.Select(field => Bounds(field, dialog)).Select(bounds => (bounds.Left, bounds.Right, bounds.Height)).Distinct().Count(),
                    Is.EqualTo(1), "The fields are as wide and as high as each other.");
                Assert.That(ends, Has.Length.EqualTo(5));
                Assert.That(ends.Select(end => Bounds(end, dialog).Center.X), Is.All.EqualTo(Bounds(ends[0], dialog).Center.X).Within(0.5));
            });

            if (Environment.GetEnvironmentVariable("BEUTL_NEW_PROJECT_CAPTURE") is { Length: > 0 } directory)
            {
                Directory.CreateDirectory(directory);
                channels.SelectedIndex = 1;
                window.Width = 1000;
                window.Height = 760;
                await CaptureAsync(window, directory, "new-project");

                // Over a bright window, which shows how much the dialog dims it.
                window.Content = new Border { Background = BrightBackdrop() };
                await CaptureAsync(window, directory, "new-project-backdrop");
                window.Content = null;

                // With a template of the user's chosen, whose format cannot be changed.
                string package = Path.Combine(NewLibraryFolder(), "Explainer.beutl");
                WriteTemplatePackage(package, ArrangedLayout());
                vm.AddUserTemplate(ProjectTemplateLibrary.TryRead(package)!, select: true);
                await CaptureAsync(window, directory, "new-project-user-template");
            }
        }
        finally
        {
            dialog.Hide();
            await shown;
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task A_user_template_deleted_from_its_menu_can_be_put_back_until_the_dialog_closes()
    {
        string library = NewLibraryFolder();
        string package = Path.Combine(library, "Explainer.beutl");
        WriteTemplatePackage(package, ArrangedLayout());
        CreateNewProjectViewModel vm = CreateViewModel(templateLibrary: new ProjectTemplateLibrary(library));
        await vm.TemplatesLoading;
        var window = new Window { Width = 1000, Height = 760 };
        window.Show();
        var dialog = new CreateNewProject { DataContext = vm };
        Task<FAContentDialogResult> shown = dialog.ShowAsync(window);
        string? directory = Environment.GetEnvironmentVariable("BEUTL_NEW_PROJECT_CAPTURE") is { Length: > 0 } capture
            ? capture
            : null;
        try
        {
            await SettleDialogAsync();
            Border bar = Part<Border>(dialog, "TemplateDeletedBar");
            Assert.That(bar.IsVisible, Is.False);

            // Delete from the card's menu: two clicks.
            Button more = Part<ListBox>(dialog, "UserTemplates").GetVisualDescendants().OfType<Button>()
                .Single(button => button.Classes.Contains("more"));
            more.Flyout!.ShowAt(more);
            await SettleDialogAsync();
            if (directory is not null)
                await CaptureAsync(window, directory, "new-project-template-menu");

            MenuItem delete = window.GetVisualDescendants().OfType<MenuItem>()
                .Single(item => Equals(item.Header, Strings.Delete));
            delete.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            more.Flyout.Hide();
            await SettleDialogAsync();
            Assert.Multiple(() =>
            {
                Assert.That(vm.VisibleUserTemplates, Is.Empty);
                Assert.That(bar.IsVisible, Is.True);
                Assert.That(File.Exists(package), Is.True);
            });
            if (directory is not null)
                await CaptureAsync(window, directory, "new-project-template-deleted");

            Button undo = bar.GetVisualDescendants().OfType<Button>().Single();
            undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await SettleDialogAsync();
            Assert.Multiple(() =>
            {
                Assert.That(vm.VisibleUserTemplates.Select(t => t.Name), Is.EqualTo(new[] { "Explainer" }));
                Assert.That(bar.IsVisible, Is.False);
            });

            vm.DeleteUserTemplate(vm.VisibleUserTemplates.Single());
        }
        finally
        {
            dialog.Hide();
            await shown;
            window.Close();
        }

        Assert.That(File.Exists(package), Is.False, "Closing the dialog makes the deletion final.");
    }

    // The template's fields cannot be edited, so a text left in them could not be corrected.
    [AvaloniaTest]
    public async Task A_template_replaces_a_text_that_is_no_number_also_by_the_number_from_before_it()
    {
        string package = Path.Combine(NewLibraryFolder(), "Explainer.beutl");
        WriteTemplatePackage(package);
        ProjectTemplateItem template = ProjectTemplateLibrary.TryRead(package)!;
        var window = new Window { Width = 1200, Height = 800 };
        window.Show();
        CreateNewProjectViewModel vm = CreateViewModel();
        var dialog = new CreateNewProject { DataContext = vm };
        Task<FAContentDialogResult> shown = dialog.ShowAsync(window);
        try
        {
            (vm.Width.Value, vm.Height.Value, vm.SampleRate.Value) = (template.Width, template.Height, template.SampleRate);
            await vm.Checking;
            await SettleDialogAsync();
            TextBox[] boxes =
            [
                .. dialog.GetVisualDescendants().OfType<Vector2Editor<int>>().Single().GetVisualDescendants().OfType<TextBox>(),
                Part<ComboBox>(dialog, "SampleRateBox").GetVisualDescendants().OfType<TextBox>().Single(),
            ];
            foreach (TextBox box in boxes)
            {
                box.Focus();
                box.SelectAll();
                window.KeyTextInput("abc");
                HeadlessTestHelpers.Settle();
            }

            Assert.That(boxes.Select(box => box.Text), Is.All.EqualTo("abc"));
            Assert.That(vm.CanCreate.Value, Is.False);

            vm.AddUserTemplate(template, select: true);
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(boxes.Select(box => box.Text), Is.EqualTo(new[] { "1280", "720", "48000" }));
                Assert.That((vm.Width.Value, vm.Height.Value, vm.SampleRate.Value), Is.EqualTo((1280, 720, 48000)));
                Assert.That(vm.CanCreate.Value, Is.True);
            });
        }
        finally
        {
            dialog.Hide();
            await shown;
            window.Close();
        }
    }

    private static ProjectTemplateItem BuiltIn(CreateNewProjectViewModel vm, string key)
        => vm.BuiltInTemplates.Single(t => t.Id == "builtin:" + key);

    private static CreateNewProjectViewModel CreateViewModel(
        ProjectService? projectService = null,
        string? location = null,
        ProjectTemplateLibrary? templateLibrary = null,
        IEnumerable<DockLayoutPresetItem>? savedLayouts = null,
        double windowWidth = 0)
    {
        return new CreateNewProjectViewModel(
            projectService ?? new ProjectService(TestShell.Configuration.ViewConfig, TestShell.FontManager, TestShell.Notifications, TestShell.Sessions),
            new NoGit(),
            TestShell.Configuration,
            location ?? NewLocation(),
            templateLibrary,
            savedLayouts: savedLayouts ?? [],
            windowWidth: windowWidth);
    }

    private static string NewLocation()
    {
        string location = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"new-project-{Guid.NewGuid():N}");
        Directory.CreateDirectory(location);
        return location;
    }

    private static string NewLibraryFolder()
    {
        string folder = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"project-templates-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        return folder;
    }

    // A package as the export writes it, with a 1280 x 720 scene at 24 fps, 48 kHz and 5.1 channels.
    // The view state of a scene that opens in the agent layout, which keeps no arrangement of its own.
    private const string AgentLayoutViewState = """{"builtin-dock-layout": "agent", "current-time": "00:00:00"}""";

    private static void WriteTemplatePackage(string path, string? sceneViewState = null)
    {
        using ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create);
        Write(zip, "Explainer.bep", """{"items": ["Explainer/Explainer.scene"], "$type": "[Beutl.Core]Beutl:Project"}""");
        Write(zip, "Explainer/Explainer.scene", """{"Width": 1280, "Height": 720, "FrameRate": "24", "SampleRate": 48000, "ChannelLayout": 2}""");
        if (sceneViewState is not null)
            Write(zip, "Explainer/.beutl/view-state/Explainer.config", sceneViewState);

        using var picture = new RenderTargetBitmap(new PixelSize(320, 180), new Vector(96, 96));
        using (DrawingContext context = picture.CreateDrawingContext())
        {
            var gradient = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Color.Parse("#1E3A8A"), 0), new GradientStop(Color.Parse("#DB2777"), 1) },
            };
            context.DrawRectangle(gradient, null, new Rect(0, 0, 320, 180));
        }

        using Stream stream = zip.CreateEntry(".beutl/thumbnails/Explainer.bep.png").Open();
        picture.Save(stream, PngBitmapEncoderOptions.Default);
    }

    // The settings scroll when the dock layouts take more room than is left, and the last layout can be selected.
    private static async Task AssertTheLastLayoutComesIntoViewAsync(CreateNewProject dialog)
    {
        ScrollViewer settings = Part<ScrollViewer>(dialog, "SettingsScroller");
        ListBox layouts = Part<ListBox>(dialog, "Layouts");
        // The frames of a row's first and last cards, which the scroller would cut if they reached past it.
        Rect first = Bounds(FrameOf(layouts.ContainerFromIndex(0)!), settings);
        Rect third = Bounds(FrameOf(layouts.ContainerFromIndex(2)!), settings);
        Assert.Multiple(() =>
        {
            Assert.That(settings.Extent.Height, Is.GreaterThan(settings.Viewport.Height), "The settings go past the room left.");
            Assert.That(first.Left, Is.GreaterThanOrEqualTo(0));
            Assert.That(third.Right, Is.LessThanOrEqualTo(settings.Bounds.Width));
        });

        settings.ScrollToEnd();
        await SettleDialogAsync();
        Control last = layouts.ContainerFromIndex(layouts.ItemCount - 1)!;
        Assert.That(Bounds(last, settings).Bottom, Is.LessThanOrEqualTo(settings.Viewport.Height + 0.5), "The last layout comes into view.");

        layouts.SelectedIndex = layouts.ItemCount - 1;
        Assert.That(((CreateNewProjectViewModel)dialog.DataContext!).SelectedLayout.Value, Is.SameAs(layouts.SelectedItem));
    }

    private static Border FrameOf(Control card)
        => card.GetVisualDescendants().OfType<Border>().Single(border => border.Classes.Contains("frame-ring"));

    private static Color? ThemeColor(string key, ThemeVariant variant)
        => Application.Current!.TryGetResource(key, variant, out object? value) ? value as Color? : null;

    private static LinearGradientBrush BrightBackdrop() => new()
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(Color.Parse("#2563EB"), 0),
            new GradientStop(Color.Parse("#DB2777"), 0.5),
            new GradientStop(Color.Parse("#F59E0B"), 1),
        },
    };

    // The window in the dark theme, which Beutl starts in, and in the light one.
    private static async Task CaptureAsync(Window window, string directory, string name)
    {
        foreach (ThemeVariant variant in (ThemeVariant[])[ThemeVariant.Dark, ThemeVariant.Light])
        {
            using (ThemeVariantScope.Use(variant))
            {
                window.RequestedThemeVariant = variant;
                await SettleDialogAsync();
                using Bitmap? frame = Avalonia.Headless.HeadlessWindowExtensions.CaptureRenderedFrame(window);
                frame!.Save(Path.Combine(directory, $"{name}-{variant}.png"), PngBitmapEncoderOptions.Default);
            }
        }

        window.RequestedThemeVariant = null;
    }

    private static void Write(ZipArchive zip, string name, string text)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name).Open());
        writer.Write(text);
    }

    // Replaces the view state of the package's scene.
    private static void SetSceneViewState(string packagePath, string viewState)
    {
        using ZipArchive zip = ZipFile.Open(packagePath, ZipArchiveMode.Update);
        ZipArchiveEntry scene = zip.Entries.Single(e => e.Name.EndsWith($".{EditorConstants.SceneFileExtension}", StringComparison.Ordinal));
        string directory = scene.FullName[..(scene.FullName.LastIndexOf('/') + 1)];
        string name = $"{directory}{EditorConstants.BeutlFolder}/{EditorConstants.ViewStateFolder}/{Path.GetFileNameWithoutExtension(scene.Name)}.config";
        zip.GetEntry(name)?.Delete();
        Write(zip, name, viewState);
    }

    // A scene view state with an arrangement of the user's: the agent, the preview over the timeline, and a tool.
    private static string ArrangedLayout()
    {
        static JsonObject Dock(double proportion, JsonObject tool)
            => new() { ["$type"] = "tool_dock", ["proportion"] = proportion, ["tools"] = new JsonArray(tool) };

        static JsonObject Tool(Type? extension)
        {
            var tool = new JsonObject { ["$type"] = "tool" };
            if (extension is not null)
            {
                var discriminator = new JsonObject();
                discriminator.WriteDiscriminator(extension);
                tool["extension"] = discriminator;
            }

            return tool;
        }

        var center = new JsonObject
        {
            ["$type"] = "proportional",
            ["orientation"] = "vertical",
            ["proportion"] = 0.5,
            ["children"] = new JsonArray(
                Dock(0.6, new JsonObject { ["$type"] = "player" }),
                new JsonObject { ["$type"] = "splitter" },
                Dock(0.4, Tool(typeof(TimelineTabExtension)))),
        };
        return new JsonObject
        {
            ["DockLayout"] = new JsonObject
            {
                ["$type"] = "root",
                ["children"] = new JsonArray(new JsonObject
                {
                    ["$type"] = "proportional",
                    ["orientation"] = "horizontal",
                    ["children"] = new JsonArray(
                        Dock(0.25, Tool(typeof(AgentTabExtension))),
                        new JsonObject { ["$type"] = "splitter" },
                        center,
                        new JsonObject { ["$type"] = "splitter" },
                        Dock(0.25, Tool(null))),
                }),
            },
        }.ToJsonString();
    }

    // A real export of an 800 x 600 project.
    private static async Task ExportTemplateAsync(string packagePath)
    {
        string source = NewLocation();
        Project project = (await TestShell.Project.CreateProject(800, 600, new Rational(30), 44100, "Sample", source))!;
        ExportResult result = await ProjectPackageService.Current.ExportAsync(
            project, TestShell.FontManager, TestShell.Decoders, packagePath);
        Assert.That(result.Success, Is.True);
        await TestReset.ResetShellAsync();
    }

    private static Type[] ToolsIn(EditViewModel editor, DockAnchor anchor)
    {
        return editor.DockHost.Factory.GetAnchoredDock(anchor)?.VisibleDockables?
                   .OfType<BeutlToolDockable>()
                   .Select(tool => tool.ToolContext.Extension.GetType())
                   .ToArray()
               ?? [];
    }

    // The tree of a sketch, with the shares rounded so the factory's and the sketch's agree.
    private static string Describe(DockSketchNode node) => node switch
    {
        DockSketchPane pane => pane.Kind.ToString(),
        DockSketchSplit split => (split.IsHorizontal ? "H(" : "V(")
                                 + string.Join(",", split.Children.Select(child =>
                                     $"{Math.Round(child.Proportion / split.Children.Sum(c => c.Proportion), 2)}:{Describe(child)}"))
                                 + ")",
        _ => "?",
    };

    private static async Task SettleDialogAsync()
    {
        HeadlessTestHelpers.Render(4);
        await Task.Delay(300);
        HeadlessTestHelpers.Render(4);
    }

    private static T Part<T>(Control control, string name) where T : Control
        => control.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);

    private static Rect Bounds(Control control, Visual relativeTo)
        => new(control.TranslatePoint(default, relativeTo)!.Value, control.Bounds.Size);

    private sealed class NoGit : IProjectVersionControlInitializer
    {
        public Task<GitAvailability> GetAvailabilityAsync(CancellationToken cancellationToken)
            => Task.FromResult(GitAvailability.NotInstalled);

        public Task<bool> InitializeCurrentProjectAsync(Project expectedProject, CancellationToken cancellationToken)
            => Task.FromResult(false);

        public INewProjectVersionControlSetup BeginNewProject()
            => throw new InvalidOperationException("Git is not available.");
    }
}
