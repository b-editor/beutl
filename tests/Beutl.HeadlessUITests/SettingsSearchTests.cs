using System.ComponentModel.DataAnnotations;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Api.Services;
using Beutl.Controls;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Pages;
using Beutl.Pages.SettingsPages;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.SettingsPages;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

// The search box of the settings dialog (SettingsDialog.Search.cs).
[TestFixture]
[NonParallelizable]
public sealed class SettingsSearchTests
{
    [AvaloniaTest]
    public async Task A_found_setting_opens_its_page_and_is_shown_there()
    {
        await using DialogHost host = await DialogHost.OpenAsync();
        host.Capture("idle");
        host.Type("proxy");
        Assert.That(host.Titles, Is.SupersetOf(new[]
        {
            SettingsStrings.Performance, SettingsStrings.ProxyStoreRootPath, SettingsStrings.ProxyDefaultPreset,
        }));
        Assert.That(host.Titles, Does.Not.Contain(SettingsStrings.EnableFrameCache));
        host.Capture("results");

        HeadlessTestHelpers.Click(host.Item(SettingsStrings.ProxyDefaultPreset), ticks: 3);
        HeadlessTestHelpers.Render(3);
        var page = (PerformanceSettingsPage)host.Frame.Content!;
        OptionsDisplayItem row = Row(page, SettingsStrings.ProxyDefaultPreset);
        Assert.Multiple(() =>
        {
            Assert.That(IsInView(row), Is.True, "The page scrolls to the setting.");
            Assert.That(row.Classes, Does.Contain(":highlighted"));
            Assert.That(host.Titles, Does.Contain(SettingsStrings.ProxyStoreRootPath), "The results stay, for the next one.");
            Assert.That(host.Selected, Is.EqualTo(SettingsStrings.ProxyDefaultPreset));
        });
        await host.WaitForEntranceAsync();
        host.Capture("opened");

        // Another setting on the page that is shown already.
        int visited = host.Frame.BackStack.Count;
        host.Type("gpu");
        HeadlessTestHelpers.Click(host.Item(SettingsStrings.SelectedGpu), ticks: 3);
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That(host.Frame.BackStack, Has.Count.EqualTo(visited));
            Assert.That(IsInView(Row(page, SettingsStrings.SelectedGpu)), Is.True);
        });

        await HeadlessTestHelpers.WaitUntilAsync(() => !row.Classes.Contains(":highlighted"), TimeSpan.FromSeconds(10));
    }

    [AvaloniaTest]
    public async Task The_pages_come_back_when_the_search_is_cleared()
    {
        await using DialogHost host = await DialogHost.OpenAsync();
        string[] pages = host.Titles;
        host.Type("proxy");
        host.Press(PhysicalKey.Enter);
        Assert.That(host.Frame.Content, Is.TypeOf<PerformanceSettingsPage>(), "Enter opens the first result.");
        Assert.That(host.SearchBox.IsKeyboardFocusWithin, Is.True, "What is typed next goes on in the box.");

        host.Press(PhysicalKey.Escape);
        Assert.Multiple(() =>
        {
            Assert.That(host.SearchBox.Text, Is.Empty);
            Assert.That(host.Titles, Is.EqualTo(pages));
            Assert.That(host.Selected, Is.EqualTo(SettingsStrings.Performance));
            Assert.That(host.Dialog.IsVisible, Is.True);
        });

        host.Type("proxy");
        HeadlessTestHelpers.Click(host.Dialog.FindControl<Button>("ClearSearchButton")!, ticks: 3);
        Assert.That(host.Titles, Is.EqualTo(pages));

        // The page list works as before.
        HeadlessTestHelpers.Click(host.Item(Strings.Editor), ticks: 3);
        Assert.That(host.Frame.Content, Is.TypeOf<EditorSettingsPage>());
        Assert.That(host.Selected, Is.EqualTo(Strings.Editor));
    }

    [AvaloniaTest]
    public async Task The_keyboard_reaches_the_box_and_the_results()
    {
        await using DialogHost host = await DialogHost.OpenAsync();
        host.Press(PhysicalKey.F, RawInputModifiers.Control);
        Assert.That(host.SearchBox.IsKeyboardFocusWithin, Is.True);

        host.Dialog.KeyTextInput("proxy");
        HeadlessTestHelpers.Render(3);
        host.Press(PhysicalKey.ArrowDown);
        Assert.That(host.Item(SettingsStrings.Performance).IsFocused, Is.True);
        host.Press(PhysicalKey.ArrowDown);
        host.Press(PhysicalKey.Enter);
        Assert.Multiple(() =>
        {
            Assert.That(host.Frame.Content, Is.TypeOf<PerformanceSettingsPage>());
            Assert.That(host.Selected, Is.EqualTo(host.Titles[1]));
        });
    }

    [AvaloniaTest]
    public async Task Nothing_found_is_said()
    {
        await using DialogHost host = await DialogHost.OpenAsync();
        var none = host.Dialog.FindControl<Panel>("NoSearchResults")!;
        host.Type("zzzz");
        Assert.That(host.Titles, Is.Empty);
        Assert.That(none.IsEffectivelyVisible, Is.True);
        Assert.That(host.IsBoxInItsPlace, Is.True, "The box does not follow what is below it.");
        host.Capture("nothing");

        host.Type("");
        Assert.That(none.IsVisible, Is.False);
    }

    [AvaloniaTest]
    [TestCase("frame cache")]
    [TestCase("フレームキャッシュ")]
    [TestCase("ふれーむきゃっしゅ")]
    [TestCase("ﾌﾚｰﾑ ｷｬｯｼｭ")]
    [TestCase("パフォーマンス キャッシュ")]
    public async Task Japanese_settings_are_found_in_either_language(string text)
    {
        CultureInfo previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ja-JP");
        try
        {
            await using DialogHost host = await DialogHost.OpenAsync();
            host.Type(text);
            Assert.That(host.Titles, Does.Contain(SettingsStrings.EnableFrameCache));
            host.Capture($"ja-{text}");
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [AvaloniaTest]
    public async Task The_page_with_the_best_match_comes_first()
    {
        await using DialogHost host = await DialogHost.OpenAsync();
        // The title of a page, and that of a setting of the terminal.
        host.Type("font");
        Assert.That(host.Titles[0], Is.EqualTo(SettingsStrings.Font));
        Assert.That(host.Titles, Does.Contain(SettingsStrings.TerminalFontSize));
        host.Press(PhysicalKey.Enter);
        Assert.That(host.Frame.Content, Is.TypeOf<FontSettingsPage>());

        // The words of the page and of the setting together.
        host.Type("terminal font size");
        Assert.That(host.Titles, Is.EqualTo(new[] { Strings.Terminal, SettingsStrings.TerminalFontSize }));

        // The title above a group before the choices of a setting on an earlier page.
        host.Type("proxy");
        Assert.That(host.Titles, Is.SupersetOf(new[] { Strings.Preview, Strings.PreviewSource }));
        Assert.That(host.Titles[0], Is.EqualTo(SettingsStrings.Performance));

        // A choice of a list.
        host.Type("reinhard");
        Assert.That(host.Titles, Is.EqualTo(new[] { Strings.Preview, SettingsStrings.ToneMappingMode }));
    }

    [AvaloniaTest]
    public async Task A_command_is_found_in_the_key_map()
    {
        await using DialogHost host = await DialogHost.OpenAsync();
        KeyMapSettingsItem command = host.Settings.KeyMap.Group.SelectMany(group => group.Items).First();
        host.Type(command.CommandName);
        HeadlessTestHelpers.Click(host.Item(SettingsStrings.Keymap), ticks: 3);
        Assert.Multiple(() =>
        {
            Assert.That(host.Frame.Content, Is.TypeOf<KeyMapSettingsPage>());
            Assert.That(host.Settings.KeyMap.SearchText.Value, Is.EqualTo(command.CommandName));
            Assert.That(host.Settings.KeyMap.VisibleGroups.Value.SelectMany(group => group.Items), Does.Contain(command));
        });

        // By its own name the page opens with every command.
        host.Type(SettingsStrings.Keymap);
        if (!host.Settings.KeyMap.HasMatch(SettingsStrings.Keymap))
        {
            HeadlessTestHelpers.Click(host.Item(SettingsStrings.Keymap), ticks: 3);
            Assert.That(host.Settings.KeyMap.SearchText.Value, Is.Null.Or.Empty);
        }
    }

    [AvaloniaTest]
    public async Task The_settings_of_an_extension_open_with_the_extensions_behind_them()
    {
        var extension = new SampleExtension();
        await using DialogHost host = await DialogHost.OpenAsync(extension);
        host.Type("second path");
        Assert.That(host.Titles, Is.EqualTo(new[] { extension.DisplayName, "Second path" }));
        HeadlessTestHelpers.Click(host.Item("Second path"), ticks: 3);
        HeadlessTestHelpers.Render(3);
        var page = (Control)host.Frame.Content!;
        Assert.That(page, Is.TypeOf<AnExtensionSettingsPage>());
        Assert.That(((AnExtensionSettingsPageViewModel)page.DataContext!).Extension, Is.SameAs(extension));
        Assert.That(Row(page, "Second path").Classes, Does.Contain(":highlighted"));
        Assert.That(host.Selected, Is.EqualTo("Second path"));
        await host.WaitForEntranceAsync();
        host.Capture("extension");

        // The page's own way back needs the extensions behind it.
        await ((AnExtensionSettingsPageViewModel)page.DataContext).NavigateParent.ExecuteAsync();
        HeadlessTestHelpers.Render(3);
        Assert.That(host.Frame.Content, Is.TypeOf<ExtensionsSettingsPage>());
    }

    [AvaloniaTest]
    public async Task A_row_that_opens_a_page_is_skipped()
    {
        await using DialogHost host = await DialogHost.OpenAsync();
        host.Type(SettingsStrings.DecoderPriority);
        HeadlessTestHelpers.Click(host.Item(SettingsStrings.DecoderPriority), ticks: 3);
        Assert.That(host.Frame.Content, Is.TypeOf<DecoderPriorityPage>());

        host.Frame.GoBack();
        HeadlessTestHelpers.Render(3);
        Assert.That(host.Frame.Content, Is.TypeOf<ExtensionsSettingsPage>());
        Assert.That(host.Selected, Is.EqualTo(Strings.Extensions));
    }

    // A pane with nothing but icons has a button for the box. A click on a result closes it, which leaves no room for
    // results, so the pages are back when it is opened again.
    [AvaloniaTest]
    public async Task A_narrow_pane_opens_for_the_search_and_closes_with_a_result()
    {
        await using DialogHost host = await DialogHost.OpenAsync();
        string[] pages = host.Titles;
        host.Nav.PaneDisplayMode = FANavigationViewPaneDisplayMode.LeftCompact;
        host.Nav.IsPaneOpen = false;
        HeadlessTestHelpers.Render(3);
        host.Capture("compact");

        host.Press(PhysicalKey.F, RawInputModifiers.Control);
        Assert.That(host.Nav.IsPaneOpen, Is.True);
        Assert.That(host.SearchBox.IsKeyboardFocusWithin, Is.True);
        host.Type("proxy");
        HeadlessTestHelpers.Click(host.Item(SettingsStrings.ProxyDefaultPreset), ticks: 3);
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That(host.Nav.IsPaneOpen, Is.False);
            Assert.That(host.Titles, Is.EqualTo(pages));
            Assert.That(host.Selected, Is.EqualTo(SettingsStrings.Performance));
            Assert.That(IsInView(Row((Control)host.Frame.Content!, SettingsStrings.ProxyDefaultPreset)), Is.True);
        });
    }

    private static OptionsDisplayItem Row(Control page, string title)
        => page.GetVisualDescendants().OfType<OptionsDisplayItem>().Single(row => SettingsDialog.FindTitle(row) == title);

    private static bool IsInView(OptionsDisplayItem row)
    {
        ScrollViewer view = row.FindAncestorOfType<ScrollViewer>()!;
        double top = row.TranslatePoint(default, view)!.Value.Y;
        return top >= 0 && top + row.Bounds.Height <= view.Bounds.Height;
    }

    // The dialog as it opens, with its pane open.
    private sealed class DialogHost : IAsyncDisposable
    {
        private DialogHost(SettingsDialog dialog, SettingsDialogViewModel settings)
        {
            Dialog = dialog;
            Settings = settings;
        }

        public SettingsDialog Dialog { get; }

        public SettingsDialogViewModel Settings { get; }

        public FANavigationView Nav => Dialog.FindControl<FANavigationView>("nav")!;

        public FAFrame Frame => Dialog.FindControl<FAFrame>("frame")!;

        public AutoCompleteBox SearchBox => Dialog.FindControl<AutoCompleteBox>("SearchBox")!;

        // Whether the search box is as wide as the fills of the items in the open pane: the items reach 1 px out of the
        // pane on both sides, and have 4 px around their fills.
        public bool IsBoxInItsPlace => Math.Abs(SearchBox.Bounds.Width - (Nav.OpenPaneLength + 2 - 8)) < 0.5;

        // What the pane lists, in its order.
        public string[] Titles => [.. Nav.MenuItemsSource!.OfType<FANavigationViewItem>().Select(TitleOf)];

        public string? Selected => Nav.SelectedItem is FANavigationViewItem item ? TitleOf(item) : null;

        public static async Task<DialogHost> OpenAsync(Extension? extension = null)
        {
            await TestReset.ResetShellAsync();
            MainViewModel main = TestShell.MainViewModel;
            SettingsDialogViewModel settings;
            if (extension is null)
            {
                settings = main.CreateSettingsDialog();
            }
            else
            {
                var provider = new ExtensionProvider(TestShell.Configuration.ExtensionConfig);
                provider.AddExtensions(901, main.ExtensionProvider.GetExtensions<PropertyEditorExtension>());
                provider.AddExtensions(902, [extension]);
                settings = new SettingsDialogViewModel(main.AppServices, main._beutlClients, provider);
            }

            SettingsDialog dialog = HeadlessAppWindow.Create(() => new SettingsDialog());
            dialog.DataContext = settings;
            dialog.Width = 1080;
            dialog.Height = 800;
            dialog.RequestedThemeVariant = ThemeVariant.Dark;
            var host = new DialogHost(dialog, settings);
            dialog.Show();
            host.Nav.PaneDisplayMode = FANavigationViewPaneDisplayMode.Left;
            host.Nav.IsPaneOpen = true;
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                return host.IsBoxInItsPlace;
            }, message: "The pane did not open.");
            return host;
        }

        public FANavigationViewItem Item(string title)
            => Nav.MenuItemsSource!.OfType<FANavigationViewItem>().Single(item => TitleOf(item) == title);

        // Replaces what is in the box, as typing does.
        public void Type(string text)
        {
            SearchBox.Focus();
            HeadlessTestHelpers.Render();
            SearchBox.GetVisualDescendants().OfType<TextBox>().Single().SelectAll();
            if (text.Length > 0)
                Dialog.KeyTextInput(text);
            else
                Press(PhysicalKey.Backspace);
            HeadlessTestHelpers.Render(3);
            Assert.That(SearchBox.Text ?? "", Is.EqualTo(text));
        }

        public void Press(PhysicalKey key, RawInputModifiers modifiers = RawInputModifiers.None)
        {
            Dialog.KeyPressQwerty(key, modifiers);
            Dialog.KeyReleaseQwerty(key, modifiers);
            HeadlessTestHelpers.Render(3);
        }

        // Until the page has faded and moved into place.
        public Task WaitForEntranceAsync()
            => HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                return Frame.Content is Control { Opacity: 1 } page && page.TranslatePoint(default, Frame) is { } origin
                       && Math.Abs(origin.X) < 0.01 && Math.Abs(origin.Y) < 0.01;
            });

        public void Capture(string name) => HeadlessCapture.SaveIfRequested(Dialog, "settings-search", name);

        public ValueTask DisposeAsync()
        {
            Dialog.Close();
            Settings.Dispose();
            HeadlessTestHelpers.Settle();
            return ValueTask.CompletedTask;
        }

        private static string TitleOf(FANavigationViewItem item) => item.Content as string ?? ((SettingsSearchRow)item.Content!).Title;
    }

    private sealed class SampleExtension : Extension
    {
        public override string DisplayName => "Sample settings";

        public override SampleSettings Settings { get; } = new();
    }

    public sealed class SampleSettings : ExtensionSettings
    {
        public SampleSettings() => ScanProperties<SampleSettings>();

        [Display(Name = "First path")]
        public IProperty<string> FirstPath { get; } = new ValueOnlyProperty<string>("first");

        [Display(Name = "Second path")]
        public IProperty<string> SecondPath { get; } = new ValueOnlyProperty<string>("second");
    }
}
