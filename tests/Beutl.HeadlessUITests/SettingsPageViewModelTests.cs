using System.Globalization;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Language;
using Beutl.Media.Proxy;
using Beutl.Pages.SettingsPages;
using Beutl.Testing.Headless;
using Beutl.ViewModels.SettingsPages;
using FluentAvalonia.UI.Controls;
using Moq;

namespace Beutl.HeadlessUITests;

[TestFixture]
[NonParallelizable] // uses the shared test app configuration
public sealed class SettingsPageViewModelTests
{
    // At the cap, an over-cap input raises no change notification, so the view model must re-sync the
    // bound value itself.
    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public void Over_cap_input_re_syncs_the_textbox_to_the_clamped_value(bool atCap)
    {
        TestGpu.RequireAnyDevice();

        ProxyStoreConfig config = TestShell.Configuration.ProxyStoreConfig;
        long priorBytes = config.MaxTotalBytes.Value;
        string? priorGpu = TestShell.Configuration.GraphicsConfig.SelectedGpuName.Value;
        config.MaxTotalBytes.Value = atCap ? ProxyStoreConfig.MaxTotalBytesLimit : ProxyStoreConfig.MinTotalBytes;

        try
        {
            using var viewModel = new PerformanceSettingsPageViewModel(TestShell.Configuration);

            viewModel.ProxyStoreMaxTotalGiB.Value = 1000d;

            Assert.Multiple(() =>
            {
                Assert.That(viewModel.ProxyStoreMaxTotalGiB.Value, Is.EqualTo(500d), "TextBox must re-sync to the clamped value.");
                Assert.That(config.MaxTotalBytes.Value, Is.EqualTo(ProxyStoreConfig.MaxTotalBytesLimit));
            });
        }
        finally
        {
            config.MaxTotalBytes.Value = priorBytes;
            TestShell.Configuration.GraphicsConfig.SelectedGpuName.Value = priorGpu;
        }
    }

    [AvaloniaTest]
    public void Timeline_and_property_controls_write_editor_config()
    {
        var configuration = new GlobalConfiguration();
        EditorConfig config = configuration.EditorConfig;
        using var viewModel = new EditorSettingsPageViewModel(configuration);
        var page = new EditorSettingsPage { DataContext = viewModel };
        using var host = new ControlHost(page, 900, 700);

        CheckToggle(page, SettingsStrings.AutoAdjustSceneDuration, config.AutoAdjustSceneDuration);
        CheckToggle(page, SettingsStrings.SwapTimelineScrollDirection, config.SwapTimelineScrollDirection);
        CheckToggle(page, SettingsStrings.SeekOnTimelineClick, config.SeekOnTimelineClick);
        CheckToggle(page, SettingsStrings.ClampResizeToOriginalLength, config.ClampResizeToOriginalLength);
        CheckToggle(page, SettingsStrings.ShowTimelineThumbnailsByDefault, config.ShowTimelineThumbnailsByDefault);
        CheckToggle(page, SettingsStrings.EnablePointerLockInProperty, config.EnablePointerLockInProperty);

        var autoScroll = Input<ComboBox>(page, SettingsStrings.TimelineAutoScrollMode);
        Assert.That(autoScroll.SelectedIndex, Is.EqualTo((int)config.TimelineAutoScrollMode.Value));
        autoScroll.SelectedIndex = (int)TimelineAutoScrollMode.AlwaysFollow;
        Assert.That(config.TimelineAutoScrollMode.Value, Is.EqualTo(TimelineAutoScrollMode.AlwaysFollow));
        autoScroll.SelectedIndex = -1;
        Assert.That(config.TimelineAutoScrollMode.Value, Is.EqualTo(TimelineAutoScrollMode.AlwaysFollow),
            "No selection writes nothing.");

        var clipping = Input<NumericUpDown>(page, SettingsStrings.ClippingMarkThreshold);
        Assert.That(clipping.Value, Is.EqualTo(1));
        clipping.Value = 2.5m;
        Assert.That(config.ClippingMarkThreshold.Value, Is.EqualTo(2.5f));

        var layerSize = Input<ComboBox>(page, SettingsStrings.TimelineLayerSize);
        TimelineLayerSize[] sizes = [TimelineLayerSize.Small, TimelineLayerSize.Medium, TimelineLayerSize.Large];
        Assert.That(layerSize.SelectedIndex, Is.EqualTo(Array.IndexOf(sizes, config.TimelineLayerSize.Value)));
        for (int index = sizes.Length - 1; index >= 0; index--)
        {
            layerSize.SelectedIndex = index;
            Assert.That(config.TimelineLayerSize.Value, Is.EqualTo(sizes[index]));
        }
    }

