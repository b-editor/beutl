using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Runtime.CompilerServices;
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
using Beutl.RuntimeComponents;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.SettingsPages;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.HeadlessUITests;

// The search box of the settings dialog (SettingsDialog.Search.cs).
[TestFixture]
[NonParallelizable]
public sealed class SettingsSearchTests
{
    private TimeSpan _highlightDuration;

    // A setting stays lit up until the test has looked at it, however long that takes.
    [SetUp]
    public void SetUp()
    {
        _highlightDuration = OptionsDisplayItem.HighlightDuration;
        OptionsDisplayItem.HighlightDuration = TimeSpan.FromDays(1);
    }

    [TearDown]
    public void TearDown() => OptionsDisplayItem.HighlightDuration = _highlightDuration;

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

        host.Click(SettingsStrings.ProxyDefaultPreset);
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
        OptionsDisplayItem.HighlightDuration = TimeSpan.FromMilliseconds(1);
        host.Type("gpu");
        host.Click(SettingsStrings.SelectedGpu);
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That(host.Frame.BackStack, Has.Count.EqualTo(visited));
            Assert.That(IsInView(Row(page, SettingsStrings.SelectedGpu)), Is.True);
        });

        OptionsDisplayItem lit = Row(page, SettingsStrings.SelectedGpu);
        await HeadlessTestHelpers.WaitUntilAsync(() => !lit.Classes.Contains(":highlighted"));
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
        host.Click(Strings.Editor);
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
        Assert.That(host.Selected, Is.EqualTo(SettingsStrings.Performance));
        host.Press(PhysicalKey.ArrowDown);
        host.Press(PhysicalKey.ArrowDown);
        Assert.That(host.Selected, Is.EqualTo(host.Titles[2]));
        Assert.That(host.Frame.Content, Is.TypeOf<AccountSettingsPage>(), "Choosing opens nothing yet.");
        host.Press(PhysicalKey.Enter);
        Assert.Multiple(() =>
        {
            Assert.That(host.Frame.Content, Is.TypeOf<PerformanceSettingsPage>());
            Assert.That(host.Selected, Is.EqualTo(host.Titles[2]));
            Assert.That(host.SearchBox.IsKeyboardFocusWithin, Is.True);
        });
    }

    // FANavigationView keeps in mind that an item was invoked which was selected already, and failed when the search
    // replaced its items then.
    [AvaloniaTest]
    public async Task Typing_goes_on_after_the_selected_item_is_opened_again()
    {
        await using DialogHost host = await DialogHost.OpenAsync();
        InvokeSelected();
        host.Type("proxy");
        Assert.That(host.Titles, Does.Contain(SettingsStrings.ProxyDefaultPreset), "After a page.");

        host.Press(PhysicalKey.Enter);
        string? opened = host.Selected;
        InvokeSelected();
        host.Type("cache");
        Assert.That(host.Titles, Does.Contain(SettingsStrings.EnableFrameCache), "After a setting.");
        Assert.That(host.Selected, Is.Not.Null.And.Not.EqualTo(opened));

        host.Press(PhysicalKey.Enter);
        InvokeSelected();
        Control page = (Control)host.Frame.Content!;
        host.Type("");
        Assert.That(host.Selected, Is.EqualTo(SettingsStrings.Performance));
        Assert.That(host.Frame.Content, Is.SameAs(page), "The pages come back without opening one.");

        void InvokeSelected()
        {
            host.SelectedContainer!.Focus();
            host.Press(PhysicalKey.Enter);
        }
    }

    [AvaloniaTest]
    public async Task Nothing_found_is_said()
    {
        await using DialogHost host = await DialogHost.OpenAsync();
        var none = host.Dialog.FindControl<EmptyState>("NoSearchResults")!;
        host.Type("zzzz");
        Assert.That(host.Titles, Is.Empty);
        Assert.That(none.IsEffectivelyVisible, Is.True);
        Assert.That(host.IsBoxInItsPlace, Is.True, "The box does not follow what is below it.");
        host.Capture("nothing");

        host.Type("");
        Assert.That(none.IsEffectivelyVisible, Is.False);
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
        host.Type("bing");
        Assert.That(host.Titles, Does.Contain(Strings.BrowserSearchEngine));
        host.Type("deutsch");
        Assert.That(host.Titles, Does.Contain(SettingsStrings.Language));
        host.Type(OperatingSystem.IsMacOS() ? "⌘+enter" : "ctrl+enter");
        Assert.That(host.Titles, Does.Contain(SettingsStrings.AiAgents_RuntimeComposerSendKey));
        host.Type(Strings.ProxyPresetEighth);
        Assert.That(host.Titles, Does.Contain(SettingsStrings.ProxyDefaultPreset));
    }

    [AvaloniaTest]
    public async Task A_command_is_found_in_the_key_map()
    {
        await using DialogHost host = await DialogHost.OpenAsync();
        KeyMapSettingsItem command = host.Settings.KeyMap.Group.SelectMany(group => group.Items).First();
        host.Type(command.CommandName);
        host.Click(SettingsStrings.Keymap);
        Assert.Multiple(() =>
        {
            Assert.That(host.Frame.Content, Is.TypeOf<KeyMapSettingsPage>());
            Assert.That(host.Settings.KeyMap.SearchText.Value, Is.EqualTo(command.CommandName));
            Assert.That(host.Settings.KeyMap.VisibleGroups.Value.SelectMany(group => group.Items), Does.Contain(command));
        });

        // By its own name the page opens with every command.
        host.Type("keymap");
        Assert.That(host.Settings.KeyMap.HasMatch("keymap"), Is.False);
        // Not with a click, which would be the second one of a double click at this place.
        host.Press(PhysicalKey.Enter);
        Assert.That(host.Settings.KeyMap.SearchText.Value, Is.Null.Or.Empty);
    }

    [AvaloniaTest]
    public async Task The_settings_of_an_extension_open_with_the_extensions_behind_them()
    {
        var extension = new SampleExtension();
        await using DialogHost host = await DialogHost.OpenAsync(extension);
        host.Type("second path");
        Assert.That(host.Titles, Is.EqualTo(new[] { extension.DisplayName, "Second path" }));
        host.Click("Second path");
        HeadlessTestHelpers.Render(3);
        var page = (Control)host.Frame.Content!;
        Assert.That(page, Is.TypeOf<AnExtensionSettingsPage>());
        Assert.That(((AnExtensionSettingsPageViewModel)page.DataContext!).Extension, Is.SameAs(extension));
        Assert.That(Row(page, "Second path").Classes, Does.Contain(":highlighted"));
        Assert.That(host.Selected, Is.EqualTo("Second path"));
        await host.WaitForEntranceAsync();
        host.Capture("extension");

        // Again on the page that is shown.
        int visited = host.Frame.BackStack.Count;
        host.Type("first path");
        host.Press(PhysicalKey.Enter);
        Assert.That(host.Frame.BackStack, Has.Count.EqualTo(visited));
        Assert.That(Row(page, "First path").Classes, Does.Contain(":highlighted"));

        // The page's own way back needs the extensions behind it.
        await ((AnExtensionSettingsPageViewModel)page.DataContext).NavigateParent.ExecuteAsync();
        HeadlessTestHelpers.Render(3);
        Assert.That(host.Frame.Content, Is.TypeOf<ExtensionsSettingsPage>());
    }

    // An extension that is unloaded while its settings are listed, as a development build is when it is built again, leaves
    // the results at once, and nothing in the dialog keeps it in memory.
    [AvaloniaTest]
    public async Task An_extension_that_is_unloaded_is_let_go()
    {
        await using DialogHost host = await DialogHost.OpenAsync(new FailingExtension());
        WeakReference extension = SearchForAddedExtension(host);
        UnloadAddedExtension(host);
        HeadlessTestHelpers.Render(3);
        Assert.That(host.Titles, Is.Empty);
        for (int i = 0; i < 10 && extension.IsAlive; i++)
        {
            HeadlessTestHelpers.Render();
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.That(extension.IsAlive, Is.False);
    }

    // By itself, since the result has the extension.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void UnloadAddedExtension(DialogHost host) => host.Extensions!.RemoveExtensions(903);

    // The settings of an extension are found when it is loaded, beside one whose settings cannot be read.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference SearchForAddedExtension(DialogHost host)
    {
        host.Type("zebra");
        Assert.That(host.Titles, Is.Empty);
        var extension = new SampleExtension();
        host.Extensions!.AddExtensions(903, [extension]);
        HeadlessTestHelpers.Render(3);
        Assert.That(host.Titles, Is.EqualTo(new[] { extension.DisplayName, "Second path" }), "By the title above its group.");
        return new WeakReference(extension);
    }

    // The software of an extension comes and goes with it.
    [AvaloniaTest]
    public async Task Software_is_found_while_its_page_lists_it()
    {
        await using DialogHost host = await DialogHost.OpenAsync();
        RuntimeComponentManager components = TestShell.MainViewModel.AppServices.GetRequiredService<RuntimeComponentManager>();
        host.Type("sample codec");
        Assert.That(host.Titles, Is.Empty);
        var component = new SampleComponent();
        components.Register(component);
        try
        {
            HeadlessTestHelpers.Settle();
            host.Type("sample code");
            Assert.That(host.Titles, Is.EqualTo(new[] { ComponentStrings.Title, component.DisplayName }));
        }
        finally
        {
            components.Unregister(component);
            HeadlessTestHelpers.Settle();
        }

        host.Type("sample codec");
        Assert.That(host.Titles, Is.Empty);
    }

    [AvaloniaTest]
    public async Task A_row_that_opens_a_page_is_skipped()
    {
        await using DialogHost host = await DialogHost.OpenAsync();
        host.Type(SettingsStrings.DecoderPriority);
        host.Click(SettingsStrings.DecoderPriority);
        Assert.That(host.Frame.Content, Is.TypeOf<DecoderPriorityPage>());

        host.Frame.GoBack();
        HeadlessTestHelpers.Render(3);
        Assert.That(host.Frame.Content, Is.TypeOf<PerformanceSettingsPage>());
        Assert.That(host.Selected, Is.EqualTo(SettingsStrings.Performance));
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
        Assert.That(host.Nav.IsPaneOpen, Is.True);
        host.Click(SettingsStrings.ProxyDefaultPreset);
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That(host.Nav.IsPaneOpen, Is.False);
            Assert.That(host.Titles, Is.EqualTo(pages));
            Assert.That(host.Selected, Is.EqualTo(SettingsStrings.Performance));
            Assert.That(IsInView(Row((Control)host.Frame.Content!, SettingsStrings.ProxyDefaultPreset)), Is.True);
        });

        // The page that is shown is among the results, and selected there, which does not close the pane.
        host.Press(PhysicalKey.F, RawInputModifiers.Control);
        host.Type("cache");
        Assert.Multiple(() =>
        {
            Assert.That(host.Nav.IsPaneOpen, Is.True);
            Assert.That(host.Selected, Is.EqualTo(SettingsStrings.Performance));
            Assert.That(host.Titles, Does.Contain(SettingsStrings.EnableFrameCache));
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

        // The dialog's own extensions, when it was opened with one.
        public ExtensionProvider? Extensions { get; private init; }

        public FANavigationView Nav => Dialog.FindControl<FANavigationView>("nav")!;

        public FAFrame Frame => Dialog.FindControl<FAFrame>("frame")!;

        public AutoCompleteBox SearchBox => Dialog.FindControl<AutoCompleteBox>("SearchBox")!;

        // Whether the search box is as wide as the fills of the items in the open pane: the items reach 1 px out of the
        // pane on both sides, and have 4 px around their fills.
        public bool IsBoxInItsPlace => Math.Abs(SearchBox.Bounds.Width - (Nav.OpenPaneLength + 2 - 8)) < 0.5;

        // What the pane lists, in its order: the results, or else the pages.
        public string[] Titles => IsSearching
            ? [.. Results.Items.OfType<SettingsSearchItem>().Select(item => item.Title)]
            : [.. Pages.Select(item => (string)item.Content!)];

        public string? Selected => IsSearching
            ? (Results.SelectedItem as SettingsSearchItem)?.Title
            : (Nav.SelectedItem as FANavigationViewItem)?.Content as string;

        public Control? SelectedContainer => IsSearching ? Results.ContainerFromIndex(Results.SelectedIndex) : Nav.SelectedItem as Control;

        private ListBox Results => Dialog.FindControl<ListBox>("ResultList")!;

        private bool IsSearching => Results.IsEffectivelyVisible;

        private IEnumerable<FANavigationViewItem> Pages => Nav.MenuItemsSource!.OfType<FANavigationViewItem>();

        public static async Task<DialogHost> OpenAsync(Extension? extension = null)
        {
            await TestReset.ResetShellAsync();
            MainViewModel main = TestShell.MainViewModel;
            SettingsDialogViewModel settings;
            ExtensionProvider? provider = null;
            if (extension is null)
            {
                settings = main.CreateSettingsDialog();
            }
            else
            {
                provider = new ExtensionProvider(TestShell.Configuration.ExtensionConfig);
                provider.AddExtensions(901, main.ExtensionProvider.GetExtensions<PropertyEditorExtension>());
                provider.AddExtensions(902, [extension]);
                settings = new SettingsDialogViewModel(main.AppServices, main._beutlClients, provider);
            }

            SettingsDialog dialog = HeadlessAppWindow.Create(() => new SettingsDialog());
            dialog.DataContext = settings;
            dialog.Width = 1080;
            dialog.Height = 800;
            dialog.RequestedThemeVariant = ThemeVariant.Dark;
            var host = new DialogHost(dialog, settings) { Extensions = provider };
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

        public void Click(string title)
        {
            int index = Array.IndexOf(Titles, title);
            Assert.That(index, Is.GreaterThanOrEqualTo(0), $"{title} is not in the pane.");
            HeadlessTestHelpers.Click(IsSearching ? Results.ContainerFromIndex(index)! : Pages.ElementAt(index), ticks: 3);
        }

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
    }

    private sealed class SampleComponent : RuntimeComponent
    {
        public override string Id => "settings-search-tests.sample-codec";

        public override string DisplayName => "Sample codec";

        public override Task<RuntimeComponentInfo?> FindInstalledAsync(CancellationToken cancellationToken)
            => Task.FromResult<RuntimeComponentInfo?>(null);

        public override Task InstallAsync(RuntimeComponentInstallContext context, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    private sealed class FailingExtension : Extension
    {
        public override string DisplayName => throw new InvalidOperationException("No name.");

        public override SampleSettings Settings { get; } = new();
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

        [Display(Name = "Second path", GroupName = "Zebra")]
        public IProperty<string> SecondPath { get; } = new ValueOnlyProperty<string>("second");
    }
}
