using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using FluentIcons.Avalonia.Fluent;
using FluentIcons.Common;
using Microsoft.Extensions.DependencyInjection;
using static Beutl.HeadlessUITests.PropertyLinkTestSupport;
using AColor = Avalonia.Media.Color;
using FluentIcon = FluentIcons.Avalonia.Fluent.FluentIcon;

namespace Beutl.HeadlessUITests;

// Editing the property a linked row follows, in the row itself.
[TestFixture]
[NonParallelizable]
public sealed class LinkedPropertyRowTests
{
    private static readonly byte[] s_png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="
    );

    [AvaloniaTest]
    public async Task Typing_in_a_linked_number_row_edits_the_target_in_one_undo_step()
    {
        using RowHost host = await RowHost.OpenAsync();
        var (window, editor, _, a, b, _, _, view) = host;
        await LinkAsync(view, a.Number, b.Number);
        await LinkAsync(view, a.OtherNumber, b.Number);
        int before = editor.HistoryManager.UndoCount;

        Control displayed = await ScrollToEditorAsync(view, a.Number);
        var linked = (PropertyEditorViewModel)displayed.DataContext!;
        Assert.Multiple(() =>
        {
            Assert.That(linked.LinkedFrom, Is.Not.Null);
            Assert.That(linked.LinkedFrom!.PropertyAdapter.GetEngineProperty(), Is.SameAs(a.Number));
            Assert.That(linked.PropertyAdapter.GetEngineProperty(), Is.SameAs(b.Number));
        });

        await TypeNumberAsync(window, (PropertyEditor)displayed, "73");

        Assert.Multiple(() =>
        {
            Assert.That(b.Number.Value, Is.EqualTo(73f));
            Assert.That(a.Number.Value, Is.EqualTo(10f), "The source keeps its stored value.");
            Assert.That(a.Number.Evaluate(new EvaluationContext(MediaTime.Zero)), Is.EqualTo(73f));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
        });
        Control thirdRow = await ScrollToEditorAsync(view, a.OtherNumber);
        var third = (PropertyEditorViewModel)thirdRow.DataContext!;
        Assert.Multiple(() =>
        {
            Assert.That(third.Header, Is.EqualTo("OtherNumber"), "The row keeps its own name.");
            Assert.That(((NumberSliderEditor<float>)thirdRow).Value, Is.EqualTo(73f));
        });

        editor.HistoryManager.Undo();
        HeadlessTestHelpers.Settle();
        Assert.That(b.Number.Value, Is.EqualTo(10f));
    }

    [AvaloniaTest]
    public async Task Typing_in_a_linked_text_row_edits_the_target()
    {
        using RowHost host = await RowHost.OpenAsync();
        var (window, editor, _, a, b, _, _, view) = host;
        await LinkAsync(view, a.Text, b.Text);
        int before = editor.HistoryManager.UndoCount;

        var displayed = (PropertyEditor)await ScrollToEditorAsync(view, a.Text);
        await TypeTextAsync(window, displayed, "linked text");

        Assert.Multiple(() =>
        {
            Assert.That(b.Text.Value, Is.EqualTo("linked text"));
            Assert.That(a.Text.Value, Is.EqualTo("text"));
            Assert.That(a.Text.Expression?.ExpressionString, Is.EqualTo(PropertyPaths.GetPropertyCode(b, b.Text)));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
        });

        editor.HistoryManager.Undo();
        HeadlessTestHelpers.Settle();
        Assert.That(b.Text.Value, Is.EqualTo("text"));
    }

    [AvaloniaTest]
    public async Task Picking_a_color_in_a_linked_color_row_edits_the_target()
    {
        using RowHost host = await RowHost.OpenAsync();
        var (_, editor, _, a, b, _, _, view) = host;
        await LinkAsync(view, a.Color, b.Color);
        int before = editor.HistoryManager.UndoCount;

        Control displayed = await ScrollToEditorAsync(view, a.Color);
        ColorEditor colorEditor = displayed.GetVisualDescendants().OfType<ColorEditor>().Single();
        AColor old = colorEditor.Value;
        AColor next = AColor.FromArgb(255, 12, 34, 56);
        colorEditor.Value = next;
        colorEditor.RaiseEvent(
            new PropertyEditorValueChangedEventArgs<AColor>(next, old, PropertyEditor.ValueChangedEvent)
        );
        colorEditor.RaiseEvent(
            new PropertyEditorValueChangedEventArgs<AColor>(next, old, PropertyEditor.ValueConfirmedEvent)
        );
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(b.Color.Value.ToAvaColor(), Is.EqualTo(next));
            Assert.That(a.Color.Value, Is.EqualTo(Beutl.Media.Colors.White));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
        });

        editor.HistoryManager.Undo();
        HeadlessTestHelpers.Settle();
        Assert.That(b.Color.Value.ToAvaColor(), Is.EqualTo(Avalonia.Media.Colors.White));
    }

    [AvaloniaTest]
    public async Task Picking_a_file_in_a_linked_image_row_edits_the_target()
    {
        using RowHost host = await RowHost.OpenAsync();
        var (_, editor, _, a, b, _, _, view) = host;
        await LinkAsync(view, a.Image, b.Image);
        int before = editor.HistoryManager.UndoCount;

        Control displayed = await ScrollToEditorAsync(view, a.Image);
        var linked = (PropertyEditorViewModel)displayed.DataContext!;
        Assert.That(linked.LinkedFrom, Is.Not.Null);
        StorageFileEditor fileEditor = displayed.GetVisualDescendants().OfType<StorageFileEditor>().Single();
        FileInfo? old = fileEditor.Value;
        fileEditor.Value = new FileInfo(host.ImagePath);
        fileEditor.RaiseEvent(
            new PropertyEditorValueChangedEventArgs<FileInfo?>(
                fileEditor.Value,
                old,
                PropertyEditor.ValueConfirmedEvent
            )
        );
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(b.Image.Value?.Uri.LocalPath, Is.EqualTo(host.ImagePath));
            Assert.That(a.Image.Value, Is.Null);
            Assert.That(a.Image.Expression?.ExpressionString, Is.EqualTo(PropertyPaths.GetPropertyCode(b, b.Image)));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
        });

        editor.HistoryManager.Undo();
        HeadlessTestHelpers.Settle();
        Assert.That(b.Image.Value, Is.Null);
    }

    [AvaloniaTest]
    public async Task A_linked_row_with_target_keyframes_edits_the_keyframe_and_its_button_adds_and_removes_one()
    {
        using RowHost host = await RowHost.OpenAsync();
        var (window, editor, _, a, b, _, _, view) = host;
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(
            new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.Zero },
                Value = { Value = 10 },
                Easing = { Value = new LinearEasing() },
            }
        );
        animation.KeyFrames.Add(
            new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.FromSeconds(1) },
                Value = { Value = 30 },
                Easing = { Value = new LinearEasing() },
            }
        );
        b.Number.SetKeyFrameAnimation(animation);
        editor.HistoryManager.Commit("test setup");
        HeadlessTestHelpers.Settle();
        await LinkAsync(view, a.Number, b.Number);
        IEditorClock clock = editor.GetRequiredService<IEditorClock>();
        clock.Seek(MediaTime.Zero);
        HeadlessTestHelpers.Settle();

        Control displayed = await ScrollToEditorAsync(view, a.Number);
        var linked = (PropertyEditorViewModel)displayed.DataContext!;
        Assert.That(linked.EditingKeyFrame.Value, Is.InstanceOf<KeyFrame<float>>());
        int before = editor.HistoryManager.UndoCount;
        await TypeNumberAsync(window, (PropertyEditor)displayed, "55");
        Assert.Multiple(() =>
        {
            Assert.That(((KeyFrame<float>)animation.KeyFrames[0]).Value.Value, Is.EqualTo(55f));
            Assert.That(b.Number.Value, Is.EqualTo(10f), "The stored value stays below the keyframes.");
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
        });
        editor.HistoryManager.Undo();
        HeadlessTestHelpers.Settle();
        Assert.That(((KeyFrame<float>)animation.KeyFrames[0]).Value.Value, Is.EqualTo(10f));

        clock.Seek(MediaTime.FromSeconds(0.5));
        HeadlessTestHelpers.Settle();
        PropertyEditorMenu menu = MenuOf(displayed);
        Button button = ButtonOf(menu);
        FluentIcon symbol = menu.GetVisualDescendants()
            .OfType<FluentIcon>()
            .Single(candidate => candidate.Name == "symbolIcon");
        FluentIcon badge = menu.GetVisualDescendants()
            .OfType<FluentIcon>()
            .Single(candidate => candidate.Name == "expressionBadge");
        Assert.Multiple(() =>
        {
            Assert.That(symbol.Icon, Is.EqualTo(Icon.Diamond), "The keyframes keep the diamond.");
            Assert.That(badge.IsVisible, Is.True);
            Assert.That(badge.Icon, Is.EqualTo(Icon.Link));
        });
        HeadlessTestHelpers.Click(button);
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(animation.KeyFrames, Has.Count.EqualTo(3));
            Assert.That(
                animation.KeyFrames.OfType<KeyFrame<float>>().Select(frame => frame.KeyTime.Value),
                Does.Contain(MediaTime.FromSeconds(0.5))
            );
            Assert.That(ExpressionEditors(window), Is.Empty);
        });
        HeadlessTestHelpers.Click(button);
        HeadlessTestHelpers.Settle();
        Assert.That(animation.KeyFrames, Has.Count.EqualTo(2));
        Assert.That(
            animation.KeyFrames.OfType<KeyFrame<float>>().Select(frame => frame.KeyTime.Value),
            Does.Not.Contain(MediaTime.FromSeconds(0.5))
        );
    }

    [AvaloniaTest]
    public async Task A_locked_target_makes_the_row_read_only_and_the_link_still_removes()
    {
        using CrossElementHost host = await CrossElementHost.OpenAsync();
        var (_, editor, _, source, targetElement, _, _, view) = host;
        await LinkAcrossAsync(host);
        Control displayed = await ScrollToEditorAsync(view, source.Opacity);
        var linked = (PropertyEditorViewModel)displayed.DataContext!;
        Assert.That(linked.LinkedFrom, Is.Not.Null);

        targetElement.IsLocked.Value = true;
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(((PropertyEditor)displayed).IsReadOnly, Is.True);
            Assert.That(linked.CanEdit.Value, Is.False);
            Assert.That(linked.LinkedFrom!.IsElementEditable, Is.True);
        });

        PropertyEditorMenu menu = MenuOf(displayed);
        Button button = ButtonOf(menu);
        HeadlessTestHelpers.Click(button);
        HeadlessTestHelpers.Render(2);
        var flyout = (FAMenuFlyout)button.ContextFlyout!;
        FAMenuFlyoutItem remove = flyout
            .Items.OfType<FAMenuFlyoutItem>()
            .Single(item => item.Name == "removeExpressionItem");
        Assert.Multiple(() =>
        {
            Assert.That(flyout.IsOpen, Is.True);
            Assert.That(remove.IsVisible, Is.True);
            Assert.That(remove.IsEnabled, Is.True, "The link to a locked element can still be removed.");
        });
        remove.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        flyout.Hide();
        HeadlessTestHelpers.Settle();

        Control own = await ScrollToEditorAsync(view, source.Opacity);
        Assert.Multiple(() =>
        {
            Assert.That(source.Opacity.Expression, Is.Null);
            Assert.That(((PropertyEditorViewModel)own.DataContext!).LinkedFrom, Is.Null);
            Assert.That(linked.IsDisposed, Is.True);
        });
    }

    [AvaloniaTest]
    public async Task A_locked_source_makes_the_row_read_only_and_its_expression_items_disabled()
    {
        using CrossElementHost host = await CrossElementHost.OpenAsync();
        var (_, _, sourceElement, source, _, _, _, view) = host;
        await LinkAcrossAsync(host);
        Control displayed = await ScrollToEditorAsync(view, source.Opacity);
        var linked = (PropertyEditorViewModel)displayed.DataContext!;

        sourceElement.IsLocked.Value = true;
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(((PropertyEditor)displayed).IsReadOnly, Is.True);
            Assert.That(linked.CanEdit.Value, Is.False);
            Assert.That(linked.LinkedFrom!.IsElementEditable, Is.False);
        });

        PropertyEditorMenu menu = MenuOf(displayed);
        Button button = ButtonOf(menu);
        HeadlessTestHelpers.Click(button);
        HeadlessTestHelpers.Render(2);
        var flyout = (FAMenuFlyout)button.ContextFlyout!;
        FAMenuFlyoutItem edit = flyout
            .Items.OfType<FAMenuFlyoutItem>()
            .Single(item => item.Name == "editExpressionItem");
        FAMenuFlyoutItem remove = flyout
            .Items.OfType<FAMenuFlyoutItem>()
            .Single(item => item.Name == "removeExpressionItem");
        FAMenuFlyoutItem link = flyout
            .Items.OfType<FAMenuFlyoutItem>()
            .Single(item => item.Name == "linkToAnotherPropertyItem");
        Assert.Multiple(() =>
        {
            Assert.That(edit.IsEnabled, Is.False);
            Assert.That(remove.IsEnabled, Is.False);
            Assert.That(link.IsEnabled, Is.False);
            Assert.That(source.Opacity.Expression, Is.Not.Null);
        });
        flyout.Hide();
    }

    [AvaloniaTest]
    public async Task A_locked_source_takes_no_edit_of_the_targets_separated_components()
    {
        using CrossElementHost host = await CrossElementHost.OpenAsync();
        var (_, editor, sourceElement, source, _, target, _, view) = host;
        ComponentAnimations.Separate(target.TransformOrigin);
        source.TransformOrigin.Expression = new ReferenceExpression<Beutl.Graphics.RelativePoint>(
            target.Id.Value,
            nameof(target.TransformOrigin)
        );
        editor.HistoryManager.Commit("test setup");
        HeadlessTestHelpers.Settle();
        await ScrollToEditorAsync(view, source.TransformOrigin);
        bool[] ComponentsTakeEdits() =>
            [
                .. RowWrapperOf(view, source.TransformOrigin)
                    .GetVisualDescendants()
                    .OfType<PropertyEditor>()
                    .Where(row => row.IsEffectivelyVisible)
                    .Select(row => row.IsEffectivelyEnabled),
            ];
        Assert.That(ComponentsTakeEdits(), Has.Length.GreaterThan(1).And.All.True);

        sourceElement.IsLocked.Value = true;
        HeadlessTestHelpers.Settle();
        Assert.That(ComponentsTakeEdits(), Has.Length.GreaterThan(1).And.All.False);
    }

    [AvaloniaTest]
    public async Task Removing_the_target_element_shows_the_own_editor_read_only_and_undo_brings_the_linked_editor_back()
    {
        using CrossElementHost host = await CrossElementHost.OpenAsync();
        var (_, editor, _, source, targetElement, target, _, view) = host;
        await LinkAcrossAsync(host);
        Control displayed = await ScrollToEditorAsync(view, source.Opacity);
        var linked = (PropertyEditorViewModel)displayed.DataContext!;
        Assert.That(linked.LinkedFrom, Is.Not.Null);
        int before = editor.HistoryManager.UndoCount;

        editor.Scene.Children.Remove(targetElement);
        editor.HistoryManager.Commit("remove target");
        HeadlessTestHelpers.Settle();

        Control own = await ScrollToEditorAsync(view, source.Opacity);
        var ownModel = (PropertyEditorViewModel)own.DataContext!;
        Assert.Multiple(() =>
        {
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
            Assert.That(ownModel.LinkedFrom, Is.Null);
            Assert.That(ownModel.PropertyAdapter.GetEngineProperty(), Is.SameAs(source.Opacity));
            Assert.That(ownModel.CanEdit.Value, Is.False);
            Assert.That(((PropertyEditor)own).IsReadOnly, Is.True);
            Assert.That(linked.IsDisposed, Is.True);
            Assert.That(ToolTip.GetTip(MenuOf(own)) as string, Does.Contain(MessageStrings.LinkedPropertyNotInScene));
        });
        ((PropertyEditorViewModel<float>)ownModel).SetValue(source.Opacity.Value, 99f);
        Assert.That(
            source.Opacity.Value,
            Is.EqualTo(100f),
            "The row's own editor takes no edit while its link ends nowhere."
        );

        editor.HistoryManager.Undo();
        HeadlessTestHelpers.Settle();
        Control again = await ScrollToEditorAsync(view, source.Opacity);
        var againModel = (PropertyEditorViewModel)again.DataContext!;
        Assert.Multiple(() =>
        {
            Assert.That(editor.Scene.Children, Does.Contain(targetElement));
            Assert.That(againModel.LinkedFrom, Is.Not.Null);
            Assert.That(againModel.PropertyAdapter.GetEngineProperty(), Is.SameAs(target.Opacity));
            Assert.That(againModel.IsDisposed, Is.False);
        });
    }

    [AvaloniaTest]
    public async Task A_chain_edits_the_end_of_the_links()
    {
        using RowHost host = await RowHost.OpenAsync();
        var (window, editor, _, a, b, c, _, view) = host;
        await LinkAsync(view, b.Number, c.Number);
        await LinkAsync(view, a.Number, b.Number);

        Control displayed = await ScrollToEditorAsync(view, a.Number);
        var linked = (PropertyEditorViewModel)displayed.DataContext!;
        Assert.Multiple(() =>
        {
            Assert.That(linked.LinkedFrom?.PropertyAdapter.GetEngineProperty(), Is.SameAs(a.Number));
            Assert.That(linked.PropertyAdapter.GetEngineProperty(), Is.SameAs(c.Number));
            Assert.That(a.Number.Expression?.ExpressionString, Is.EqualTo(PropertyPaths.GetPropertyCode(b, b.Number)));
            Assert.That(b.Number.Expression?.ExpressionString, Is.EqualTo(PropertyPaths.GetPropertyCode(c, c.Number)));
        });

        int before = editor.HistoryManager.UndoCount;
        await TypeNumberAsync(window, (PropertyEditor)displayed, "77");
        Assert.Multiple(() =>
        {
            Assert.That(c.Number.Value, Is.EqualTo(77f));
            Assert.That(b.Number.Value, Is.EqualTo(10f));
            Assert.That(a.Number.Value, Is.EqualTo(10f));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
        });

        editor.HistoryManager.Undo();
        HeadlessTestHelpers.Settle();
        Assert.That(c.Number.Value, Is.EqualTo(10f));
    }

    [AvaloniaTest]
    public async Task An_expression_more_than_a_link_keeps_the_own_editor_and_edits_below_it()
    {
        using RowHost host = await RowHost.OpenAsync();
        var (window, editor, _, a, b, _, _, view) = host;
        a.Number.Expression = new StringExpression<float>($"GetProperty<float>(\"{{{b.Id.Value}}}.Number\") * 2");
        HeadlessTestHelpers.Settle();

        Control displayed = await ScrollToEditorAsync(view, a.Number);
        var model = (PropertyEditorViewModel)displayed.DataContext!;
        Assert.Multiple(() =>
        {
            Assert.That(model.LinkedFrom, Is.Null);
            Assert.That(model.PropertyAdapter.GetEngineProperty(), Is.SameAs(a.Number));
            Assert.That(model.CanEdit.Value, Is.True);
        });
        int before = editor.HistoryManager.UndoCount;
        await TypeNumberAsync(window, (PropertyEditor)displayed, "60");
        Assert.Multiple(() =>
        {
            Assert.That(a.Number.Value, Is.EqualTo(60f));
            Assert.That(b.Number.Value, Is.EqualTo(10f));
            Assert.That(a.Number.Evaluate(new EvaluationContext(MediaTime.Zero)), Is.EqualTo(20f));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
        });
    }

    [AvaloniaTest]
    public async Task The_menu_shows_a_link_icon_names_the_followed_property_and_opens_the_menu_and_expressions_return_the_own_editor()
    {
        using RowHost host = await RowHost.OpenAsync();
        var (window, _, element, a, b, _, _, view) = host;
        b.Number.Expression = new StringExpression<float>("42");
        HeadlessTestHelpers.Settle();
        await LinkAsync(view, a.Number, b.Number);
        Control displayed = await ScrollToEditorAsync(view, a.Number);
        var linked = (PropertyEditorViewModel)displayed.DataContext!;
        Assert.That(linked.LinkedFrom, Is.Not.Null);

        PropertyEditorMenu menu = MenuOf(displayed);
        FluentIcon icon = menu.GetVisualDescendants()
            .OfType<FluentIcon>()
            .Single(candidate => candidate.Name == "symbolIcon");
        FluentIcon badge = menu.GetVisualDescendants()
            .OfType<FluentIcon>()
            .Single(candidate => candidate.Name == "expressionBadge");
        string label = ToolTabHeaderHelper.ElementLabel(element.Name.Value, element);
        if (string.IsNullOrWhiteSpace(label))
            label = Strings.Element;
        string expectedTip = string.Format(
            CultureInfo.CurrentCulture,
            MessageStrings.LinkedToProperty,
            "Number",
            label
        );
        Assert.Multiple(() =>
        {
            Assert.That(icon.Classes.Contains("linked"), Is.True);
            Assert.That(icon.Icon, Is.EqualTo(Icon.Link));
            Assert.That(badge.IsVisible, Is.False);
            Assert.That(ToolTip.GetTip(menu) as string, Does.Contain(expectedTip));
        });

        element.Name.Value = "Renamed element";
        HeadlessTestHelpers.Settle();
        Assert.That(
            ToolTip.GetTip(menu) as string,
            Does.Contain(
                string.Format(CultureInfo.CurrentCulture, MessageStrings.LinkedToProperty, "Number", "Renamed element")
            )
        );

        Button button = ButtonOf(menu);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        HeadlessTestHelpers.Render(2);
        var flyout = (FAMenuFlyout)button.ContextFlyout!;
        Assert.Multiple(() =>
        {
            Assert.That(
                window.OpenedPopups.Any(popup => popup.Child is FAMenuFlyoutPresenter),
                Is.True,
                "A linked row without keyframes opens its menu."
            );
            Assert.That(ExpressionEditors(window), Is.Empty, "The link expression editor does not open.");
        });

        FAMenuFlyoutItem remove = flyout
            .Items.OfType<FAMenuFlyoutItem>()
            .Single(item => item.Name == "removeExpressionItem");
        Assert.That(remove.IsVisible, Is.True);
        remove.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        flyout.Hide();
        HeadlessTestHelpers.Settle();
        Control own = await ScrollToEditorAsync(view, a.Number);
        Assert.Multiple(() =>
        {
            Assert.That(a.Number.Expression, Is.Null);
            Assert.That(((PropertyEditorViewModel)own.DataContext!).LinkedFrom, Is.Null);
            Assert.That(linked.IsDisposed, Is.True);
        });

        await LinkAsync(view, a.Number, b.Number);
        Control displayedAgain = await ScrollToEditorAsync(view, a.Number);
        PropertyEditorMenu menuAgain = MenuOf(displayedAgain);
        Button buttonAgain = ButtonOf(menuAgain);
        buttonAgain.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        HeadlessTestHelpers.Render(2);
        var flyoutAgain = (FAMenuFlyout)buttonAgain.ContextFlyout!;
        FAMenuFlyoutItem edit = flyoutAgain
            .Items.OfType<FAMenuFlyoutItem>()
            .Single(item => item.Name == "editExpressionItem");
        Assert.That(edit.IsVisible, Is.True);
        edit.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        flyoutAgain.Hide();
        HeadlessTestHelpers.Render(2);

        Popup popup = ExpressionEditors(window).Single();
        var presenter = (ExpressionEditorFlyoutPresenter)popup.Child!;
        presenter.GetVisualDescendants().OfType<TextBox>().Single(text => text.Name == "ExpressionTextBox").Text = "21";
        presenter
            .GetVisualDescendants()
            .OfType<Button>()
            .Single(accept => accept.Name == "AcceptButton")
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        HeadlessTestHelpers.Settle();

        Control afterExpression = await ScrollToEditorAsync(view, a.Number);
        Assert.Multiple(() =>
        {
            Assert.That(a.Number.Expression?.ExpressionString, Is.EqualTo("21"));
            Assert.That(((PropertyEditorViewModel)afterExpression.DataContext!).LinkedFrom, Is.Null);
        });
    }

    [AvaloniaTest]
    public async Task The_menu_of_the_own_editor_says_where_the_links_end()
    {
        using RowHost host = await RowHost.OpenAsync();
        var (_, _, element, a, b, _, _, view) = host;
        element.Name.Value = "Title";
        await LinkAsync(view, a.Number, b.Number);

        // A host that makes a menu of its own shows the own editor of a linked property.
        var menu = new PropertyEditorMenu { DataContext = RowWrapperOf(view, a.Number).Editor.DataContext };
        Assert.That(
            ToolTip.GetTip(menu) as string,
            Does.Contain(string.Format(CultureInfo.CurrentCulture, MessageStrings.LinkedToProperty, "Number", "Title"))
        );

        b.Number.Expression = new ReferenceExpression<float>(a.Id.Value, nameof(RowHolder.Number));
        HeadlessTestHelpers.Settle();
        Assert.That(
            ToolTip.GetTip(menu) as string,
            Does.Contain(MessageStrings.LinkedPropertyNotInScene),
            "Links that lead back end nowhere."
        );
    }

    [AvaloniaTest]
    public async Task Linked_rows_and_image_rows_can_be_picked_as_link_targets_and_the_link_names_the_rows_own_property()
    {
        using RowHost host = await RowHost.OpenAsync();
        var (_, editor, _, a, b, c, _, view) = host;
        await LinkAsync(view, a.Number, b.Number);

        await StartLinkAsync(view, c.Number);
        Control linkedRow = await ScrollToEditorAsync(view, a.Number);
        PropertyLinkSelectionOverlay linkedOverlay = OverlayOf(linkedRow);
        Assert.That(
            linkedOverlay.IsCandidate,
            Is.True,
            "An editor of the followed property can be picked as a target."
        );
        HeadlessTestHelpers.Click(linkedRow);
        HeadlessTestHelpers.Settle();
        Assert.That(
            c.Number.Expression?.ExpressionString,
            Is.EqualTo(PropertyPaths.GetPropertyCode(a, a.Number)),
            "The link names the row's own property, not the one it follows."
        );

        await StartLinkAsync(view, a.Image);
        Control imageRow = await ScrollToEditorAsync(view, b.Image);
        PropertyLinkSelectionOverlay imageOverlay = OverlayOf(imageRow);
        Assert.That(imageOverlay.IsCandidate, Is.True, "An image row can be picked as a target.");
        HeadlessTestHelpers.Click(imageRow);
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(editor.GetRequiredService<IEditorSelection>().SelectedElements.Count, Is.EqualTo(1));
            Assert.That(a.Image.Expression?.ExpressionString, Is.EqualTo(PropertyPaths.GetPropertyCode(b, b.Image)));
        });
    }

    [AvaloniaTest]
    public async Task Detaching_and_attaching_the_panel_shows_a_new_linked_editor_and_disposes_the_first()
    {
        using RowHost host = await RowHost.OpenAsync();
        var (window, _, _, a, b, _, _, view) = host;
        await LinkAsync(view, a.Number, b.Number);
        Control displayed = await ScrollToEditorAsync(view, a.Number);
        var first = (PropertyEditorViewModel)displayed.DataContext!;
        Assert.That(first.LinkedFrom, Is.Not.Null);

        window.Content = null;
        HeadlessTestHelpers.Render(3);
        Assert.That(first.IsDisposed, Is.True);

        window.Content = view;
        HeadlessTestHelpers.Render(3);
        HeadlessTestHelpers.Settle();
        Control again = await ScrollToEditorAsync(view, a.Number);
        var second = (PropertyEditorViewModel)again.DataContext!;
        Assert.Multiple(() =>
        {
            Assert.That(second, Is.Not.SameAs(first));
            Assert.That(second.IsDisposed, Is.False);
            Assert.That(second.LinkedFrom, Is.Not.Null);
            Assert.That(second.PropertyAdapter.GetEngineProperty(), Is.SameAs(b.Number));
        });
    }

    [AvaloniaTest]
    public async Task With_several_elements_selected_a_linked_row_keeps_its_own_editor()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("linked-row-multiple");
        var first = new RowHolder();
        var second = new RowHolder();
        await TestShell.AddElementAsync(editor, () => first, MediaTime.Zero, MediaTime.FromSeconds(1), layer: 0);
        await TestShell.AddElementAsync(editor, () => second, MediaTime.Zero, MediaTime.FromSeconds(1), layer: 1);
        Element[] elements = [.. scene.Children.OrderBy(element => element.ZIndex.Value)];
        foreach (RowHolder holder in elements.Select(element => (RowHolder)element.Objects[0]))
        {
            holder.Number.Expression = new StringExpression<float>(
                $"GetProperty<float>(\"{{{Guid.NewGuid()}}}.Number\")"
            );
        }

        editor.HistoryManager.Commit("test setup");
        HeadlessTestHelpers.Settle();
        IEditorSelection selection = editor.GetRequiredService<IEditorSelection>();
        selection.Select(elements[0]);
        selection.SelectedElements.Add(elements[1]);
        using var tab = new ElementPropertyTabViewModel(editor) { ShowsAllProperties = { Value = true } };
        tab.Element.Value = elements[0];
        var view = new ElementPropertyTabView { DataContext = tab };
        var window = new Window
        {
            Content = view,
            Width = 720,
            Height = 860,
            RequestedThemeVariant = ThemeVariant.Light,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            await HeadlessTestHelpers.WaitUntilAsync(
                () => tab.MultipleElements.Value != null,
                message: "The multiple-element view did not open."
            );
            HeadlessTestHelpers.Settle();
            var copy = (RowHolder)tab.DisplayedElement.Value!.Objects[0];
            Control displayed = await ScrollToEditorAsync(view, copy.Number);
            var model = (PropertyEditorViewModel)displayed.DataContext!;
            Assert.Multiple(() =>
            {
                Assert.That(model.EditsSeveralElements, Is.True);
                Assert.That(model.HasLink.Value, Is.False);
                Assert.That(model.IsLinked.Value, Is.False);
                Assert.That(model.LinkedFrom, Is.Null);
                Assert.That(model.PropertyAdapter.GetEngineProperty(), Is.SameAs(copy.Number));
                Assert.That(model.CanEdit.Value, Is.True);
                Assert.That(
                    view.GetVisualDescendants()
                        .OfType<PropertyEditor>()
                        .Where(row => row.DataContext is PropertyEditorViewModel { LinkedFrom: not null }),
                    Is.Empty
                );
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Captures_show_linked_rows_in_light_and_dark()
    {
        foreach (
            (ThemeVariant theme, string name) in new[] { (ThemeVariant.Light, "light"), (ThemeVariant.Dark, "dark") }
        )
        {
            using RowHost host = await RowHost.OpenAsync(theme);
            var (window, editor, element, a, b, _, _, view) = host;
            await LinkAsync(view, a.Number, b.Number);
            await LinkAsync(view, a.Text, b.Text);
            await LinkAsync(view, a.Color, b.Color);
            await LinkAsync(view, a.Image, b.Image);
            await RevealHostTests.UntilSettled(view);
            await ScrollToEditorAsync(view, a.Number);
            Capture(window, $"{name}-linked-rows");

            PropertyEditorMenu menu = MenuOf(await ScrollToEditorAsync(view, a.Number));
            Button button = ButtonOf(menu);
            button.ContextFlyout!.ShowAt(button);
            HeadlessTestHelpers.Render(2);
            Popup menuPopup = window.OpenedPopups.Single(popup => popup.Child is FAMenuFlyoutPresenter);
            HeadlessCapture.SaveIfRequested(menuPopup.Child!, nameof(LinkedPropertyRowTests), $"{name}-linked-menu");
            ((FAMenuFlyout)button.ContextFlyout).Hide();
            HeadlessTestHelpers.Render(2);

            element.IsLocked.Value = true;
            HeadlessTestHelpers.Settle();
            await ScrollToEditorAsync(view, a.Number);
            Capture(window, $"{name}-readonly-linked");
            element.IsLocked.Value = false;
            HeadlessTestHelpers.Settle();
        }

        foreach (
            (ThemeVariant theme, string name) in new[] { (ThemeVariant.Light, "light"), (ThemeVariant.Dark, "dark") }
        )
        {
            using RowHost host = await RowHost.OpenAsync(theme);
            var (window, editor, _, a, b, _, _, view) = host;
            var animation = new KeyFrameAnimation<float>();
            animation.KeyFrames.Add(
                new KeyFrame<float>
                {
                    KeyTime = { Value = MediaTime.Zero },
                    Value = { Value = 10 },
                    Easing = { Value = new LinearEasing() },
                }
            );
            animation.KeyFrames.Add(
                new KeyFrame<float>
                {
                    KeyTime = { Value = MediaTime.FromSeconds(1) },
                    Value = { Value = 30 },
                    Easing = { Value = new LinearEasing() },
                }
            );
            b.Number.SetKeyFrameAnimation(animation);
            editor.HistoryManager.Commit("test setup");
            HeadlessTestHelpers.Settle();
            await LinkAsync(view, a.Number, b.Number);
            await RevealHostTests.UntilSettled(view);
            editor.GetRequiredService<IEditorClock>().Seek(MediaTime.Zero);
            HeadlessTestHelpers.Settle();
            await ScrollToEditorAsync(view, a.Number);
            Capture(window, $"{name}-linked-keyframe");
        }
    }

    private static async Task LinkAcrossAsync(CrossElementHost host)
    {
        await StartLinkAsync(host.View, host.Source.Opacity);
        host.Editor.GetRequiredService<IEditorSelection>().Select(host.TargetElement);
        HeadlessTestHelpers.Settle();
        PropertyEditor targetRow = await ScrollToRowAsync(host.View, host.Target.Opacity);
        HeadlessTestHelpers.Click(targetRow);
        host.Editor.GetRequiredService<IEditorSelection>().Select(host.SourceElement);
        await RevealHostTests.UntilSettled(host.View);
    }

    private static async Task TypeNumberAsync(Window window, PropertyEditor editor, string text)
    {
        TextBox box = editor
            .GetVisualDescendants()
            .OfType<TextBox>()
            .Single(candidate => candidate.Name == "PART_InnerTextBox");
        box.Focus();
        HeadlessTestHelpers.Render();
        box.SelectAll();
        window.KeyTextInput(text);
        editor.EndTextEditing();
        HeadlessTestHelpers.Settle();
    }

    private static async Task TypeTextAsync(Window window, PropertyEditor editor, string text)
    {
        TextBox box = editor
            .GetVisualDescendants()
            .OfType<TextBox>()
            .Single(candidate => candidate.Name == "PART_InnerTextBox");
        box.Focus();
        HeadlessTestHelpers.Render();
        box.SelectAll();
        window.KeyTextInput(text);
        editor.EndTextEditing();
        HeadlessTestHelpers.Settle();
    }

    private static PropertyEditorMenu MenuOf(Control editor) =>
        editor.GetVisualDescendants().OfType<PropertyEditorMenu>().Single();

    private static Button ButtonOf(PropertyEditorMenu menu) => menu.GetVisualDescendants().OfType<Button>().First();

    private static IEnumerable<Popup> ExpressionEditors(TopLevel topLevel) =>
        topLevel.OpenedPopups.Where(popup => popup.Child is ExpressionEditorFlyoutPresenter);

    private static void Capture(Window window, string name) =>
        HeadlessCapture.SaveIfRequested(window, nameof(LinkedPropertyRowTests), name);

    [SuppressResourceClassGeneration]
    public sealed class RowHolder : EngineObject
    {
        public RowHolder()
        {
            ScanProperties<RowHolder>();
        }

        public IExpressionProperty<float> Number { get; } = Property.CreateAnimatable(10f);

        public IExpressionProperty<float> OtherNumber { get; } = Property.CreateAnimatable(20f);

        public IExpressionProperty<string?> Text { get; } = Property.CreateExpression<string?>("text");

        public IExpressionProperty<Color> Color { get; } = Property.CreateAnimatable(Beutl.Media.Colors.White);

        public IExpressionProperty<ImageSource?> Image { get; } = Property.CreateExpression<ImageSource?>();
    }

    private sealed class RowHost : IDisposable
    {
        private readonly string _imageDirectory;

        private RowHost(
            Project project,
            Window window,
            EditViewModel editor,
            Element element,
            RowHolder a,
            RowHolder b,
            RowHolder c,
            ElementPropertyTabViewModel tab,
            ElementPropertyTabView view,
            string imageDirectory
        )
        {
            Project = project;
            Window = window;
            Editor = editor;
            Element = element;
            A = a;
            B = b;
            C = c;
            Tab = tab;
            View = view;
            _imageDirectory = imageDirectory;
            ImagePath = Path.Combine(imageDirectory, "source.png");
        }

        public Project Project { get; }
        public Window Window { get; }
        public EditViewModel Editor { get; }
        public Element Element { get; }
        public RowHolder A { get; }
        public RowHolder B { get; }
        public RowHolder C { get; }
        public ElementPropertyTabViewModel Tab { get; }
        public ElementPropertyTabView View { get; }
        public string ImagePath { get; }

        public static async Task<RowHost> OpenAsync(ThemeVariant? theme = null)
        {
            (Project project, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
                "linked-row",
                duration: MediaTime.FromSeconds(6)
            );
            var a = new RowHolder();
            var b = new RowHolder();
            var c = new RowHolder();
            await TestShell.AddElementAsync(editor, () => a, MediaTime.Zero, MediaTime.FromSeconds(5));
            Element element = scene.Children.Single();
            element.AddObject(b);
            element.AddObject(c);
            editor.HistoryManager.Commit("test setup");
            HeadlessTestHelpers.Settle();
            editor.GetRequiredService<IEditorSelection>().Select(element);
            HeadlessTestHelpers.Settle();

            string imageDirectory = Directory.CreateTempSubdirectory("linked-row-").FullName;
            string imagePath = Path.Combine(imageDirectory, "source.png");
            await File.WriteAllBytesAsync(imagePath, s_png);

            var tab = new ElementPropertyTabViewModel(editor) { ShowsAllProperties = { Value = true } };
            tab.Element.Value = element;
            var view = new ElementPropertyTabView { DataContext = tab };
            var window = new Window
            {
                Content = view,
                Width = 720,
                Height = 960,
                RequestedThemeVariant = theme ?? ThemeVariant.Light,
            };
            try
            {
                window.Show();
                if (HeadlessCapture.IsRequested)
                    window.SetRenderScaling(1.5);
                HeadlessTestHelpers.Render(3);
                return new(project, window, editor, element, a, b, c, tab, view, imageDirectory);
            }
            catch
            {
                window.Close();
                tab.Dispose();
                Directory.Delete(imageDirectory, recursive: true);
                throw;
            }
        }

        public void Dispose()
        {
            Window.Close();
            Tab.Dispose();
            if (Directory.Exists(_imageDirectory))
                Directory.Delete(_imageDirectory, recursive: true);
        }

        public void Deconstruct(
            out Window window,
            out EditViewModel editor,
            out Element element,
            out RowHolder a,
            out RowHolder b,
            out RowHolder c,
            out ElementPropertyTabViewModel tab,
            out ElementPropertyTabView view
        )
        {
            window = Window;
            editor = Editor;
            element = Element;
            a = A;
            b = B;
            c = C;
            tab = Tab;
            view = View;
        }
    }
}
