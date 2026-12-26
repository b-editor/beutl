using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.ObjectPropertyTab.ViewModels;
using Beutl.Editor.Components.ObjectPropertyTab.Views;
using Beutl.Editor.Components.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Components.SceneSettingsTab.ViewModels;
using Beutl.Editor.Components.SceneSettingsTab.Views;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Dock;
using Beutl.Views;
using Dock.Model.Core;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using static Beutl.HeadlessUITests.PropertyLinkTestSupport;
using TextBlock = Avalonia.Controls.TextBlock;

namespace Beutl.HeadlessUITests;

// Picking property rows by clicking them to make scene inputs or connect them to one.
[TestFixture]
[NonParallelizable]
public sealed class SceneInputPickingTests
{
    [AvaloniaTest]
    public async Task Adding_inputs_shows_the_prompt_in_both_tabs_links_two_rows_and_ends_on_escape()
    {
        using PickingHost host = await PickingHost.OpenAsync();
        var holder = (PickingHolder)host.SourceObject;
        IPropertyLinkSelection selection = Selection(host.Editor);
        int before = host.Editor.HistoryManager.UndoCount;

        await ClickAddInputAsync(host);

        RevealHost propertyPrompt = GetPrompt(host.PropertyView);
        RevealHost settingsPrompt = GetPrompt(host.SettingsView);
        Assert.Multiple(() =>
        {
            Assert.That(selection.IsSelectingLinkTarget.Value, Is.True);
            Assert.That(selection.Picker, Is.Not.Null);
            Assert.That(propertyPrompt.IsOpen, Is.True);
            Assert.That(settingsPrompt.IsOpen, Is.True);
            Assert.That(PromptText(propertyPrompt), Is.EqualTo(MessageStrings.SceneInputs_PickNew));
            Assert.That(PromptText(settingsPrompt), Is.EqualTo(MessageStrings.SceneInputs_PickNew));
            Assert.That(DoneButton(propertyPrompt).IsVisible, Is.True);
            Assert.That(DoneButton(settingsPrompt).IsVisible, Is.True);
        });

        await ClickRowAsync(host, holder.Number);
        SceneInput first = host.Scene.Inputs.Single();
        Assert.Multiple(() =>
        {
            Assert.That(first.Name.Value, Is.EqualTo($"Source {Property.GetLocalizedName(holder.Number)}"));
            Assert.That(first.PropertyNames, Is.EqualTo(new[] { nameof(PickingHolder.Number) }));
            Assert.That(first.Holder.Value, Is.InstanceOf<PickingHolder>());
            Assert.That(
                ((IReferenceExpression)holder.Number.Expression!).ObjectId,
                Is.EqualTo(first.Holder.Value!.Id.Value)
            );
            Assert.That(host.Editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
            Assert.That(selection.IsSelectingLinkTarget.Value, Is.True);
            Assert.That(selection.Picker, Is.Not.Null);
        });

        await ClickRowAsync(host, holder.Other);
        Assert.Multiple(() =>
        {
            Assert.That(host.Scene.Inputs, Has.Count.EqualTo(2));
            SceneInput second = host.Scene.Inputs[1];
            Assert.That(second.Name.Value, Is.EqualTo($"Source {Property.GetLocalizedName(holder.Other)}"));
            Assert.That(second.PropertyNames, Is.EqualTo(new[] { nameof(PickingHolder.Other) }));
            Assert.That(
                ((IReferenceExpression)holder.Other.Expression!).ObjectId,
                Is.EqualTo(second.Holder.Value!.Id.Value)
            );
            Assert.That(host.Editor.HistoryManager.UndoCount, Is.EqualTo(before + 2));
            Assert.That(selection.IsSelectingLinkTarget.Value, Is.True);
        });

        PressEscape(host.PropertyWindow);
        await SettleBothAsync(host);
        Assert.Multiple(() =>
        {
            Assert.That(selection.IsSelectingLinkTarget.Value, Is.False);
            Assert.That(selection.Picker, Is.Null);
            Assert.That(propertyPrompt.IsOpen, Is.False);
            Assert.That(settingsPrompt.IsOpen, Is.False);
            Assert.That(
                PromptText(propertyPrompt),
                Is.EqualTo(MessageStrings.SceneInputs_PickNew),
                "The prompt keeps its text while it closes."
            );
            Assert.That(
                DoneButton(propertyPrompt).IsVisible,
                Is.True,
                "The Done button is not taken away while the prompt closes."
            );
        });
    }

    [AvaloniaTest]
    public async Task A_click_on_the_joined_size_row_of_a_rect_shape_makes_one_input()
    {
        using PickingHost host = await PickingHost.OpenAsync(() => new RectShape());
        var shape = (RectShape)host.SourceObject;
        int before = host.Editor.HistoryManager.UndoCount;

        await ClickAddInputAsync(host);
        await ClickRowAsync(host, shape.Width);

        SceneInput input = host.Scene.Inputs.Single();
        Assert.Multiple(() =>
        {
            Assert.That(input.Name.Value, Is.EqualTo($"Source {Strings.Size}"));
            Assert.That(input.PropertyNames, Is.EqualTo(new[] { nameof(RectShape.Width), nameof(RectShape.Height) }));
            Assert.That(input.Holder.Value, Is.InstanceOf<RectShape>());
            Assert.That(
                ((IReferenceExpression)shape.Width.Expression!).ObjectId,
                Is.EqualTo(input.Holder.Value!.Id.Value)
            );
            Assert.That(
                ((IReferenceExpression)shape.Height.Expression!).ObjectId,
                Is.EqualTo(input.Holder.Value!.Id.Value)
            );
            Assert.That(host.Editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
            Assert.That(Selection(host.Editor).IsSelectingLinkTarget.Value, Is.True);
        });
    }

    [AvaloniaTest]
    public async Task Opening_the_fill_section_keeps_picking_and_clicking_its_color_makes_an_input()
    {
        using PickingHost host = await PickingHost.OpenAsync(() =>
            new RectShape { Fill = { Value = new SolidColorBrush(Colors.White) } }
        );
        var shape = (RectShape)host.SourceObject;
        var brush = (SolidColorBrush)shape.Fill.Value!;
        IPropertyLinkSelection selection = Selection(host.Editor);
        int before = host.Editor.HistoryManager.UndoCount;

        await ClickAddInputAsync(host);
        BrushEditor fillEditor = host
            .PropertyView.GetVisualDescendants()
            .OfType<BrushEditor>()
            .Single(editor =>
                editor.DataContext is PropertyEditorViewModel model
                && model.EngineProperties.Any(property => ReferenceEquals(property, shape.Fill))
            );
        ToggleButton expand = fillEditor.FindControl<ToggleButton>("expandToggle")!;
        expand.BringIntoView();
        HeadlessTestHelpers.Render(3);
        await RevealHostTests.UntilSettled(host.PropertyView);

        HeadlessTestHelpers.Click(expand);
        await RevealHostTests.UntilSettled(host.PropertyView);
        Assert.That(selection.IsSelectingLinkTarget.Value, Is.True, "A press on a section does not end picking.");

        await ClickRowAsync(host, brush.Color);

        SceneInput input = host.Scene.Inputs.Single();
        Assert.Multiple(() =>
        {
            Assert.That(input.PropertyNames, Is.EqualTo(new[] { nameof(SolidColorBrush.Color) }));
            Assert.That(input.Holder.Value, Is.InstanceOf<SolidColorBrush>());
            Assert.That(
                ((IReferenceExpression)brush.Color.Expression!).ObjectId,
                Is.EqualTo(input.Holder.Value!.Id.Value)
            );
            Assert.That(host.Editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
            Assert.That(selection.IsSelectingLinkTarget.Value, Is.True);
        });
    }

    [AvaloniaTest]
    public async Task Connect_properties_closes_the_popup_takes_only_matching_types_and_survives_another_element()
    {
        using PickingHost host = await PickingHost.OpenAsync(() => new PickingHolder(), () => new PickingHolder());
        var source = (PickingHolder)host.SourceObject;
        var target = (PickingHolder)host.OtherObject!;
        SceneInput input = await CreateInputAsync(host, [source.Color], "Title Color");
        IPropertyLinkSelection selection = Selection(host.Editor);
        int before = host.Editor.HistoryManager.UndoCount;

        Popup popup = await OpenConnectionsPopupAsync(host, input);
        await ClickConnectPropertiesAsync(host, popup);

        string expectedPrompt = string.Format(
            CultureInfo.CurrentCulture,
            MessageStrings.SceneInput_PickConnections,
            input.Name.Value
        );
        RevealHost propertyPrompt = GetPrompt(host.PropertyView);
        RevealHost settingsPrompt = GetPrompt(host.SettingsView);
        Assert.Multiple(() =>
        {
            Assert.That(popup.IsOpen, Is.False, "Connect Properties closes the popup.");
            Assert.That(selection.IsSelectingLinkTarget.Value, Is.True);
            Assert.That(selection.Picker, Is.Not.Null);
            Assert.That(propertyPrompt.IsOpen, Is.True);
            Assert.That(settingsPrompt.IsOpen, Is.True);
            Assert.That(PromptText(propertyPrompt), Is.EqualTo(expectedPrompt));
            Assert.That(PromptText(settingsPrompt), Is.EqualTo(expectedPrompt));
            Assert.That(DoneButton(propertyPrompt).IsVisible, Is.True);
        });

        int undoBeforeClicks = host.Editor.HistoryManager.UndoCount;
        await ClickRowAsync(host, source.Number);
        Assert.Multiple(() =>
        {
            Assert.That(source.Number.HasExpression, Is.False, "A row of another type changes nothing.");
            Assert.That(host.Editor.HistoryManager.UndoCount, Is.EqualTo(undoBeforeClicks));
            Assert.That(selection.IsSelectingLinkTarget.Value, Is.True);
        });
        await ClickRowAsync(host, source.Color);
        Assert.Multiple(() =>
        {
            Assert.That(
                ((IReferenceExpression)source.Color.Expression!).ObjectId,
                Is.EqualTo(input.Holder.Value!.Id.Value)
            );
            Assert.That(
                host.Editor.HistoryManager.UndoCount,
                Is.EqualTo(undoBeforeClicks),
                "A row that follows the input already changes nothing."
            );
            Assert.That(selection.IsSelectingLinkTarget.Value, Is.True);
        });

        host.Editor.GetRequiredService<IEditorSelection>().Select(host.OtherElement);
        HeadlessTestHelpers.Settle();
        await RevealHostTests.UntilSettled(host.PropertyView);
        Assert.Multiple(() =>
        {
            Assert.That(selection.IsSelectingLinkTarget.Value, Is.True, "Selecting another element keeps picking.");
            Assert.That(selection.Picker, Is.Not.Null);
        });

        await ClickRowAsync(host, target.Color);
        Assert.Multiple(() =>
        {
            Assert.That(
                ((IReferenceExpression)target.Color.Expression!).ObjectId,
                Is.EqualTo(input.Holder.Value!.Id.Value)
            );
            Assert.That(host.Editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
            Assert.That(selection.IsSelectingLinkTarget.Value, Is.True);
        });
    }

    [AvaloniaTest]
    public async Task Rows_that_cannot_be_taken_fade_and_a_linked_row_fades_after_the_click()
    {
        using PickingHost host = await PickingHost.OpenAsync(() => new PickingHolder(), () => new PickingHolder());
        var source = (PickingHolder)host.SourceObject;
        var locked = (PickingHolder)host.OtherObject!;
        SceneInput numberInput = await CreateInputAsync(host, [source.Number], "Number");
        IPropertyLinkSelection selection = Selection(host.Editor);

        await ClickAddInputAsync(host);
        FinishFade(host.PropertyWindow);

        PropertyLinkRow numberRow = RowWrapperOf(host.PropertyView, source.Number);
        PropertyLinkRow otherRow = RowWrapperOf(host.PropertyView, source.Other);
        PropertyLinkRow colorRow = RowWrapperOf(host.PropertyView, source.Color);
        Assert.Multiple(() =>
        {
            Assert.That(selection.CanLinkTo(ModelOf(numberRow)), Is.False);
            Assert.That(selection.CanLinkTo(ModelOf(otherRow)), Is.True);
            Assert.That(numberRow.Editor.Opacity, Is.EqualTo(0.4).Within(0.01), "A row following an input fades.");
            Assert.That(DisplayedEditorOf(host.PropertyView, source.Number).Opacity, Is.EqualTo(0.4).Within(0.01));
            Assert.That(OverlayOf(numberRow.Editor).Opacity, Is.EqualTo(1), "The overlay does not fade.");
            Assert.That(otherRow.Editor.Opacity, Is.EqualTo(1));
            Assert.That(colorRow.Editor.Opacity, Is.EqualTo(1));
        });

        int before = host.Editor.HistoryManager.UndoCount;
        await ClickRowAsync(host, source.Other);
        FinishFade(host.PropertyWindow);
        Assert.Multiple(() =>
        {
            Assert.That(host.Scene.Inputs, Has.Count.EqualTo(2));
            Assert.That(host.Editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
            Assert.That(selection.IsSelectingLinkTarget.Value, Is.True);
            Assert.That(
                RowWrapperOf(host.PropertyView, source.Other).Editor.Opacity,
                Is.EqualTo(0.4).Within(0.01),
                "A row fades after the click that linked it."
            );
            Assert.That(DisplayedEditorOf(host.PropertyView, source.Other).Opacity, Is.EqualTo(0.4).Within(0.01));
            Assert.That(RowWrapperOf(host.PropertyView, source.Color).Editor.Opacity, Is.EqualTo(1));
        });

        host.OtherElement!.IsLocked.Value = true;
        host.Editor.HistoryManager.Commit("lock");
        host.Editor.GetRequiredService<IEditorSelection>().Select(host.OtherElement);
        HeadlessTestHelpers.Settle();
        await ScrollToRowAsync(host.PropertyView, locked.Number);
        await RevealHostTests.UntilSettled(host.PropertyView);
        FinishFade(host.PropertyWindow);
        Assert.Multiple(() =>
        {
            Assert.That(selection.IsSelectingLinkTarget.Value, Is.True);
            Assert.That(RowWrapperOf(host.PropertyView, locked.Number).Editor.Opacity, Is.EqualTo(0.4).Within(0.01));
            Assert.That(RowWrapperOf(host.PropertyView, locked.Other).Editor.Opacity, Is.EqualTo(0.4).Within(0.01));
            Assert.That(RowWrapperOf(host.PropertyView, locked.Color).Editor.Opacity, Is.EqualTo(0.4).Within(0.01));
            Assert.That(
                selection.CanLinkTo(ModelOf(RowWrapperOf(host.PropertyView, locked.Number))),
                Is.False,
                "A row of a locked element cannot be taken."
            );
        });

        host.Editor.GetRequiredService<IEditorSelection>().Select(host.SourceElement);
        HeadlessTestHelpers.Settle();
        await ScrollToRowAsync(host.PropertyView, source.Color);
        await RevealHostTests.UntilSettled(host.PropertyView);
        FinishFade(host.PropertyWindow);
        Assert.Multiple(() =>
        {
            Assert.That(selection.IsSelectingLinkTarget.Value, Is.True);
            Assert.That(RowWrapperOf(host.PropertyView, source.Other).Editor.Opacity, Is.EqualTo(0.4).Within(0.01));
            Assert.That(RowWrapperOf(host.PropertyView, source.Color).Editor.Opacity, Is.EqualTo(1));
        });

        PressEscape(host.PropertyWindow);
        await SettleBothAsync(host);

        Popup popup = await OpenConnectionsPopupAsync(host, numberInput);
        await ClickConnectPropertiesAsync(host, popup);
        FinishFade(host.PropertyWindow);
        PropertyLinkRow connectedRow = RowWrapperOf(host.PropertyView, source.Number);
        PropertyLinkRow otherInputRow = RowWrapperOf(host.PropertyView, source.Other);
        PropertyLinkRow otherTypeRow = RowWrapperOf(host.PropertyView, source.Color);
        int beforeConnectClick = host.Editor.HistoryManager.UndoCount;
        await ClickRowAsync(host, source.Number);
        Assert.Multiple(() =>
        {
            Assert.That(
                selection.CanLinkTo(ModelOf(connectedRow)),
                Is.False,
                "A row following the input already cannot be taken."
            );
            Assert.That(
                selection.CanLinkTo(ModelOf(otherInputRow)),
                Is.True,
                "A row following another input can be taken."
            );
            Assert.That(selection.CanLinkTo(ModelOf(otherTypeRow)), Is.False);
            Assert.That(connectedRow.Editor.Opacity, Is.EqualTo(0.4).Within(0.01));
            Assert.That(otherInputRow.Editor.Opacity, Is.EqualTo(1));
            Assert.That(otherTypeRow.Editor.Opacity, Is.EqualTo(0.4).Within(0.01));
            Assert.That(host.Editor.HistoryManager.UndoCount, Is.EqualTo(beforeConnectClick));
            Assert.That(selection.IsSelectingLinkTarget.Value, Is.True);
        });
    }

    [AvaloniaTest]
    public async Task A_row_following_another_input_follows_the_new_one_after_a_click()
    {
        using PickingHost host = await PickingHost.OpenAsync();
        var holder = (PickingHolder)host.SourceObject;
        SceneInput first = await CreateInputAsync(host, [holder.Number], "First");
        SceneInput second = await CreateInputAsync(host, [holder.Other], "Second");
        IPropertyLinkSelection selection = Selection(host.Editor);
        int before = host.Editor.HistoryManager.UndoCount;

        Popup popup = await OpenConnectionsPopupAsync(host, first);
        await ClickConnectPropertiesAsync(host, popup);
        await ClickRowAsync(host, holder.Other);

        Assert.Multiple(() =>
        {
            Assert.That(
                ((IReferenceExpression)holder.Other.Expression!).ObjectId,
                Is.EqualTo(first.Holder.Value!.Id.Value)
            );
            Assert.That(
                ((IReferenceExpression)holder.Other.Expression!).PropertyPath,
                Is.EqualTo(nameof(PickingHolder.Number))
            );
            Assert.That(
                ((IReferenceExpression)holder.Number.Expression!).ObjectId,
                Is.EqualTo(first.Holder.Value!.Id.Value)
            );
            Assert.That(SceneInputOperations.FindFollowed([holder.Other]), Is.SameAs(first));
            Assert.That(SceneInputOperations.FindFollowed([holder.Other]), Is.Not.SameAs(second));
            Assert.That(host.Editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
            Assert.That(selection.IsSelectingLinkTarget.Value, Is.True);
        });
    }

    [AvaloniaTest]
    public async Task With_docked_tabs_picking_brings_the_property_tab_forward_and_its_end_brings_scene_settings_back()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            "scene-input-picking-dock",
            duration: MediaTime.FromSeconds(6)
        );
        Element element = (
            await TestShell.AddElementAsync(editor, () => new RectShape(), MediaTime.Zero, MediaTime.FromSeconds(5))
        ).Elements.Single();
        element.Name.Value = "Source";
        editor.HistoryManager.Commit("test setup");
        var window = new Window
        {
            Content = new EditView { DataContext = editor },
            Width = 1280,
            Height = 900,
            RequestedThemeVariant = ThemeVariant.Light,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(5);
            IEditorSelection selection = editor.GetRequiredService<IEditorSelection>();
            selection.Select(element);
            HeadlessTestHelpers.Settle();
            HeadlessTestHelpers.Render(3);
            editor.DockHost.OpenToolTab(new SceneSettingsTabViewModel(editor));
            HeadlessTestHelpers.Settle();
            HeadlessTestHelpers.Render(5);

            BeutlToolDockable settingsTool = editor
                .DockHost.Factory.EnumerateTools()
                .Single(tool => tool.ToolContext is SceneSettingsTabViewModel);
            BeutlToolDockable propertyTool = editor
                .DockHost.Factory.EnumerateTools()
                .Single(tool => tool.ToolContext is ElementPropertyTabViewModel);
            Assert.Multiple(() =>
            {
                Assert.That(propertyTool.Owner, Is.SameAs(settingsTool.Owner), "Both tabs share a dock.");
                Assert.That(
                    FrontTool(settingsTool),
                    Is.SameAs(settingsTool.ToolContext),
                    "Scene Settings starts in front."
                );
            });

            await ClickAddInputDockedAsync(window);
            Assert.Multiple(() =>
            {
                Assert.That(Selection(editor).IsSelectingLinkTarget.Value, Is.True);
                Assert.That(
                    FrontTool(settingsTool),
                    Is.SameAs(propertyTool.ToolContext),
                    "+ brings the property tab to the front."
                );
            });
            ElementPropertyTabView propertyView = Visible<ElementPropertyTabView>(window);
            RevealHost propertyPrompt = GetPrompt(propertyView);
            Assert.Multiple(() =>
            {
                Assert.That(propertyPrompt.IsOpen, Is.True);
                Assert.That(DoneButton(propertyPrompt).IsVisible, Is.True);
            });

            HeadlessTestHelpers.Click(DoneButton(propertyPrompt));
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return !Selection(editor).IsSelectingLinkTarget.Value
                        && ReferenceEquals(FrontTool(settingsTool), settingsTool.ToolContext);
                },
                message: "Done did not end picking or bring Scene Settings back."
            );
            HeadlessTestHelpers.Render(5);
            Assert.Multiple(() =>
            {
                Assert.That(Selection(editor).IsSelectingLinkTarget.Value, Is.False);
                Assert.That(FrontTool(settingsTool), Is.SameAs(settingsTool.ToolContext));
                Assert.That(GetPrompt(Visible<SceneSettingsTabView>(window)).IsOpen, Is.False);
            });

            var shape = (RectShape)element.Objects[0];
            SceneInput input = SceneInputOperations.Create(scene, [shape.Opacity], MediaTime.Zero);
            editor.HistoryManager.Commit("test setup");
            Popup popup = await OpenConnectionsPopupAsync(window, Visible<SceneSettingsTabView>(window), input);
            await ClickConnectPropertiesAsync(editor, popup);
            Assert.That(
                FrontTool(settingsTool),
                Is.SameAs(propertyTool.ToolContext),
                "Connect Properties brings the property tab to the front."
            );
            PressEscape(window);
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return !Selection(editor).IsSelectingLinkTarget.Value
                        && ReferenceEquals(FrontTool(settingsTool), settingsTool.ToolContext);
                },
                message: "Esc did not end picking or bring Scene Settings back."
            );
            HeadlessTestHelpers.Render(5);
            ScrollViewer scroll = Visible<SceneSettingsTabView>(window)
                .FindControl<ScrollViewer>("SettingsScrollViewer")!;
            SceneInputItemView lastRow = scroll.GetVisualDescendants().OfType<SceneInputItemView>().Last();
            Assert.Multiple(() =>
            {
                Assert.That(
                    scroll.Extent.Height,
                    Is.GreaterThan(scroll.Viewport.Height),
                    "The list lies below the fold."
                );
                Assert.That(
                    lastRow.TranslatePoint(default, scroll)!.Value.Y + lastRow.Bounds.Height,
                    Is.LessThanOrEqualTo(scroll.Viewport.Height + 0.001),
                    "The list is in view at the end."
                );
            });
            HeadlessCapture.SaveIfRequested(window, nameof(SceneInputPickingTests), "docked-after-picking");

            await ClickAddInputDockedAsync(window);
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return Selection(editor).IsSelectingLinkTarget.Value
                        && ReferenceEquals(FrontTool(propertyTool), propertyTool.ToolContext);
                },
                message: "The property tab did not come to the front again."
            );
            editor.CloseToolTab((IToolContext)propertyTool.ToolContext);
            HeadlessTestHelpers.Render(5);
            Assert.Multiple(() =>
            {
                Assert.That(
                    Selection(editor).IsSelectingLinkTarget.Value,
                    Is.False,
                    "Closing the property tab ends picking."
                );
                Assert.That(Selection(editor).Picker, Is.Null);
                Assert.That(editor.FindToolTab<SceneSettingsTabViewModel>(), Is.Not.Null);
                Assert.That(
                    FrontTool(settingsTool),
                    Is.Not.SameAs(settingsTool.ToolContext),
                    $"Closing the property tab must not bring Scene Settings to the front (was {FrontTool(settingsTool)?.GetType().Name})."
                );
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
            await TestReset.ResetShellAsync();
        }
    }

