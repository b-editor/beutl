using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Controls.NativeContextMenu;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Components.Views;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using TextBlock = Beutl.Graphics.Shapes.TextBlock;

namespace Beutl.HeadlessUITests;

// Giving elements some of the settings of the one that was copied, from the menu, the list and the keys.
[TestFixture]
public sealed class PasteSettingsTests
{
    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task A_click_in_the_menu_pastes_one_kind_on_all_that_are_selected()
    {
        using Host host = await Host.CreateAsync("paste-settings-menu");

        Assert.That(host.OpenMenu(host.Second), Is.Null, "nothing was copied");

        await host.CopyAsync(host.Source);
        host.Select(host.Second, host.Text);
        FAMenuFlyoutSubItem menu = host.OpenMenu(host.Second)!;
        Assert.That(menu.Items.OfType<FAMenuFlyoutItem>().Select(item => (item.Text, ItemDetail.GetText(item))), Is.EqualTo(new[]
        {
            ("すべて", null),
            ("矩形", "幅 200"),
            ("配置", "スケール 118%"),
            ("見た目", "不透明度 40%、塗り"),
            ("エフェクト", "明るさ、ビネット"),
            ("選んで貼り付け…", null),
        }));
        HeadlessCapture.SaveIfRequested(host.Window, "PasteSettings", "menu");

        host.Choose(menu, "エフェクト");

        Assert.Multiple(() =>
        {
            Assert.That(new[] { host.Second, host.Text }.Select(Effects), Is.EqualTo(new[] { "Blur, Brightness, Vignette", "Brightness, Vignette" }));
            Assert.That(Opacity(host.Second), Is.EqualTo(100));
            Assert.That(host.Editor.HistoryManager.UndoCount, Is.EqualTo(host.UndoCount + 1));
        });
        host.Editor.HistoryManager.Undo();
        Assert.That(new[] { host.Second, host.Text }.Select(Effects), Is.EqualTo(new[] { "Blur", "" }));
    }

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task The_list_shows_what_is_checked_and_takes_it_back_when_it_closes()
    {
        using Host host = await Host.CreateAsync("paste-settings-list");
        await host.CopyAsync(host.Source);
        host.Select(host.Second, host.Text);

        PasteSettingsFlyout list = host.OpenList(host.Second);
        Assert.That((Effects(host.Second), Opacity(host.Second)), Is.EqualTo(("Blur, Brightness, Vignette", 40f)), "all are checked at first");
        Toggle(list, SettingKind.Effects);
        Toggle(list, SettingKind.Own);
        Assert.That((Effects(host.Second), Opacity(host.Second), Opacity(host.Text)), Is.EqualTo(("Blur", 40f, 40f)));
        HeadlessCapture.SaveIfRequested(host.Window, "PasteSettings", "list");

        list.Hide();
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That((Effects(host.Second), Opacity(host.Second), Opacity(host.Text)), Is.EqualTo(("Blur", 100f, 100f)));
            Assert.That(host.Editor.HistoryManager.UndoCount, Is.EqualTo(host.UndoCount));
        });

        list = host.OpenList(host.Second);
        Toggle(list, SettingKind.Effects);
        list.ConfirmButton!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(list.IsOpen, Is.False);
            Assert.That((Effects(host.Second), Opacity(host.Second), Opacity(host.Text)), Is.EqualTo(("Blur", 40f, 40f)));
            Assert.That(host.Editor.HistoryManager.UndoCount, Is.EqualTo(host.UndoCount + 1));
        });

        // The next one starts with the same kinds.
        list = host.OpenList(host.Text);
        Assert.That(list.Rows.Where(row => row.Button.IsChecked == true).Select(row => row.Kind), Does.Not.Contain(SettingKind.Effects));
        foreach ((SettingKind kind, ToggleButton button) in list.Rows)
        {
            if (button.IsChecked == true) Toggle(list, kind);
        }

        Assert.That(list.ConfirmButton!.IsEnabled, Is.False);
        list.Hide();
    }

    [AvaloniaTest]
    public async Task The_keys_paste_the_kinds_that_were_pasted_last()
    {
        using Host host = await Host.CreateAsync("paste-settings-keys");
        using var notifications = new NotificationCapture(TestShell.Notifications);
        host.Select(host.Text);
        await host.RunKeysAsync();
        Assert.That(notifications.Single().Message, Is.EqualTo(Strings.PasteSettings_NothingCopied));

        await host.CopyAsync(host.Source);
        host.Select(host.Second);
        host.Choose(host.OpenMenu(host.Second)!, GraphicsStrings.Appearance);
        host.Select(host.Text);
        await host.RunKeysAsync();

        Assert.That((Effects(host.Text), Opacity(host.Text)), Is.EqualTo(("", 40f)));
    }

    [AvaloniaTest]
    public async Task The_keys_keep_to_what_was_chosen_after_an_element_that_takes_no_more()
    {
        using Host host = await Host.CreateAsync("paste-settings-keys-chosen");
        ((Drawable)host.Second.Objects[0]).FilterEffect.Value = null;
        await host.CopyAsync(host.Second);
        var timeline = host.Editor.FindToolTab<TimelineTabViewModel>()!;
        timeline.PasteSettings(timeline.FindPastedSettings([host.Source])!, [SettingKind.Placement, SettingKind.Appearance]);

        host.Select(host.Text);
        await host.RunKeysAsync();
        host.Select(host.Source);
        await host.RunKeysAsync();

        Assert.That(((RectShape)host.Source.Objects[0]).Width.Value, Is.EqualTo(200), "the size of the shape was not chosen");
    }

    [AvaloniaTest]
    public async Task A_locked_element_stays_as_it_is_and_the_others_do_not_wait_for_it()
    {
        using Host host = await Host.CreateAsync("paste-settings-locked");
        using var notifications = new NotificationCapture(TestShell.Notifications);
        await host.CopyAsync(host.Source);
        host.Second.IsLocked.Value = true;
        host.Select(host.Second, host.Text);

        host.Choose(host.OpenMenu(host.Text)!, GraphicsStrings.Appearance);

        Assert.Multiple(() =>
        {
            Assert.That((Opacity(host.Second), Opacity(host.Text)), Is.EqualTo((100f, 40f)));
            Assert.That(notifications.Single().Message, Is.EqualTo(Strings.PasteSettings_LockedLeft));
        });

        host.Select(host.Second);
        await host.RunKeysAsync();
        Assert.That(notifications.All.Select(item => item.Message),
            Is.EqualTo(new[] { Strings.PasteSettings_LockedLeft, Strings.PasteSettings_LockedLeft }));
        Assert.That(host.OpenMenu(host.Second), Is.Null, "none of it could be changed");
    }

    // In a native menu the detail is below the name.
    [AvaloniaTest]
    public async Task A_native_menu_has_the_details_too()
    {
        using Host host = await Host.CreateAsync("paste-settings-native");
        await host.CopyAsync(host.Source);

        host.OpenMenu(host.Second);
        IReadOnlyList<ContextMenuEntry> entries = ContextMenuEntry.TryRead((ItemsControl)host.Flyout!.Popup.Child!)!;

        ContextMenuEntry menu = entries.Single(entry => entry.Title == Strings.PasteSettings);
        Assert.That(menu.Children.Single(entry => entry.Title == GraphicsStrings.Appearance).Detail, Does.Contain("40%"));
    }

    private static void Toggle(PasteSettingsFlyout list, SettingKind kind)
    {
        ToggleButton button = list.Rows.Single(row => row.Kind == kind).Button;
        button.IsChecked = button.IsChecked != true;
        HeadlessTestHelpers.Render();
    }

    private static float Opacity(Element element) => ((Drawable)element.Objects[0]).Opacity.Value;

    private static string Effects(Element element) => string.Join(", ",
        (((Drawable)element.Objects[0]).FilterEffect.Value as FilterEffectGroup)?.Children.Select(effect => effect.GetType().Name) ?? []);

    private sealed class Host : IDisposable
    {
        private readonly DarkBorderTheme _theme = new();

        private Host(EditViewModel editor)
        {
            Editor = editor;
            Window = new Window { Content = new EditView { DataContext = editor }, Width = 1200, Height = 800 };
        }

        public static async Task<Host> CreateAsync(string name)
        {
            (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(name);
            var host = new Host(editor);
            Func<Drawable>[] contents =
            [
                () => new RectShape { Width = { Value = 200 }, Opacity = { Value = 40 }, Transform = { Value = Scale() }, FilterEffect = { Value = Group(new Brightness(), new Vignette()) } },
                () => new RectShape { FilterEffect = { Value = Group(new Blur()) } },
                () => new TextBlock { Text = { Value = "Text" } },
            ];
            for (int i = 0; i < contents.Length; i++)
                await TestShell.AddElementAsync(editor, contents[i], MediaTime.FromSeconds(i), MediaTime.FromSeconds(1), i);
            (host.Source, host.Second, host.Text) = (scene.Children[0], scene.Children[1], scene.Children[2]);
            editor.HistoryManager.Commit("Setup");
            host.UndoCount = editor.HistoryManager.UndoCount;
            host.Window.Show();
            ClipboardHelper.OverrideClipboard = host.Window.Clipboard;
            await host.Window.Clipboard!.ClearAsync();
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                return scene.Children.All(element => host.View(element) is not null);
            });
            return host;
        }

        public EditViewModel Editor { get; }

        public Window Window { get; }

        public Element Source { get; private set; } = null!;

        public Element Second { get; private set; } = null!;

        public Element Text { get; private set; } = null!;

        public int UndoCount { get; private set; }

        public FAMenuFlyout? Flyout { get; private set; }

        public async Task CopyAsync(Element element)
            => Assert.That(await Editor.GetRequiredService<IElementClipboardService>().CopyAsync([element]), Is.True);

        public void Select(params Element[] elements)
        {
            var selection = Editor.GetRequiredService<IEditorSelection>();
            selection.SelectedElements.Clear();
            selection.Select(elements[0]);
            // The first is not there again when it already was the selected object.
            foreach (Element element in elements.Except(selection.SelectedElements).ToArray())
                selection.SelectedElements.Add(element);
            HeadlessTestHelpers.Render();
        }

        // The menu of settings to paste, or null where the element's menu does not have it.
        public FAMenuFlyoutSubItem? OpenMenu(Element element)
        {
            Border border = View(element)!.FindControl<Border>("border")!;
            Flyout = (FAMenuFlyout)border.ContextFlyout!;
            Flyout.ShowAt(border);
            HeadlessTestHelpers.Render(3);
            FAMenuFlyoutSubItem? menu = Flyout.Items.OfType<FAMenuFlyoutSubItem>().SingleOrDefault(item => item.Name == "pasteSettingsMenu");
            if (menu is null) Flyout.Hide();
            return menu;
        }

        public void Choose(FAMenuFlyoutSubItem menu, string text)
        {
            FAMenuFlyoutItem item = menu.Items.OfType<FAMenuFlyoutItem>().Single(item => item.Text == text);
            Flyout!.Hide();
            item.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            HeadlessTestHelpers.Render(3);
        }

        public PasteSettingsFlyout OpenList(Element element)
        {
            Choose(OpenMenu(element)!, Strings.PasteSettings_Choose);
            return View(element)!.OpenedPasteSettings!;
        }

        public Task RunKeysAsync() => TimelineTabExtension.Instance.RunAsync(
            Editor.FindToolTab<TimelineTabViewModel>()!, new ContextCommandExecution(TimelineTabExtension.PasteSettingsCommandId));

        public void Dispose()
        {
            ClipboardHelper.OverrideClipboard = null;
            Flyout?.Hide();
            Window.Close();
            HeadlessTestHelpers.Settle();
            _theme.Dispose();
        }

        private ElementView? View(Element element) => Window.GetVisualDescendants().OfType<ElementView>()
            .FirstOrDefault(view => view.DataContext is ElementViewModel model && model.Model == element);

        private static FilterEffectGroup Group(params FilterEffect[] effects)
        {
            var group = new FilterEffectGroup();
            group.Children.AddRange(effects);
            return group;
        }

        private static Graphics.Transformation.TransformGroup Scale()
        {
            var group = new Graphics.Transformation.TransformGroup();
            group.Children.Add(new Graphics.Transformation.ScaleTransform { Scale = { Value = 118 } });
            return group;
        }
    }
}
