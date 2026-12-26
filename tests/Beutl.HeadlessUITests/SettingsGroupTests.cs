using System.ComponentModel.DataAnnotations;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Api.Services;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Extensibility;
using Beutl.Pages;
using Beutl.Pages.SettingsPages;
using Beutl.Testing.Headless;
using Beutl.ViewModels.SettingsPages;
using FluentAvalonia.UI.Controls;
using FluentAvalonia.UI.Media.Animation;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class SettingsGroupTests
{
    [AvaloniaTest]
    public void Extension_update_setting_selects_and_persists_each_mode()
    {
        var setting = TestShell.Configuration.UpdateConfig.ExtensionUpdates;
        ExtensionUpdateMode previous = setting.Value;
        using var model = new ExtensionsSettingsPageViewModel(
            new ExtensionProvider(TestShell.Configuration.ExtensionConfig),
            TestShell.MainViewModel.AppServices
        );
        var page = new ExtensionsSettingsPage { DataContext = model };
        var window = new Window
        {
            Width = 480,
            Height = 380,
            Content = page,
        };
        try
        {
            setting.Value = ExtensionUpdateMode.WithAppUpdate;
            window.Show();
            HeadlessTestHelpers.Render(3);
            ComboBox choice = page.GetVisualDescendants().OfType<ComboBox>().Single();
            Assert.That(choice.SelectedIndex, Is.EqualTo(1));
            foreach (ExtensionUpdateMode mode in Enum.GetValues<ExtensionUpdateMode>())
            {
                choice.SelectedIndex = (int)mode;
                Assert.That(setting.Value, Is.EqualTo(mode));
            }
            HeadlessCapture.SaveIfRequested(window, "extension-updates", "settings");
        }
        finally
        {
            window.Close();
            setting.Value = previous;
        }
    }

    [AvaloniaTest]
    public void Dividers_follow_visible_rows_after_hiding_removing_and_inserting_items()
    {
        var panel = new OptionsGroupPanel { SeparatorBrush = Brushes.Red, VerticalAlignment = VerticalAlignment.Top };
        Border[] rows = Enumerable
            .Range(0, 3)
            .Select(_ => new Border { Height = 40, Background = Brushes.White })
            .ToArray();
        panel.Children.AddRange(rows);
        var window = new Window
        {
            Content = panel,
            Background = Brushes.White,
            Width = 320,
            Height = 160,
        };
        try
        {
            window.Show();
            AssertLines(40, 81);
            rows[1].IsVisible = false;
            AssertLines(40);
            panel.Children.Remove(rows[0]);
            AssertLines();
            panel.Children.Insert(0, rows[0]);
            AssertLines(40);
            rows[1].IsVisible = true;
            AssertLines(40, 81);
            rows[0].Height = 60;
            AssertLines(60, 101);
            panel.SeparatorBrush = Brushes.Transparent;
            AssertLines();
        }
        finally
        {
            window.Close();
        }

        void AssertLines(params int[] expected)
        {
            HeadlessTestHelpers.Render();
            using WriteableBitmap frame = window.CaptureRenderedFrame()!;
            using ILockedFramebuffer buffer = frame.Lock();
            Assert.That(buffer.Format, Is.EqualTo(PixelFormat.Rgba8888).Or.EqualTo(PixelFormat.Bgra8888));
            Assert.That(buffer.Size.Width, Is.GreaterThan(160));
            List<int> redRows = [];
            int redOffset = buffer.Format == PixelFormat.Bgra8888 ? 2 : 0;
            for (int y = 0; y < buffer.Size.Height; y++)
            {
                IntPtr pixel = buffer.Address + y * buffer.RowBytes + 160 * 4;
                if (Marshal.ReadByte(pixel, redOffset) > 200 && Marshal.ReadByte(pixel, 1) < 50)
                    redRows.Add(y);
            }
            Assert.That(redRows, Is.EqualTo(expected), "Only the gaps between visible items should have a divider.");
        }
    }

    // Rows that move to their new place (a settings page's) take the divider above them along, instead of leaving it
    // where they are heading. Taller rows push a green and a blue row down slowly, so a frame just after shows both on
    // their way, each right below its divider.
    [AvaloniaTest]
    public async Task Dividers_move_with_rows_that_move_to_their_place()
    {
        var panel = new OptionsGroupPanel { SeparatorBrush = Brushes.Red, VerticalAlignment = VerticalAlignment.Top };
        Border[] rows =
        [
            new() { Height = 40, Background = Brushes.White },
            new() { Height = 40, Background = Brushes.Lime },
            new() { Height = 40, Background = Brushes.Blue },
        ];
        foreach (Border row in rows)
        {
            ImplicitMotion.SetDuration(row, TimeSpan.FromSeconds(10));
            ImplicitMotion.SetAnimatesOffset(row, true);
        }

        panel.Children.AddRange(rows);
        var window = new Window
        {
            Content = panel,
            Background = Brushes.White,
            Width = 320,
            Height = 260,
        };
        try
        {
            window.Show();
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return panel
                        .GetVisualDescendants()
                        .Where(ImplicitMotion.GetAnimatesOffset)
                        .All(ImplicitMotion.IsActive);
                },
                message: "The rows and dividers did not start moving with their layout."
            );
            (int[] lines, int green, int blue) = Draw();
            Assert.That(lines, Is.EqualTo(new[] { 40, 81 }));
            Assert.That((green, blue), Is.EqualTo((41, 82)));

            rows[0].Height = 140;
            (lines, green, blue) = Draw();
            Assert.Multiple(() =>
            {
                Assert.That(blue, Is.InRange(82, 160), "The blue row jumped to its new place.");
                Assert.That(lines, Has.Length.EqualTo(2), "The dividers were not drawn once each.");
                // Drawn between pixels on its way, a row's edge and its divider blur over two pixel rows.
                Assert.That(
                    lines.ElementAtOrDefault(0),
                    Is.InRange(green - 2, green),
                    "The first divider left the green row."
                );
                Assert.That(
                    lines.ElementAtOrDefault(1),
                    Is.InRange(blue - 2, blue),
                    "The second divider left the blue row."
                );
            });
        }
        finally
        {
            window.Close();
        }

        // The first pixel row of each divider at x = 160, and the top rows of the green and the blue row there. The
        // dividers stop 12 px short of the panel's sides, so x = 4 shows what is under them: a divider on its way, drawn
        // between two pixel rows, tints each by part of its colour, which over the green row is not red enough alone.
        (int[] Lines, int Green, int Blue) Draw()
        {
            HeadlessTestHelpers.Render();
            using WriteableBitmap frame = window.CaptureRenderedFrame()!;
            List<int> lines = [];
            int green = -1,
                blue = -1;
            bool inLine = false;
            for (int y = 0; y < frame.PixelSize.Height; y++)
            {
                (int r, int g, int b) = HeadlessTestHelpers.ReadPixel(frame, new PixelPoint(160, y));
                (int r0, int g0, int b0) = HeadlessTestHelpers.ReadPixel(frame, new PixelPoint(4, y));
                int dr = r - r0,
                    dg = g - g0,
                    db = b - b0;
                bool line = dr * dr + dg * dg + db * db > 90 * 90;
                if (line && !inLine)
                    lines.Add(y);
                inLine = line;
                if (green < 0 && g > 150 && r < 120 && b < 120)
                    green = y;
                if (blue < 0 && b > 150 && r < 120 && g < 120)
                    blue = y;
            }

            return (lines.ToArray(), green, blue);
        }
    }

    // In the settings dialog, what is below a card that opens moves to its new place: the cards after it in its group,
    // what follows the group on the page and the key map's groups. A page's scroll viewer brings the page down with
    // them when a close near its end clamps it.
    [AvaloniaTest]
    public async Task Settings_pages_move_what_is_below_a_card_that_opens()
    {
        await TestReset.ResetShellAsync();
        using var model = TestShell.MainViewModel.CreateSettingsDialog();
        var dialog = HeadlessAppWindow.Create(() => new SettingsDialog());
        dialog.DataContext = model;
        dialog.Width = 800;
        dialog.Height = 760;
        try
        {
            model.GoToBrowserSettingsPage();
            dialog.Show();
            HeadlessTestHelpers.Render(3);
            var frame = dialog.FindControl<FAFrame>("frame")!;
            OptionsDisplayItem blockAds = ((Control)frame.Content!)
                .GetVisualDescendants()
                .OfType<OptionsDisplayItem>()
                .Single(row => Equals(row.Header, Beutl.Language.Strings.BrowserBlockAds));
            var cards = (OptionsGroupPanel)blockAds.Parent!;
            var group = (Control)cards.Parent!;
            var page = (StackPanel)group.Parent!;
            Control[] below =
            [
                .. cards.Children.Skip(cards.Children.IndexOf(blockAds) + 1),
                .. page.Children.Skip(page.Children.IndexOf(group) + 1),
            ];
            Assert.That(below, Has.Length.EqualTo(5));
            await UntilMoving(below);
            Assert.That(ImplicitMotion.GetAnimatesClamps((ScrollViewer)page.Parent!), Is.True);

            // Opening the card moves the rows below it with their layout: a row that went straight there would have been
            // armed again, which takes it off the move.
            if (blockAds.IsExpanded)
            {
                blockAds.IsExpanded = false;
                HeadlessTestHelpers.Render(3);
                await Task.Delay(400);
                HeadlessTestHelpers.Render(3);
            }
            double[] before = below.Select(row => row.Bounds.Y).ToArray();
            blockAds.IsExpanded = true;
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(
                    below.Select(row => row.Bounds.Y).Zip(before, (now, then) => now > then),
                    Is.All.True,
                    "The card did not push the rows below it down."
                );
                Assert.That(
                    below.Where(ImplicitMotion.IsActive),
                    Is.EquivalentTo(below),
                    "A row below the card jumped to its new place."
                );
            });

            frame.Navigate(typeof(KeyMapSettingsPage), model.KeyMap, new FASuppressNavigationTransitionInfo());
            HeadlessTestHelpers.Render(3);
            var groups = (ItemsControl)
                ((Control)frame.Content!)
                    .GetVisualDescendants()
                    .OfType<ScrollViewer>()
                    .First(viewer => viewer.Content is ItemsControl)
                    .Content!;
            Control[] containers = groups.GetRealizedContainers().ToArray();
            Assert.That(containers, Is.Not.Empty);
            await UntilMoving(containers);
        }
        finally
        {
            dialog.Close();
        }

        static Task UntilMoving(Control[] controls)
        {
            // The style has to reach every row, whatever its type: a type selector alone matches no subclass.
            Assert.That(controls.Select(ImplicitMotion.GetAnimatesOffset), Is.All.True);
            return HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return controls.All(ImplicitMotion.IsActive);
                },
                message: "What is below the card did not start moving with its layout."
            );
        }
    }

    [AvaloniaTest]
    [TestCase(480, false)]
    [TestCase(800, true)]
    public async Task Settings_screens_keep_grouped_rows_usable_when_expanded(int width, bool light)
    {
        await TestReset.ResetShellAsync();
        using var model = TestShell.MainViewModel.CreateSettingsDialog();
        var dialog = HeadlessAppWindow.Create(() => new SettingsDialog());
        dialog.DataContext = model;
        dialog.Width = width;
        dialog.Height = 760;
        dialog.RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark;
        try
        {
            model.GoToBrowserSettingsPage();
            dialog.Show();
            HeadlessTestHelpers.Render(3);
            var nav = dialog.FindControl<FANavigationView>("nav")!;
            nav.IsPaneOpen = false;
            var frame = dialog.FindControl<FAFrame>("frame")!;
            foreach (
                (Type type, object context) in new (Type, object)[]
                {
                    (typeof(ExtensionsSettingsPage), model.ExtensionsPage),
                    (typeof(KeyMapSettingsPage), model.KeyMap),
                    (typeof(AiAgentSettingsPage), model.AiAgent),
                    (typeof(InformationPage), model.Information),
                }
            )
            {
                frame.Navigate(type, context, new FASuppressNavigationTransitionInfo());
                HeadlessTestHelpers.Render(3);
                var page = (Control)frame.Content!;
                OptionsDisplayItem[] expandable = page.GetVisualDescendants()
                    .OfType<OptionsDisplayItem>()
                    .Where(x => x.Expands && x.IsEffectivelyVisible)
                    .ToArray();
                Assert.That(expandable, Is.Not.Empty, type.Name);
                foreach (OptionsDisplayItem row in type == typeof(KeyMapSettingsPage) ? expandable.Take(1) : expandable)
                {
                    row.ContentTransition = null;
                    row.IsExpanded = true;
                }
                HeadlessTestHelpers.Render(3);
                foreach (OptionsDisplayItem row in page.GetVisualDescendants().OfType<OptionsDisplayItem>())
                    Assert.That(
                        row.BorderThickness,
                        Is.EqualTo(default(Thickness)),
                        $"Individual frame remains: {row.Header}"
                    );
                Capture(dialog, $"{type.Name}-{width}-{light}");

                if (type == typeof(KeyMapSettingsPage))
                {
                    Button button = page.GetVisualDescendants()
                        .OfType<Button>()
                        .First(button => button.Name == "AssignShortcutButton" && button.IsEffectivelyVisible);
                    button.Focus(NavigationMethod.Tab);
                    HeadlessTestHelpers.Render();
                    Point point = button
                        .TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), dialog)!
                        .Value;
                    dialog.MouseDown(point, MouseButton.Left);
                    dialog.MouseUp(point, MouseButton.Left);
                    HeadlessTestHelpers.Render();
                    Assert.That(dialog.GetVisualDescendants().OfType<FAPickerFlyoutPresenter>(), Is.Not.Empty);
                    dialog.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                    dialog.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                }
                if (type == typeof(AiAgentSettingsPage))
                {
                    foreach (OptionsDisplayItem row in page.GetVisualDescendants().OfType<OptionsDisplayItem>())
                    {
                        if (!row.IsEffectivelyVisible || row.ActionButton is not { } button)
                            continue;

                        Point point = button.TranslatePoint(default, row)!.Value;
                        Assert.That(
                            point.X + button.Bounds.Width,
                            Is.LessThanOrEqualTo(row.Bounds.Width + 0.001),
                            row.Header?.ToString()
                        );
                    }
                    var advanced = page.FindControl<ToggleButton>("InstallAdvanced")!;
                    advanced.IsChecked = true;
                    HeadlessTestHelpers.Render(3);
                    foreach (TextBox box in page.FindControl<Grid>("InstallAdvancedFields")!.Children.OfType<TextBox>())
                    {
                        if (box.IsVisible)
                            Assert.That(
                                box.Bounds.Width,
                                Is.GreaterThan(120),
                                $"{AutomationProperties.GetName(box)} at {width}"
                            );
                    }
                    advanced.BringIntoView();
                    HeadlessTestHelpers.Render();
                    Capture(dialog, $"agent-details-{width}-{light}");
                }
            }
        }
        finally
        {
            dialog.Close();
        }
    }

    [AvaloniaTest]
    public async Task Generated_extension_settings_share_frames_without_reordering_fields()
    {
        await TestReset.ResetShellAsync();
        var extension = new SampleExtension();
        var provider = new ExtensionProvider(TestShell.Configuration.ExtensionConfig);
        provider.AddExtensions(901, TestShell.MainViewModel.ExtensionProvider.GetExtensions<PropertyEditorExtension>());
        provider.AddExtensions(902, [extension]);
        var model = new AnExtensionSettingsPageViewModel(extension, provider, TestShell.MainViewModel.AppServices);
        using var listModel = new ExtensionsSettingsPageViewModel(provider, TestShell.MainViewModel.AppServices);
        var page = new AnExtensionSettingsPage { DataContext = model };
        var window = new Window
        {
            Content = page,
            Width = 480,
            Height = 650,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            Assert.That(model.Properties.OfType<PropertyEditorGroupContext>().Count(), Is.EqualTo(2));
            OptionsDisplayItem[] rows = page.GetVisualDescendants().OfType<OptionsDisplayItem>().ToArray();
            Assert.That(rows, Has.Length.EqualTo(3));
            Assert.That(rows.Select(x => x.Header), Is.EqualTo(new[] { "General", "FirstPath", "SecondPath" }));
            foreach (OptionsDisplayItem row in rows)
            {
                Border root = row.GetVisualDescendants().OfType<Border>().First(x => x.Name == "LayoutRoot");
                Assert.That(root.BorderThickness, Is.EqualTo(default(Thickness)), row.Header?.ToString());
            }
            TextBox input = rows[0].GetVisualDescendants().OfType<TextBox>().First();
            input.Focus();
            input.Text = "changed";
            rows[1].GetVisualDescendants().OfType<TextBox>().First().Focus();
            HeadlessTestHelpers.Render();
            Assert.That(extension.Settings.General.Value, Is.EqualTo("changed"));
            Capture(window, "extension-properties");

            var list = new ExtensionsSettingsPage { DataContext = listModel };
            window.Content = list;
            HeadlessTestHelpers.Render(3);
            OptionsDisplayItem expanded = list.GetVisualDescendants()
                .OfType<OptionsDisplayItem>()
                .Single(x => x.Expands);
            expanded.ContentTransition = null;
            expanded.IsExpanded = true;
            HeadlessTestHelpers.Render();
            OptionsDisplayItem generated = list.GetVisualDescendants()
                .OfType<OptionsDisplayItem>()
                .Single(x => Equals(x.Header, extension.DisplayName));
            Assert.That(generated.BorderThickness, Is.EqualTo(default(Thickness)));
            Capture(window, "extension-list");
        }
        finally
        {
            page.DataContext = null;
            window.Close();
            foreach (var context in model.Properties)
                context?.Dispose();
        }
    }

    [AvaloniaTest]
    public void GroupedItemsMarkFirstAndLastForOuterCornerRounding()
    {
        var first = new OptionsDisplayItem { Header = "First" };
        var middle = new OptionsDisplayItem { Header = "Middle" };
        var last = new OptionsDisplayItem { Header = "Last" };
        var panel = new OptionsGroupPanel { Children = { first, middle, last } };
        var group = new Border { Classes = { "options-group" }, Child = panel };
        var window = new Window
        {
            Width = 600,
            Height = 400,
            Content = group,
        };
        window.Show();
        try
        {
            HeadlessTestHelpers.Render(2);
            Assert.Multiple(() =>
            {
                Assert.That(OptionsGroupPanel.GetIsFirstInGroup(first), Is.True);
                Assert.That(OptionsGroupPanel.GetIsLastInGroup(first), Is.False);
                Assert.That(OptionsGroupPanel.GetIsFirstInGroup(middle), Is.False);
                Assert.That(OptionsGroupPanel.GetIsLastInGroup(middle), Is.False);
                Assert.That(OptionsGroupPanel.GetIsFirstInGroup(last), Is.False);
                Assert.That(OptionsGroupPanel.GetIsLastInGroup(last), Is.True);
                Border firstRoot = first.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "LayoutRoot");
                Border middleRoot = middle.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "LayoutRoot");
                Border lastRoot = last.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "LayoutRoot");
                Assert.That(firstRoot.CornerRadius.TopLeft, Is.GreaterThan(0));
                Assert.That(firstRoot.CornerRadius.BottomLeft, Is.EqualTo(0));
                Assert.That(middleRoot.CornerRadius, Is.EqualTo(default(CornerRadius)));
                Assert.That(lastRoot.CornerRadius.TopLeft, Is.EqualTo(0));
                Assert.That(lastRoot.CornerRadius.BottomLeft, Is.GreaterThan(0));
            });
        }
        finally
        {
            window.Close();
        }
    }

    private static void Capture(Window window, string name)
    {
        if (Environment.GetEnvironmentVariable("BEUTL_SETTINGS_GROUP_CAPTURE") is not { Length: > 0 } directory)
            return;
        Directory.CreateDirectory(directory);
        using var image = window.CaptureRenderedFrame();
        image?.Save(Path.Combine(directory, $"{name}.png"), PngBitmapEncoderOptions.Default);
    }

    private sealed class SampleExtension : Extension
    {
        public override string DisplayName => "Sample settings";
        public override SampleSettings Settings { get; } = new();
    }

    public sealed class SampleSettings : ExtensionSettings
    {
        public SampleSettings() => ScanProperties<SampleSettings>();

        public IProperty<string> General { get; } = new ValueOnlyProperty<string>("initial");

        [Display(GroupName = "Paths")]
        public IProperty<string> FirstPath { get; } = new ValueOnlyProperty<string>("first");

        [Display(GroupName = "Paths")]
        public IProperty<string> SecondPath { get; } = new ValueOnlyProperty<string>("second");
    }
}