    // The folder for new projects is typed or chosen with the button in the box, and blank for the location used last. The
    // row says when the folder is not there.
    [AvaloniaTest]
    public async Task The_default_project_location_is_typed_or_chosen_and_its_row_says_when_it_is_missing()
    {
        string work = Directory.CreateTempSubdirectory("beutl-default-location-").FullName;
        string projects = Directory.CreateDirectory(Path.Combine(work, "My Projects")).FullName;
        string missing = Path.Combine(work, "Gone");
        var configuration = new GlobalConfiguration();
        IProperty<string?> setting = configuration.EditorConfig.DefaultProjectDirectory;
        using var viewModel = new EditorSettingsPageViewModel(configuration);
        var page = new EditorSettingsPage { DataContext = viewModel };
        var window = new Window { Content = page, Width = 900, Height = 700, RequestedThemeVariant = ThemeVariant.Dark };
        var folder = new Mock<IStorageFolder>();
        folder.SetupGet(x => x.Path).Returns(new Uri(projects));
        IReadOnlyList<IStorageFolder> picked = [];
        int picks = 0;
        var storage = new Mock<IStorageProvider>(MockBehavior.Strict);
        storage.Setup(x => x.OpenFolderPickerAsync(It.IsAny<FolderPickerOpenOptions>())).ReturnsAsync(() =>
        {
            picks++;
            return picked;
        });
        storage.Setup(x => x.TryGetFolderFromPathAsync(It.IsAny<Uri>())).ReturnsAsync(folder.Object);
        TestStorageProviderFactory.SetProvider(window, storage.Object);
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            OptionsDisplayItem row = page.GetVisualDescendants().OfType<OptionsDisplayItem>()
                .Single(x => Equals(x.Header, SettingsStrings.DefaultProjectDirectory));
            var box = (TextBox)row.ActionButton!;
            var browse = (Button)box.InnerRightContent!;
            var notFound = (TextBlock)row.DescriptionLine!;
            // The row's end, so that a line added to it is seen too.
            page.GetVisualDescendants().OfType<ScrollViewer>().First().ScrollToEnd();
            HeadlessTestHelpers.Render(3);
            HeadlessCapture.SaveIfRequested(window, nameof(SettingsPageViewModelTests), "default-location-blank");
            Assert.Multiple(() =>
            {
                Assert.That(box.Text, Is.Null.Or.Empty);
                Assert.That(box.PlaceholderText, Is.EqualTo(SettingsStrings.DefaultProjectDirectory_LastUsed));
                Assert.That(notFound.IsEffectivelyVisible, Is.False);
            });

            await BrowseAsync();
            Assert.That(setting.Value, Is.Null, "Leaving the picker without a folder changes nothing.");

            picked = [folder.Object];
            await BrowseAsync();
            Assert.Multiple(() =>
            {
                Assert.That(setting.Value, Is.EqualTo(projects));
                Assert.That(box.Text, Is.EqualTo(projects));
            });
            HeadlessTestHelpers.Render(3);
            HeadlessCapture.SaveIfRequested(window, nameof(SettingsPageViewModelTests), "default-location-chosen");

            await BrowseAsync();
            storage.Verify(x => x.OpenFolderPickerAsync(
                    It.Is<FolderPickerOpenOptions>(options => options.SuggestedStartLocation == folder.Object)),
                Times.Once, "The picker starts in the folder chosen before.");

            box.Text = $" {missing} ";
            Assert.That(setting.Value, Is.EqualTo(missing));
            await HeadlessTestHelpers.WaitUntilAsync(() => notFound.IsEffectivelyVisible);
            HeadlessTestHelpers.Render(3);
            HeadlessCapture.SaveIfRequested(window, nameof(SettingsPageViewModelTests), "default-location-missing");

            box.Text = projects;
            await HeadlessTestHelpers.WaitUntilAsync(() => !notFound.IsEffectivelyVisible);

            // Not a full path, so it names no folder, although one is there from where the process runs.
            box.Text = ".";
            await HeadlessTestHelpers.WaitUntilAsync(() => notFound.IsEffectivelyVisible);

            box.Text = "  ";
            Assert.That(setting.Value, Is.Null);
            await HeadlessTestHelpers.WaitUntilAsync(() => !notFound.IsEffectivelyVisible);

            async Task BrowseAsync()
            {
                int before = picks;
                browse.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await HeadlessTestHelpers.WaitUntilAsync(() => picks > before);
                HeadlessTestHelpers.Settle();
            }
        }
        finally
        {
            window.Close();
            Directory.Delete(work, recursive: true);
        }
    }

    [AvaloniaTest]
    public void Idle_unload_controls_write_editor_config()
    {
        var configuration = new GlobalConfiguration();
        EditorConfig config = configuration.EditorConfig;
        using var viewModel = new EditorSettingsPageViewModel(configuration);
        var page = new EditorSettingsPage { DataContext = viewModel };
        var window = new Window { Content = page, Width = 900, Height = 700, RequestedThemeVariant = ThemeVariant.Dark };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            var timeout = Input<NumericUpDown>(page, SettingsStrings.IdleUnloadTimeoutMinutes);
            timeout.BringIntoView();
            HeadlessTestHelpers.Render(3);
            HeadlessCapture.SaveIfRequested(window, nameof(SettingsPageViewModelTests), "idle-unload");
            OptionsDisplayItem timeoutRow = page.GetVisualDescendants().OfType<OptionsDisplayItem>()
                .Single(row => Equals(row.Header, SettingsStrings.IdleUnloadTimeoutMinutes));

            Assert.Multiple(() =>
            {
                Assert.That(Input<ToggleSwitch>(page, SettingsStrings.AutoUnloadIdleProject).IsChecked, Is.True);
                Assert.That(timeout.Value, Is.EqualTo(10m));
                Assert.That(timeout.Minimum, Is.EqualTo(1m));
                Assert.That(timeoutRow.IsEnabled, Is.True);
            });

            timeout.Value = 25m;
            Assert.That(config.IdleUnloadTimeoutMinutes.Value, Is.EqualTo(25));
            viewModel.IdleUnloadTimeoutMinutes.Value = 0;
            Assert.That(config.IdleUnloadTimeoutMinutes.Value, Is.EqualTo(1), "The timeout is at least a minute.");

            CheckToggle(page, SettingsStrings.AutoUnloadIdleProject, config.AutoUnloadIdleProject);
            HeadlessTestHelpers.Render(1);
            Assert.That(timeoutRow.IsEnabled, Is.False, "The timeout does nothing while unloading is off.");
        }
        finally
        {
            window.Close();
        }
    }

    // The tone mapping list starts with Auto, then lists the modes as before Auto existed. It shows the mode the settings
    // hold and writes the one picked, although the list's order differs from the modes' numbers.
    [AvaloniaTest]
    public void The_tone_mapping_list_starts_with_auto()
    {
        EditorConfig config = TestShell.Configuration.EditorConfig;
        UIToneMappingOperator prior = config.ToneMappingMode.Value;
        config.ToneMappingMode.Value = UIToneMappingOperator.Auto;
        using var viewModel = new PreviewSettingsPageViewModel(config);
        var page = new PreviewSettingsPage { DataContext = viewModel };
        var window = new Window { Content = page, Width = 900, Height = 700, RequestedThemeVariant = ThemeVariant.Dark };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            OptionsDisplayItem row = page.GetVisualDescendants().OfType<OptionsDisplayItem>()
                .Single(x => Equals(x.Header, SettingsStrings.ToneMappingMode));
            row.BringIntoView();
            HeadlessTestHelpers.Render(3);
            var comboBox = (ComboBox)row.ActionButton!;

            Assert.That(comboBox.Items.Cast<ComboBoxItem>().Select(x => x.Content), Is.EqualTo(new object[]
            {
                SettingsStrings.ToneMappingMode_Auto,
                SettingsStrings.ToneMappingMode_None,
                SettingsStrings.ToneMappingMode_Reinhard,
                SettingsStrings.ToneMappingMode_ACES,
                SettingsStrings.ToneMappingMode_Hable,
                SettingsStrings.ToneMappingMode_FitToDisplay
            }));
            Assert.That(comboBox.SelectedIndex, Is.Zero);

            config.ToneMappingMode.Value = UIToneMappingOperator.None;
            HeadlessTestHelpers.Render(1);
            Assert.That(comboBox.SelectedIndex, Is.EqualTo(1));

            UIToneMappingOperator[] listed =
            [
                UIToneMappingOperator.Auto, UIToneMappingOperator.None, UIToneMappingOperator.Reinhard,
                UIToneMappingOperator.ACES, UIToneMappingOperator.Hable, UIToneMappingOperator.FitToDisplay
            ];
            for (int index = listed.Length - 1; index >= 0; index--)
            {
                comboBox.SelectedIndex = index;
                Assert.That(config.ToneMappingMode.Value, Is.EqualTo(listed[index]));
            }

            comboBox.SelectedIndex = -1;
            Assert.That(config.ToneMappingMode.Value, Is.EqualTo(UIToneMappingOperator.Auto), "No selection writes nothing.");
            comboBox.SelectedIndex = 0;
            Assert.That(config.ToneMappingMode.Value, Is.EqualTo(UIToneMappingOperator.Auto));
            HeadlessTestHelpers.Render(3);
            HeadlessCapture.SaveIfRequested(window, nameof(SettingsPageViewModelTests), "tone-mapping");
            comboBox.IsDropDownOpen = true;
            HeadlessTestHelpers.Render(3);
            HeadlessCapture.SaveIfRequested(window, nameof(SettingsPageViewModelTests), "tone-mapping-list");
            comboBox.IsDropDownOpen = false;
        }
        finally
        {
            window.Close();
            config.ToneMappingMode.Value = prior;
        }
    }

    [AvaloniaTest]
    public void Preview_source_hdr_and_exposure_controls_write_editor_config()
    {
        var config = new EditorConfig();
        using var viewModel = new PreviewSettingsPageViewModel(config);
        var page = new PreviewSettingsPage { DataContext = viewModel };
        using var host = new ControlHost(page);

        CheckToggle(page, SettingsStrings.UseHdrPreview, config.UseHdrPreview);
        var source = Input<ComboBox>(page, Strings.PreviewSource);
        Assert.That(source.SelectedIndex, Is.EqualTo((int)PreviewSourceMode.PreferProxy));
        source.SelectedIndex = (int)PreviewSourceMode.ForceOriginal;
        Assert.That(config.PreviewSourceMode.Value, Is.EqualTo(PreviewSourceMode.ForceOriginal));

        Slider exposure = Input<StackPanel>(page, SettingsStrings.ToneMappingExposure).Children.OfType<Slider>().Single();
        Assert.That(exposure.Value, Is.EqualTo(config.ToneMappingExposure.Value));
        exposure.Value = 1.5;
        Assert.That(config.ToneMappingExposure.Value, Is.EqualTo(1.5f));
    }

    [AvaloniaTest]
    public void Performance_controls_write_graphics_cache_and_proxy_config()
    {
        TestGpu.RequireAnyDevice();

        var configuration = new GlobalConfiguration();
        EditorConfig cache = configuration.EditorConfig;
        ProxyStoreConfig proxies = configuration.ProxyStoreConfig;
        using var viewModel = new PerformanceSettingsPageViewModel(configuration);
        var page = new PerformanceSettingsPage { DataContext = viewModel };
        using var host = new ControlHost(page);

        var gpu = Input<ComboBox>(page, SettingsStrings.SelectedGpu);
        Assert.That(gpu.SelectedIndex, Is.Zero);
        gpu.SelectedIndex = 1;
        Assert.That(configuration.GraphicsConfig.SelectedGpuName.Value, Is.EqualTo(((GpuItem)gpu.Items[1]!).Name));
        gpu.SelectedIndex = 0;
        Assert.That(configuration.GraphicsConfig.SelectedGpuName.Value, Is.Null);

        CheckToggle(page, Strings.RenderSkippedParts, cache.RenderSkippedParts);
        CheckToggle(page, SettingsStrings.EnableFrameCache, cache.IsFrameCacheEnabled);
        CheckToggle(page, SettingsStrings.EnableNodeCache, cache.IsNodeCacheEnabled);
        Input<TextBox>(page, SettingsStrings.FrameCacheMaxSize).Text = "128";
        Input<ComboBox>(page, SettingsStrings.FrameCacheScale).SelectedIndex = (int)FrameCacheConfigScale.Half;
        Input<ComboBox>(page, SettingsStrings.FrameCacheColorType).SelectedIndex = (int)FrameCacheConfigColorType.YUV;
        Input<ComboBox>(page, SettingsStrings.FrameCacheScale).SelectedIndex = -1;
        Input<ComboBox>(page, SettingsStrings.FrameCacheColorType).SelectedIndex = -1;

        string proxyPath = Path.Combine(Path.GetTempPath(), "beutl-test-proxies");
        Input<TextBox>(page, SettingsStrings.ProxyStoreRootPath).Text = proxyPath;
        Input<TextBox>(page, SettingsStrings.ProxyStoreMaxTotalGiB).Text = "20";
        Input<ComboBox>(page, SettingsStrings.ProxyDefaultPreset).SelectedItem = ProxyPreset.Eighth;

        Assert.Multiple(() =>
        {
            Assert.That(cache.FrameCacheMaxSize.Value, Is.EqualTo(128));
            Assert.That(cache.FrameCacheScale.Value, Is.EqualTo(FrameCacheConfigScale.Half));
            Assert.That(cache.FrameCacheColorType.Value, Is.EqualTo(FrameCacheConfigColorType.YUV));
            Assert.That(proxies.StoreRootPath.Value, Is.EqualTo(proxyPath));
            Assert.That(proxies.MaxTotalBytes.Value, Is.EqualTo(20L * 1024 * 1024 * 1024));
            Assert.That(proxies.DefaultPreset.Value, Is.EqualTo((int)ProxyPreset.Eighth));
        });
    }

    // Whatever is typed into the Maximum store size box, once Enter is pressed or the box is left, a number the setting
    // accepts stays as typed and any other text is set back to what the setting holds, without a validation error. The
    // binding keeps following the setting afterwards.
    [AvaloniaTest]
    public void Proxy_max_total_gib_box_resyncs_text_on_confirm_or_blur_for_all_inputs(
        [Values("en-US", "de-DE")] string cultureName,
        [Values("LostFocus", "Enter", "EnterThenLostFocus")] string trigger)
    {
        TestGpu.RequireAnyDevice();

        CultureInfo previousCulture = CultureInfo.CurrentCulture;
        CultureInfo culture = CultureInfo.GetCultureInfo(cultureName);
        CultureInfo.CurrentCulture = culture;
        try
        {
            var configuration = new GlobalConfiguration();
            ProxyStoreConfig proxies = configuration.ProxyStoreConfig;
            using var viewModel = new PerformanceSettingsPageViewModel(configuration);
            var page = new PerformanceSettingsPage { DataContext = viewModel };
            var window = new Window { Content = page, Width = 900, Height = 700, RequestedThemeVariant = ThemeVariant.Dark };
            using var host = new ControlHost(window);
            HeadlessTestHelpers.Render(3);

            var box = Input<TextBox>(page, SettingsStrings.ProxyStoreMaxTotalGiB);
            var otherBox = Input<TextBox>(page, SettingsStrings.ProxyStoreRootPath);
            page.GetVisualDescendants().OfType<ScrollViewer>().First().ScrollToEnd();
            HeadlessTestHelpers.Render(3);
            if (cultureName == "en-US" && trigger == "LostFocus")
                HeadlessCapture.SaveIfRequested(window, nameof(SettingsPageViewModelTests), "performance-proxy-max-size");

            const long GiB = 1024L * 1024 * 1024;
            NumberFormatInfo format = culture.NumberFormat;

            // What is typed, the bytes the setting holds then and the text the box shows then; null is the start size.
            var cases = new List<(string Input, long? Bytes, string? Text)>();

            // The setting takes these, so they stay as typed. Most of them are not a whole number of bytes in GiB.
            foreach (double gib in new[] { 5, 7.7, 12.3, 12.5, 20, 33.3, 100.1, 499.99, 500 })
            {
                string typed = gib.ToString(culture);
                cases.Add((typed, (long)Math.Round(gib * GiB), typed));
            }

            // The rest is set back to the size the setting holds then, in GiB.
            foreach ((string input, long? heldGiB) in new (string, long?)[]
            {
                ("99999999", 500),
                (500.5.ToString(culture), 500),
                ("501", 500),
                (4.9.ToString(culture), 5),
                ("1", 5),
                ("0", 5),
                ("-10", 5),
                ("", null),
                ("   ", null),
                ("abc", null),
                ("Infinity", null),
                // The group separator is not read as the decimal point, so only the "0" before it was taken.
                ($"0{format.NumberGroupSeparator}5", 5),
                (format.NaNSymbol, 50),
                (format.PositiveInfinitySymbol, 500),
                (format.NegativeInfinitySymbol, 5),
            })
            {
                cases.Add((input, heldGiB * GiB, heldGiB?.ToString(culture)));
            }

            foreach (long startGiB in new long[] { 5, 12, 500 })
            {
                foreach ((string input, long? bytes, string? text) in cases)
                {
                    proxies.MaxTotalBytes.Value = startGiB * GiB;
                    HeadlessTestHelpers.Settle();

                    string combo = $"culture={cultureName} start={startGiB}GiB input=\"{input}\" trigger={trigger}";
                    TypeIntoBox(window, box, input, combo);
                    Confirm(window, otherBox, trigger);

                    long expectedBytes = bytes ?? startGiB * GiB;
                    Assert.Multiple(() =>
                    {
                        Assert.That(proxies.MaxTotalBytes.Value, Is.EqualTo(expectedBytes), combo);
                        Assert.That(viewModel.ProxyStoreMaxTotalGiB.Value, Is.EqualTo((double)expectedBytes / GiB), combo);
                        Assert.That(box.Text, Is.EqualTo(text ?? startGiB.ToString(culture)), combo);
                        Assert.That(DataValidationErrors.GetHasErrors(box), Is.False, combo);
                    });

                    // A change from outside still reaches the box, also back to the start size.
                    long externalGiB = startGiB == 500 ? 100 : startGiB;
                    proxies.MaxTotalBytes.Value = externalGiB * GiB;
                    HeadlessTestHelpers.Settle();
                    Assert.That(box.Text, Is.EqualTo(externalGiB.ToString(culture)),
                        $"External config update did not reach TextBox ({combo}).");
                }
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
    }

    [AvaloniaTest]
    public void Proxy_max_total_gib_box_allows_mid_typing_sequential_edits_and_null_datacontext()
    {
        TestGpu.RequireAnyDevice();

        var configuration = new GlobalConfiguration();
        ProxyStoreConfig proxies = configuration.ProxyStoreConfig;
        proxies.MaxTotalBytes.Value = ProxyStoreConfig.MinTotalBytes;
        using var viewModel = new PerformanceSettingsPageViewModel(configuration);
        var page = new PerformanceSettingsPage { DataContext = viewModel };
        var window = new Window { Content = page, Width = 900, Height = 700, RequestedThemeVariant = ThemeVariant.Dark };
        using var host = new ControlHost(window);
        HeadlessTestHelpers.Render(3);

        var box = Input<TextBox>(page, SettingsStrings.ProxyStoreMaxTotalGiB);
        var otherBox = Input<TextBox>(page, SettingsStrings.ProxyStoreRootPath);
        CultureInfo culture = CultureInfo.CurrentCulture;
        string decimalSep = culture.NumberFormat.NumberDecimalSeparator;

        // Mid-typing "1" -> "10" -> "100" from any start value (and clearing or typing a trailing decimal point)
        // must not be overwritten on every keystroke before confirmation or blur.
        foreach (long startBytes in new[]
        {
            ProxyStoreConfig.MinTotalBytes,
            12L * 1024 * 1024 * 1024,
            ProxyStoreConfig.DefaultTotalBytes,
            ProxyStoreConfig.MaxTotalBytesLimit,
        })
        {
            proxies.MaxTotalBytes.Value = startBytes;
            HeadlessTestHelpers.Settle();
            TypeIntoBox(window, box, "", $"clear from {startBytes}");
            Assert.That(box.Text, Is.EqualTo(""), "Clearing the box must stay empty while focused.");

            window.KeyTextInput("1");
            HeadlessTestHelpers.Settle();
            Assert.That(box.Text, Is.EqualTo("1"), "First digit must stay while focused.");

            window.KeyTextInput("0");
            HeadlessTestHelpers.Settle();
            Assert.That(box.Text, Is.EqualTo("10"), "Second digit must stay while focused.");

            window.KeyTextInput("0");
            HeadlessTestHelpers.Settle();
            Assert.That(box.Text, Is.EqualTo("100"));
            Assert.That(proxies.MaxTotalBytes.Value, Is.EqualTo(100L * 1024 * 1024 * 1024));
            Confirm(window, otherBox, "LostFocus");
            Assert.That(box.Text, Is.EqualTo("100"));
        }

        proxies.MaxTotalBytes.Value = 12L * 1024 * 1024 * 1024;
        HeadlessTestHelpers.Settle();
        TypeIntoBox(window, box, "12" + decimalSep, "trailing decimal");
        Assert.That(box.Text, Is.EqualTo("12" + decimalSep), "Trailing decimal point must stay while focused.");
        window.KeyTextInput("3");
        HeadlessTestHelpers.Settle();
        Confirm(window, otherBox, "Enter");
        Assert.Multiple(() =>
        {
            Assert.That(proxies.MaxTotalBytes.Value, Is.EqualTo((long)Math.Round(12.3 * 1024d * 1024d * 1024d)));
            Assert.That(box.Text, Is.EqualTo(12.3.ToString(culture)));
        });

        // Sequential edits after clamp/reset: over cap -> blur -> valid edit -> over cap -> Enter -> external updates.
        proxies.MaxTotalBytes.Value = ProxyStoreConfig.MaxTotalBytesLimit;
        HeadlessTestHelpers.Settle();
        TypeIntoBox(window, box, "99999999", "over cap while focused");
        Assert.That(box.Text, Is.EqualTo("99999999"), "Over-cap text stays while still focused.");
        Confirm(window, otherBox, "LostFocus");
        Assert.Multiple(() =>
        {
            Assert.That(proxies.MaxTotalBytes.Value, Is.EqualTo(ProxyStoreConfig.MaxTotalBytesLimit));
            Assert.That(box.Text, Is.EqualTo("500"));
            Assert.That(DataValidationErrors.GetHasErrors(box), Is.False);
        });

        TypeIntoBox(window, box, "20", "valid edit after reset");
        Confirm(window, otherBox, "Enter");
        Assert.Multiple(() =>
        {
            Assert.That(proxies.MaxTotalBytes.Value, Is.EqualTo(20L * 1024 * 1024 * 1024));
            Assert.That(box.Text, Is.EqualTo("20"));
        });

        TypeIntoBox(window, box, "99999999", "over cap again");
        Confirm(window, otherBox, "Enter");
        Assert.Multiple(() =>
        {
            Assert.That(proxies.MaxTotalBytes.Value, Is.EqualTo(ProxyStoreConfig.MaxTotalBytesLimit));
            Assert.That(box.Text, Is.EqualTo("500"));
        });

        proxies.MaxTotalBytes.Value = 100L * 1024 * 1024 * 1024;
        HeadlessTestHelpers.Settle();
        Assert.That(box.Text, Is.EqualTo(100d.ToString(culture)));

        // Switching DataContext to null and confirming/blurring must not throw.
        Assert.That(box.Focus(), Is.True);
        HeadlessTestHelpers.Settle();
        page.DataContext = null;
        HeadlessTestHelpers.Settle();
        Assert.DoesNotThrow(() =>
        {
            Confirm(window, otherBox, "Enter");
            Confirm(window, otherBox, "LostFocus");
        });
    }

    // Opening the box's context menu is not leaving the box, so a cleared box can still be pasted into.
    [AvaloniaTest]
    public async Task Proxy_max_total_gib_box_context_menu_paste_works_after_clearing()
    {
        TestGpu.RequireAnyDevice();

        const long GiB = 1024L * 1024 * 1024;
        var configuration = new GlobalConfiguration();
        ProxyStoreConfig proxies = configuration.ProxyStoreConfig;
        proxies.MaxTotalBytes.Value = 60 * GiB;
        using var viewModel = new PerformanceSettingsPageViewModel(configuration);
        var page = new PerformanceSettingsPage { DataContext = viewModel };
        var window = new Window { Content = page, Width = 900, Height = 700, RequestedThemeVariant = ThemeVariant.Dark };
        using var host = new ControlHost(window);
        HeadlessTestHelpers.Render(3);

        var box = Input<TextBox>(page, SettingsStrings.ProxyStoreMaxTotalGiB);
        var otherBox = Input<TextBox>(page, SettingsStrings.ProxyStoreRootPath);
        page.GetVisualDescendants().OfType<ScrollViewer>().First().ScrollToEnd();
        HeadlessTestHelpers.Render(3);
        await window.Clipboard!.SetTextAsync("100");

        TypeIntoBox(window, box, "", "clear before right-click");
        FACommandBarFlyout menu = OpenContextMenu(box);
        Assert.That(menu.IsOpen, Is.True, "The context menu did not stay open.");
        Assert.That(box.Text, Is.Empty);

        FACommandBarButton paste = menu.SecondaryCommands.OfType<FACommandBarButton>()
            .Single(button => button.HotKey?.Key == Key.V);
        // The menu animates open, so wait until the item can be hit.
        await HeadlessTestHelpers.WaitUntilAsync(
            () =>
            {
                HeadlessTestHelpers.Render();
                return window.InputHitTest(HeadlessTestHelpers.Center(paste, window)) is Control hit
                    && (hit == paste || paste.IsVisualAncestorOf(hit));
            },
            message: "The Paste item never became clickable.");
        HeadlessTestHelpers.Click(paste);
        await HeadlessTestHelpers.WaitUntilAsync(() => box.Text == "100", message: "Paste did not write the box.");

        Confirm(window, otherBox, "LostFocus");
        Assert.Multiple(() =>
        {
            Assert.That(proxies.MaxTotalBytes.Value, Is.EqualTo(100 * GiB));
            Assert.That(box.Text, Is.EqualTo("100"));
            Assert.That(DataValidationErrors.GetHasErrors(box), Is.False);
        });
    }

    // However the context menu closes, leaving the box afterwards sets the text back. All text boxes share the menu,
    // and another box opening it must not have it closed either.
    [AvaloniaTest]
    public void Proxy_max_total_gib_box_resyncs_text_after_dismissing_context_menu_and_leaving()
    {
        TestGpu.RequireAnyDevice();

        const long GiB = 1024L * 1024 * 1024;
        var configuration = new GlobalConfiguration();
        ProxyStoreConfig proxies = configuration.ProxyStoreConfig;
        using var viewModel = new PerformanceSettingsPageViewModel(configuration);
        var page = new PerformanceSettingsPage { DataContext = viewModel };
        var window = new Window { Content = page, Width = 900, Height = 700, RequestedThemeVariant = ThemeVariant.Dark };
        using var host = new ControlHost(window);
        HeadlessTestHelpers.Render(3);

        var box = Input<TextBox>(page, SettingsStrings.ProxyStoreMaxTotalGiB);
        var otherBox = Input<TextBox>(page, SettingsStrings.ProxyStoreRootPath);
        page.GetVisualDescendants().OfType<ScrollViewer>().First().ScrollToEnd();
        HeadlessTestHelpers.Render(3);

        foreach ((string input, string reset) in new[] { ("", "60"), ("99999999", "500") })
        {
            foreach (string dismissal in new[] { "Escape", "click elsewhere", "the other box's menu" })
            {
                string combo = $"input=\"{input}\" dismissal={dismissal}";
                proxies.MaxTotalBytes.Value = 60 * GiB;
                HeadlessTestHelpers.Settle();
                TypeIntoBox(window, box, input, combo);

                TextBox clicked = dismissal == "the other box's menu" ? otherBox : box;
                FACommandBarFlyout menu = OpenContextMenu(clicked);
                Assert.That(menu.IsOpen, Is.True, $"The context menu did not stay open ({combo}).");
                Assert.That(menu.Target, Is.SameAs(clicked), combo);
                Assert.That(box.Text, Is.EqualTo(input), combo);

                if (dismissal == "click elsewhere")
                {
                    HeadlessTestHelpers.Click(otherBox, move: true);
                }
                else
                {
                    window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                    window.KeyReleaseQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                    HeadlessTestHelpers.Render();
                }

                Assert.That(menu.IsOpen, Is.False, $"The context menu did not close ({combo}).");

                Confirm(window, otherBox, "LostFocus");
                Assert.Multiple(() =>
                {
                    Assert.That(box.Text, Is.EqualTo(reset), combo);
                    Assert.That(DataValidationErrors.GetHasErrors(box), Is.False, combo);
                });
            }
        }
    }

    // Right-clicks the box and returns the menu it opens.
    private static FACommandBarFlyout OpenContextMenu(TextBox box)
    {
        HeadlessTestHelpers.Click(box, button: MouseButton.Right, move: true, ticks: 3);
        return (FACommandBarFlyout)box.ContextFlyout!;
    }

    private static void TypeIntoBox(Window window, TextBox box, string input, string context)
    {
        Assert.That(box.Focus(), Is.True, $"Could not focus box ({context}).");
        box.SelectAll();
        // The key and text events run the dispatcher's jobs themselves.
        window.KeyPressQwerty(PhysicalKey.Backspace, RawInputModifiers.None);
        window.KeyReleaseQwerty(PhysicalKey.Backspace, RawInputModifiers.None);
        foreach (char ch in input)
        {
            window.KeyTextInput(ch.ToString());
        }
    }

    private static void Confirm(Window window, Control otherControl, string trigger)
    {
        switch (trigger)
        {
            case "LostFocus":
                otherControl.Focus();
                HeadlessTestHelpers.Settle();
                break;
            case "Enter":
                window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                HeadlessTestHelpers.Settle();
                break;
            case "EnterThenLostFocus":
                window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                HeadlessTestHelpers.Settle();
                otherControl.Focus();
                HeadlessTestHelpers.Settle();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(trigger), trigger, null);
        }
    }

    [AvaloniaTest]
    public void Version_control_options_round_trip_through_their_page()
    {
        var config = new VersionControlConfig();
        using var viewModel = new VersionControlSettingsPageViewModel(config);
        var page = new VersionControlSettingsPage { DataContext = viewModel };
        using var host = new ControlHost(page);

        CheckToggle(page, SettingsStrings.VersionControl_EnableForNewProjects, config.EnableForNewProjects);
        CheckToggle(page, SettingsStrings.VersionControl_AutoCommitOnSave, config.AutoCommitOnSave);
        CheckToggle(page, SettingsStrings.VersionControl_AutoCommitOnClose, config.AutoCommitOnClose);
        CheckToggle(page, SettingsStrings.VersionControl_UseLfsWhenAvailable, config.UseLfsWhenAvailable);

        var gitPath = Input<TextBox>(page, SettingsStrings.VersionControl_GitExecutablePath);
        Assert.That(gitPath.Text, Is.Null.Or.Empty);
        gitPath.Text = " /opt/custom/git ";
        Assert.That(config.GitExecutablePath.Value, Is.EqualTo("/opt/custom/git"));
        gitPath.Text = "  ";
        Assert.That(config.GitExecutablePath.Value, Is.Null);
        Assert.That(viewModel.GitExecutablePath.Value, Is.Empty);

        var threshold = Input<NumericUpDown>(page, SettingsStrings.VersionControl_LargeMediaWarningThresholdMb);
        Assert.That(threshold.Value, Is.EqualTo(50));
        threshold.Value = 75;
        Assert.That(config.LargeMediaWarningThresholdMb.Value, Is.EqualTo(75));
        viewModel.LargeMediaWarningThresholdMb.Value = 0;
        Assert.That(config.LargeMediaWarningThresholdMb.Value, Is.EqualTo(1));
        Assert.That(threshold.Value, Is.EqualTo(1));
    }

    [AvaloniaTest]
    public void The_privacy_level_switches_every_part_that_sends_something()
    {
        var config = new TelemetryConfig();
        using var viewModel = new PrivacySettingsPageViewModel(config);
        var page = new PrivacySettingsPage { DataContext = viewModel };
        using var host = new ControlHost(page);
        var level = Input<ComboBox>(page, SettingsStrings.Telemetry_Level);
        Assert.Multiple(() =>
        {
            Assert.That(level.SelectedIndex, Is.EqualTo(-1));
            Assert.That(level.PlaceholderText, Is.EqualTo(SettingsStrings.SettingsScope_NotSet));
            Assert.That(Beutl.Services.Telemetry.IsConsentConfigured(config), Is.False, "To look at the page is no answer to the question at the start.");
        });

        Choose(TelemetryLevel.None, usage: false, logs: false);
        Choose(TelemetryLevel.UsageAndLogs, usage: true, logs: true);
        Assert.That(viewModel.Description.Value, Is.EqualTo(SettingsStrings.Telemetry_Level_UsageAndLogs_Description));
        Choose(TelemetryLevel.Usage, usage: true, logs: false);
        Assert.That(viewModel.Description.Value, Is.EqualTo(SettingsStrings.Telemetry_Level_Usage_Description));
        Choose(TelemetryLevel.None, usage: false, logs: false);
        Assert.That(viewModel.Description.Value, Is.Null);

        void Choose(TelemetryLevel chosen, bool usage, bool logs)
        {
            level.SelectedIndex = (int)chosen;
            Assert.Multiple(() =>
            {
                Assert.That(level.SelectedIndex, Is.EqualTo((int)chosen));
                Assert.That(config.Beutl_Application.Value, Is.EqualTo(usage));
                Assert.That(config.Beutl_PackageManagement.Value, Is.EqualTo(usage));
                Assert.That(config.Beutl_Api_Client.Value, Is.EqualTo(usage));
                Assert.That(config.Beutl_Logging.Value, Is.EqualTo(logs));
            });
        }
    }

    // An earlier version had a switch for each part.
    [AvaloniaTest]
    public void A_part_that_was_switched_off_stays_off_until_a_level_is_chosen()
    {
        var config = new TelemetryConfig
        {
            Beutl_Application = { Value = true },
            Beutl_PackageManagement = { Value = false },
            Beutl_Api_Client = { Value = false },
            Beutl_Logging = { Value = false },
        };
        using var viewModel = new PrivacySettingsPageViewModel(config);
        var page = new PrivacySettingsPage { DataContext = viewModel };
        using var host = new ControlHost(page);
        var level = Input<ComboBox>(page, SettingsStrings.Telemetry_Level);
        Assert.Multiple(() =>
        {
            Assert.That(level.SelectedIndex, Is.EqualTo(-1));
            Assert.That(level.PlaceholderText, Is.EqualTo(ExportStrings.Custom));
            Assert.That(config.Beutl_Application.Value, Is.True);
            Assert.That(config.Beutl_PackageManagement.Value, Is.False);
            Assert.That(config.Beutl_Api_Client.Value, Is.False);
        });

        level.SelectedIndex = (int)TelemetryLevel.Usage;
        Assert.Multiple(() =>
        {
            Assert.That(config.Beutl_PackageManagement.Value, Is.True);
            Assert.That(config.Beutl_Api_Client.Value, Is.True);
            Assert.That(config.Beutl_Logging.Value, Is.False);
        });
    }

    private static T Input<T>(Control page, string title) where T : Control
        => (T)page.GetVisualDescendants().OfType<OptionsDisplayItem>()
            .Single(row => Equals(row.Header, title)).ActionButton!;

    private static void CheckToggle(Control page, string title, IProperty<bool> setting)
    {
        var toggle = Input<ToggleSwitch>(page, title);
        bool oldValue = setting.Value;
        Assert.That(toggle.IsChecked, Is.EqualTo(oldValue), title);
        toggle.IsChecked = !oldValue;
        Assert.That(setting.Value, Is.EqualTo(!oldValue), title);
    }
}