    // Selecting an element shows it in both property tabs, one after the other in the dock they share.
    [AvaloniaTest]
    public async Task Picking_goes_on_while_one_property_tab_takes_the_place_of_the_other_and_ends_without_either()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            "scene-input-picking-two-tabs",
            duration: MediaTime.FromSeconds(6)
        );
        Element first = (
            await TestShell.AddElementAsync(
                editor,
                () => new RectShape(),
                MediaTime.Zero,
                MediaTime.FromSeconds(5),
                layer: 0
            )
        ).Elements.Single();
        Element second = (
            await TestShell.AddElementAsync(
                editor,
                () => new RectShape(),
                MediaTime.Zero,
                MediaTime.FromSeconds(5),
                layer: 1
            )
        ).Elements.Single();
        editor.HistoryManager.Commit("test setup");
        var window = new Window
        {
            Content = new EditView { DataContext = editor },
            Width = 1280,
            Height = 900,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(5);
            IEditorSelection selection = editor.GetRequiredService<IEditorSelection>();
            selection.Select(first);
            ObjectPropertyTabViewModel.Open(editor, first.Objects[0], null);
            editor.DockHost.OpenToolTab(new SceneSettingsTabViewModel(editor));
            HeadlessTestHelpers.Render(5);
            BeutlToolDockable[] tools = [.. editor.DockHost.Factory.EnumerateTools()];
            BeutlToolDockable elementTool = tools.Single(tool => tool.ToolContext is ElementPropertyTabViewModel);
            BeutlToolDockable objectTool = tools.Single(tool => tool.ToolContext is ObjectPropertyTabViewModel);
            Assert.That(objectTool.Owner, Is.SameAs(elementTool.Owner), "The property tabs share a dock.");

            SceneInputPicker.Start(editor, scene, null);
            HeadlessTestHelpers.Render(5);
            Assert.Multiple(() =>
            {
                Assert.That(Selection(editor).Picker, Is.Not.Null);
                Assert.That(FrontTool(elementTool), Is.SameAs(elementTool.ToolContext));
            });

            selection.Select(second);
            HeadlessTestHelpers.Render(5);
            Assert.Multiple(() =>
            {
                Assert.That(Selection(editor).Picker, Is.Not.Null, "Selecting another element ended the picking.");
                Assert.That(FrontTool(elementTool), Is.SameAs(elementTool.ToolContext));
                Assert.That(GetPrompt(Visible<ElementPropertyTabView>(window)).IsOpen, Is.True);
            });

            editor.DockHost.OpenToolTab((IToolContext)objectTool.ToolContext);
            HeadlessTestHelpers.Render(5);
            Assert.Multiple(() =>
            {
                Assert.That(Selection(editor).Picker, Is.Not.Null, "The other property tab has rows to click too.");
                Assert.That(GetPrompt(Visible<ObjectPropertyTabView>(window)).IsOpen, Is.True);
            });

            editor.DockHost.OpenToolTab(editor.FindToolTab<SceneSettingsTabViewModel>()!);
            HeadlessTestHelpers.Render(5);
            Assert.That(Selection(editor).IsSelectingLinkTarget.Value, Is.False, "No rows to click are left.");
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
            await TestReset.ResetShellAsync();
        }
    }

    // An agent can let the value of one input follow another input.
    [AvaloniaTest]
    public async Task A_connection_in_another_input_shows_its_row_whose_menu_unlinks_it()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            "scene-input-other-input",
            duration: MediaTime.FromSeconds(6)
        );
        var shape = new RectShape { Opacity = { Value = 40 } };
        await TestShell.AddElementAsync(editor, () => shape, MediaTime.Zero, MediaTime.FromSeconds(5));
        SceneInput[] inputs =
        [
            .. Enumerable.Range(0, 20).Select(_ => SceneInputOperations.Create(scene, [shape.Opacity], MediaTime.Zero)),
        ];
        SceneInput followed = inputs[0];
        ((RectShape)followed.Holder.Value!).Opacity.Value = 25;
        SceneInput follower = inputs[^1];
        var value = (IExpressionProperty<float>)follower.GetValueProperties().Single();
        value.Expression = new ReferenceExpression<float>(followed.Holder.Value!.Id.Value, nameof(RectShape.Opacity));
        editor.HistoryManager.Commit("test setup");
        var window = new Window
        {
            Content = new EditView { DataContext = editor },
            Width = 1280,
            Height = 900,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(5);
            editor.DockHost.OpenToolTab(new SceneSettingsTabViewModel(editor));
            HeadlessTestHelpers.Render(5);
            SceneSettingsTabView view = Visible<SceneSettingsTabView>(window);
            ScrollViewer scroll = view.FindControl<ScrollViewer>("SettingsScrollViewer")!;
            SceneInputItemView followerRow = await SceneInputRowOfAsync(view, follower);
            Popup popup = await OpenConnectionsPopupAsync(window, view, followed);
            Assert.That(IsInView(), Is.False, "The row of the first input is far above.");

            HeadlessTestHelpers.Click(
                popup.Child!.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "entryButton")
            );
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return !popup.IsOpen && IsInView();
                },
                message: "The row of the other input did not come into view."
            );

            Button menuButton = MenuButtonOf(MenuOf(followerRow));
            HeadlessTestHelpers.Click(menuButton);
            HeadlessTestHelpers.Render(2);
            FAMenuFlyoutItem unlink = ((FAMenuFlyout)menuButton.ContextFlyout!)
                .Items.OfType<FAMenuFlyoutItem>()
                .Single(item => item.Name == "unlinkSceneInputItem");
            Assert.That(unlink.IsVisible, Is.True);
            HeadlessTestHelpers.Click(unlink);
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(value.HasExpression, Is.False);
                Assert.That(value.Value, Is.EqualTo(25f));
            });

            bool IsInView()
            {
                double top = followerRow.TranslatePoint(default, scroll)!.Value.Y;
                return top >= 0 && top + followerRow.Bounds.Height <= scroll.Viewport.Height + 0.001;
            }
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_second_press_on_plus_ends_picking()
    {
        using PickingHost host = await PickingHost.OpenAsync();
        IPropertyLinkSelection selection = Selection(host.Editor);

        await ClickAddInputAsync(host);
        RevealHost propertyPrompt = GetPrompt(host.PropertyView);
        RevealHost settingsPrompt = GetPrompt(host.SettingsView);
        Assert.Multiple(() =>
        {
            Assert.That(selection.IsSelectingLinkTarget.Value, Is.True);
            Assert.That(propertyPrompt.IsOpen, Is.True);
            Assert.That(settingsPrompt.IsOpen, Is.True);
        });

        await ClickAddInputAsync(host);
        Assert.Multiple(() =>
        {
            Assert.That(selection.IsSelectingLinkTarget.Value, Is.False);
            Assert.That(selection.Picker, Is.Null);
            Assert.That(propertyPrompt.IsOpen, Is.False);
            Assert.That(settingsPrompt.IsOpen, Is.False);
        });
    }

    [AvaloniaTest]
    public async Task Link_to_another_property_still_ends_on_a_click_or_a_press_beside_the_rows()
    {
        using PickingHost host = await PickingHost.OpenAsync();
        var holder = (PickingHolder)host.SourceObject;
        IPropertyLinkSelection selection = Selection(host.Editor);
        int before = host.Editor.HistoryManager.UndoCount;

        await StartLinkAsync(host, holder.Number);
        FinishFade(host.PropertyWindow);
        RevealHost prompt = GetPrompt(host.PropertyView);
        Assert.Multiple(() =>
        {
            Assert.That(selection.IsSelectingLinkTarget.Value, Is.True);
            Assert.That(prompt.IsOpen, Is.True);
            Assert.That(PromptText(prompt), Is.EqualTo(Strings.LinkToAnotherProperty_Prompt));
            Assert.That(DoneButton(prompt).IsVisible, Is.False, "Link to Another Property has no Done button.");
            Assert.That(
                RowWrapperOf(host.PropertyView, holder.Number).Editor.Opacity,
                Is.EqualTo(1),
                "The source row does not fade."
            );
            Assert.That(
                RowWrapperOf(host.PropertyView, holder.Color).Editor.Opacity,
                Is.EqualTo(0.4).Within(0.01),
                "A row of another type fades."
            );
            Assert.That(RowWrapperOf(host.PropertyView, holder.Other).Editor.Opacity, Is.EqualTo(1));
        });

        await ClickRowAsync(host, holder.Other);
        Assert.Multiple(() =>
        {
            Assert.That(selection.IsSelectingLinkTarget.Value, Is.False, "One click ends the link selection.");
            Assert.That(holder.Number.Evaluate(new EvaluationContext(MediaTime.Zero)), Is.EqualTo(holder.Other.Value));
            Assert.That(host.Editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
            Assert.That(prompt.IsOpen, Is.False);
        });

        await StartLinkAsync(host, holder.Number);
        EngineObjectPropertyView objectView = host
            .PropertyView.GetVisualDescendants()
            .OfType<EngineObjectPropertyView>()
            .First(view =>
                view.DataContext is EngineObjectPropertyViewModel model && ReferenceEquals(model.Model, holder)
            );
        Grid header = objectView.FindControl<Grid>("headerPanel")!;
        header.BringIntoView();
        HeadlessTestHelpers.Render(3);
        await RevealHostTests.UntilSettled(host.PropertyView);
        HeadlessTestHelpers.Click(header);
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(selection.IsSelectingLinkTarget.Value, Is.False, "A press beside the rows ends it.");
            Assert.That(prompt.IsOpen, Is.False);
            Assert.That(host.Editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
        });
    }

    [AvaloniaTest]
    public async Task Captures_show_picking_prompts_connecting_rows_popup_and_empty_list_in_light_and_dark()
    {
        foreach (
            (ThemeVariant theme, string name) in new[] { (ThemeVariant.Light, "light"), (ThemeVariant.Dark, "dark") }
        )
        {
            using (
                PickingHost host = await PickingHost.OpenAsync(
                    () => new RectShape { Fill = { Value = new SolidColorBrush(Colors.White) } },
                    () => new RectShape { Fill = { Value = new SolidColorBrush(Colors.Blue) } },
                    theme
                )
            )
            {
                var sourceShape = (RectShape)host.SourceObject;
                var otherShape = (RectShape)host.OtherObject!;
                var otherBrush = (SolidColorBrush)otherShape.Fill.Value!;
                SceneInput colorInput = await CreateInputAsync(host, [otherBrush.Color], "Title Color");

                await ClickAddInputAsync(host);
                await RevealHostTests.UntilSettled(host.SettingsView);
                HeadlessTestHelpers.Render(3);
                HeadlessCapture.SaveIfRequested(
                    host.SettingsWindow,
                    nameof(SceneInputPickingTests),
                    $"{name}-list-with-prompt"
                );

                await ClickRowAsync(host, sourceShape.Opacity);
                BrushEditor fillEditor = host
                    .PropertyView.GetVisualDescendants()
                    .OfType<BrushEditor>()
                    .Single(editor =>
                        editor.DataContext is PropertyEditorViewModel model
                        && model.EngineProperties.Any(property => ReferenceEquals(property, sourceShape.Fill))
                    );
                ToggleButton expand = fillEditor.FindControl<ToggleButton>("expandToggle")!;
                expand.BringIntoView();
                HeadlessTestHelpers.Render(3);
                await RevealHostTests.UntilSettled(host.PropertyView);
                HeadlessTestHelpers.Click(expand);
                await RevealHostTests.UntilSettled(host.PropertyView);
                FrameClock.SkipMotion(host.PropertyWindow);
                HeadlessTestHelpers.Render(3);
                HeadlessCapture.SaveIfRequested(
                    host.PropertyWindow,
                    nameof(SceneInputPickingTests),
                    $"{name}-property-picking-new"
                );

                RevealHost prompt = GetPrompt(host.PropertyView);
                HeadlessTestHelpers.Click(DoneButton(prompt));
                await HeadlessTestHelpers.WaitUntilAsync(
                    () => !Selection(host.Editor).IsSelectingLinkTarget.Value,
                    message: "Done did not end picking."
                );
                await SettleBothAsync(host);

                Popup popup = await OpenConnectionsPopupAsync(host, colorInput);
                HeadlessTestHelpers.Render(3);
                HeadlessCapture.SaveIfRequested(
                    popup.Child!,
                    nameof(SceneInputPickingTests),
                    $"{name}-connections-popup"
                );
                await ClickConnectPropertiesAsync(host, popup);
                FinishFade(host.PropertyWindow);
                HeadlessTestHelpers.Render(3);
                HeadlessCapture.SaveIfRequested(
                    host.PropertyWindow,
                    nameof(SceneInputPickingTests),
                    $"{name}-property-connecting"
                );

                PressEscape(host.PropertyWindow);
                await SettleBothAsync(host);

                while (host.Scene.Inputs.Count > 0)
                    host.Scene.Inputs.Remove(host.Scene.Inputs[^1]);
                await RevealHostTests.UntilSettled(host.SettingsView);
                HeadlessTestHelpers.Render(3);
                HeadlessCapture.SaveIfRequested(
                    host.SettingsWindow,
                    nameof(SceneInputPickingTests),
                    $"{name}-empty-list"
                );
            }
        }
    }

    private static async Task ClickAddInputAsync(PickingHost host)
    {
        Button button = host.SettingsView.FindControl<Button>("AddInputButton")!;
        button.BringIntoView();
        HeadlessTestHelpers.Render(2);
        await RevealHostTests.UntilSettled(host.SettingsView);
        HeadlessTestHelpers.Click(button);
        await SettleBothAsync(host);
    }

    private static async Task ClickAddInputDockedAsync(Window window)
    {
        SceneSettingsTabView settingsView = Visible<SceneSettingsTabView>(window);
        Button button = settingsView.FindControl<Button>("AddInputButton")!;
        button.BringIntoView();
        HeadlessTestHelpers.Render(3);
        await RevealHostTests.UntilSettled(settingsView);
        HeadlessTestHelpers.Click(button);
        HeadlessTestHelpers.Render(5);
        await HeadlessTestHelpers.WaitUntilAsync(
            () =>
            {
                HeadlessTestHelpers.Render();
                return Selection(((EditViewModel)((EditView)window.Content!).DataContext!)).IsSelectingLinkTarget.Value;
            },
            message: "The + button did not start picking."
        );
    }

    private static async Task ClickRowAsync(PickingHost host, IProperty property)
    {
        PropertyEditor row = await ScrollToRowAsync(host.PropertyView, property);
        await RevealHostTests.UntilSettled(host.PropertyView);
        HeadlessTestHelpers.Click(row);
        HeadlessTestHelpers.Settle();
        await SettleBothAsync(host);
    }

    private static async Task SettleBothAsync(PickingHost host)
    {
        await RevealHostTests.UntilSettled(host.PropertyView);
        await RevealHostTests.UntilSettled(host.SettingsView);
        HeadlessTestHelpers.Render(2);
    }

    private static async Task StartLinkAsync(PickingHost host, IProperty property)
    {
        PropertyEditor row = await ScrollToRowAsync(host.PropertyView, property);
        PropertyEditorMenu menu = MenuOf(row);
        Button menuButton = MenuButtonOf(menu);
        await RevealHostTests.UntilSettled(host.PropertyView);
        HeadlessTestHelpers.Click(menuButton);
        HeadlessTestHelpers.Render(2);
        var flyout = (FAMenuFlyout)menuButton.ContextFlyout!;
        FAMenuFlyoutItem item = flyout
            .Items.OfType<FAMenuFlyoutItem>()
            .Single(candidate => candidate.Name == "linkToAnotherPropertyItem");
        Assert.Multiple(() =>
        {
            Assert.That(flyout.IsOpen, Is.True);
            Assert.That(item.IsVisible, Is.True);
        });
        HeadlessTestHelpers.Click(item);
        if (flyout.IsOpen)
            flyout.Hide();
        await SettleBothAsync(host);
    }

    private static Task<Popup> OpenConnectionsPopupAsync(PickingHost host, SceneInput input) =>
        OpenConnectionsPopupAsync(host.SettingsWindow, host.SettingsView, input);

    private static async Task<Popup> OpenConnectionsPopupAsync(
        Window window,
        SceneSettingsTabView view,
        SceneInput input
    )
    {
        SceneInputItemView row = await SceneInputRowOfAsync(view, input);
        await RevealHostTests.UntilSettled(view);
        PropertyEditorMenu menu = MenuOf(row);
        Button menuButton = MenuButtonOf(menu);
        HeadlessTestHelpers.Click(menuButton);
        HeadlessTestHelpers.Render(2);
        var flyout = (FAMenuFlyout)menuButton.ContextFlyout!;
        FAMenuFlyoutItem connected = flyout
            .Items.OfType<FAMenuFlyoutItem>()
            .Single(item => item.Name == "showConnectedPropertiesItem");
        Assert.Multiple(() =>
        {
            Assert.That(flyout.IsOpen, Is.True);
            Assert.That(connected.IsVisible, Is.True);
        });
        HeadlessTestHelpers.Click(connected);
        if (flyout.IsOpen)
            flyout.Hide();
        Popup? popup = null;
        await HeadlessTestHelpers.WaitUntilAsync(
            () =>
            {
                HeadlessTestHelpers.Render();
                popup = window.OpenedPopups.FirstOrDefault(open =>
                    open.IsOpen && open.Child?.GetVisualDescendants().OfType<SceneInputConnectionsView>().Any() == true
                );
                return popup is not null;
            },
            message: "The connections popup did not open."
        );
        HeadlessTestHelpers.Render(3);
        return popup!;
    }

    private static async Task ClickConnectPropertiesAsync(PickingHost host, Popup popup)
    {
        await ClickConnectPropertiesAsync(host.Editor, popup);
        await SettleBothAsync(host);
    }

    private static async Task ClickConnectPropertiesAsync(EditViewModel editor, Popup popup)
    {
        SceneInputConnectionsView view = popup
            .Child!.GetVisualDescendants()
            .OfType<SceneInputConnectionsView>()
            .Single();
        Button connect = view.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "connectButton");
        Assert.That(connect.IsEffectivelyVisible, Is.True);
        HeadlessTestHelpers.Click(connect);
        await HeadlessTestHelpers.WaitUntilAsync(
            () => !popup.IsOpen && Selection(editor).IsSelectingLinkTarget.Value,
            message: "Connect Properties did not close the popup and start picking."
        );
    }

    private static async Task<SceneInputItemView> SceneInputRowOfAsync(
        SceneSettingsTabView settingsView,
        SceneInput input
    )
    {
        SceneInputItemView? row = null;
        await HeadlessTestHelpers.WaitUntilAsync(
            () =>
            {
                HeadlessTestHelpers.Render();
                row = settingsView
                    .GetVisualDescendants()
                    .OfType<SceneInputItemView>()
                    .FirstOrDefault(view =>
                        view.DataContext is SceneInputItemViewModel item
                        && ReferenceEquals(item.Input, input)
                        && view.IsEffectivelyVisible
                        && view.Bounds.Width > 0
                    );
                return row is not null;
            },
            message: $"The row of {input.Name.Value} did not appear."
        );
        row!.BringIntoView();
        HeadlessTestHelpers.Render(3);
        return row;
    }

    private static async Task<SceneInput> CreateInputAsync(
        PickingHost host,
        IReadOnlyList<IProperty> properties,
        string? name = null
    )
    {
        SceneInput input = SceneInputOperations.Create(host.Scene, properties, MediaTime.Zero);
        if (name is not null)
            input.Name.Value = name;
        SceneInputOperations.Link(input, properties);
        host.Editor.HistoryManager.Commit("test setup");
        HeadlessTestHelpers.Settle();
        await RevealHostTests.UntilSettled(host.PropertyView);
        await RevealHostTests.UntilSettled(host.SettingsView);
        HeadlessTestHelpers.Render(3);
        return input;
    }

    private static RevealHost GetPrompt(Control view) => view.FindControl<RevealHost>("linkSelectionPrompt")!;

    private static string? PromptText(RevealHost prompt) =>
        prompt.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Name == "promptText").Text;

    private static Button DoneButton(RevealHost prompt) =>
        prompt.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "doneButton");

    private static PropertyEditorViewModel ModelOf(PropertyLinkRow row) =>
        (PropertyEditorViewModel)row.Editor.DataContext!;

    private static void FinishFade(Window window)
    {
        FrameClock.SkipMotion(window);
        HeadlessTestHelpers.Render(2);
    }

    private static T Visible<T>(Visual scope)
        where T : Control =>
        scope
            .GetVisualDescendants()
            .OfType<T>()
            .Single(control => control.IsEffectivelyVisible && control.Bounds.Width > 0);

    private static IToolContext? FrontTool(BeutlToolDockable tool) =>
        ((tool.Owner as IDock)?.ActiveDockable as BeutlToolDockable)?.ToolContext;

    [SuppressResourceClassGeneration]
    public sealed class PickingHolder : EngineObject
    {
        public PickingHolder()
        {
            ScanProperties<PickingHolder>();
        }

        public IExpressionProperty<float> Number { get; } = Property.CreateAnimatable(10f);

        public IExpressionProperty<float> Other { get; } = Property.CreateAnimatable(20f);

        public IExpressionProperty<Color> Color { get; } = Property.CreateAnimatable(Colors.White);
    }

    private sealed class PickingHost : IDisposable
    {
        private readonly IDisposable _followSelection;

        private PickingHost(
            Project project,
            Scene scene,
            EditViewModel editor,
            Element sourceElement,
            Element? otherElement,
            Window propertyWindow,
            ElementPropertyTabViewModel propertyTab,
            ElementPropertyTabView propertyView,
            Window settingsWindow,
            SceneSettingsTabViewModel settingsTab,
            SceneSettingsTabView settingsView,
            IDisposable followSelection
        )
        {
            Project = project;
            Scene = scene;
            Editor = editor;
            SourceElement = sourceElement;
            OtherElement = otherElement;
            PropertyWindow = propertyWindow;
            PropertyTab = propertyTab;
            PropertyView = propertyView;
            SettingsWindow = settingsWindow;
            SettingsTab = settingsTab;
            SettingsView = settingsView;
            _followSelection = followSelection;
        }

        public Project Project { get; }
        public Scene Scene { get; }
        public EditViewModel Editor { get; }
        public Element SourceElement { get; }
        public Element? OtherElement { get; }
        public EngineObject SourceObject => SourceElement.Objects[0];
        public EngineObject? OtherObject => OtherElement?.Objects[0];
        public Window PropertyWindow { get; }
        public ElementPropertyTabViewModel PropertyTab { get; }
        public ElementPropertyTabView PropertyView { get; }
        public Window SettingsWindow { get; }
        public SceneSettingsTabViewModel SettingsTab { get; }
        public SceneSettingsTabView SettingsView { get; }

        public static async Task<PickingHost> OpenAsync(
            Func<EngineObject>? createSource = null,
            Func<EngineObject>? createOther = null,
            ThemeVariant? theme = null
        )
        {
            (Project project, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
                $"scene-input-picking-{Guid.NewGuid():N}",
                duration: MediaTime.FromSeconds(6)
            );
            Element sourceElement = (
                await TestShell.AddElementAsync(
                    editor,
                    createSource ?? (() => new PickingHolder()),
                    MediaTime.Zero,
                    MediaTime.FromSeconds(5),
                    layer: 0
                )
            ).Elements.Single();
            sourceElement.Name.Value = "Source";
            Element? otherElement = null;
            if (createOther is not null)
            {
                otherElement = (
                    await TestShell.AddElementAsync(
                        editor,
                        createOther,
                        MediaTime.Zero,
                        MediaTime.FromSeconds(5),
                        layer: 1
                    )
                ).Elements.Single();
                otherElement.Name.Value = "Other";
            }

            editor.HistoryManager.Commit("test setup");
            HeadlessTestHelpers.Settle();
            IEditorSelection selection = editor.GetRequiredService<IEditorSelection>();
            selection.Select(sourceElement);
            HeadlessTestHelpers.Settle();

            var propertyTab = new ElementPropertyTabViewModel(editor) { ShowsAllProperties = { Value = true } };
            propertyTab.Element.Value = sourceElement;
            var propertyView = new ElementPropertyTabView { DataContext = propertyTab };
            var settingsTab = new SceneSettingsTabViewModel(editor);
            var settingsView = new SceneSettingsTabView { DataContext = settingsTab };
            var propertyWindow = new Window
            {
                Content = propertyView,
                Width = 720,
                Height = 860,
                RequestedThemeVariant = theme ?? ThemeVariant.Light,
            };
            var settingsWindow = new Window
            {
                Content = settingsView,
                Width = 560,
                Height = 1000,
                RequestedThemeVariant = theme ?? ThemeVariant.Light,
            };
            try
            {
                propertyWindow.Show();
                settingsWindow.Show();
                if (HeadlessCapture.IsRequested)
                {
                    propertyWindow.SetRenderScaling(1.5);
                    settingsWindow.SetRenderScaling(1.5);
                }

                HeadlessTestHelpers.Render(3);
                IDisposable follow = selection.SelectedObject.Subscribe(selected =>
                {
                    if (selected is Element element)
                        propertyTab.Element.Value = element;
                });
                return new(
                    project,
                    scene,
                    editor,
                    sourceElement,
                    otherElement,
                    propertyWindow,
                    propertyTab,
                    propertyView,
                    settingsWindow,
                    settingsTab,
                    settingsView,
                    follow
                );
            }
            catch
            {
                propertyWindow.Close();
                settingsWindow.Close();
                propertyTab.Dispose();
                settingsTab.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            foreach (Popup popup in SettingsWindow.OpenedPopups.ToArray())
                popup.Close();
            foreach (Popup popup in PropertyWindow.OpenedPopups.ToArray())
                popup.Close();
            PropertyWindow.Close();
            SettingsWindow.Close();
            _followSelection.Dispose();
            PropertyTab.Dispose();
            SettingsTab.Dispose();
        }
    }
}
