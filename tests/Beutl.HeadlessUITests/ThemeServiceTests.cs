using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Beutl.Configuration;
using Beutl.Controls.Styling;
using Beutl.Extensibility;
using Beutl.Services;
using Beutl.Testing.Headless;
using FluentAvalonia.Styling;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class ThemeServiceTests
{
    [AvaloniaTest]
    [TestCase("avares://NoSuchAssembly/Missing.axaml")]
    [TestCase("avares://Beutl.HeadlessUITests/Assets/NotAResourceDictionary.axaml")]
    public void ApplyTheme_WhenResourcesAreBroken_LeavesCurrentThemeIntact(string resourceUri)
    {
        // A theme whose ResourceUri cannot be loaded must not be applied at all. Committing the
        // variant before the load means a bad extension release half-applies: the base variant
        // switches and the previous theme's resources are gone, but its brush overrides never merge.
        // A root that loads but is not an IResourceProvider is a broken theme too, not a theme without
        // resources: treating it as the latter drops the previous overrides and applies none.
        using var scope = new ThemeScope();
        Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
        scope.Service.Start();
        Dispatcher.UIThread.RunJobs();

        var broken = new ThemeDescriptor("test.broken", "Broken", ThemeVariant.Light, new Uri(resourceUri));
        ThemeRegistry.Register(broken);

        scope.Config.Theme.Value = "test.broken";
        Dispatcher.UIThread.RunJobs();

        Assert.That(Application.Current.RequestedThemeVariant, Is.EqualTo(ThemeVariant.Dark));
    }

    [AvaloniaTest]
    public void StartWithABrokenSelectedTheme_FallsBackToDark()
    {
        // Extensions load before ThemeService.Start, so the selected theme can already be registered
        // — and broken — at the first apply. There is no current theme to keep and nothing
        // guarantees another trigger, so bailing out would leave the app unthemed.
        using var scope = new ThemeScope();
        Application.Current!.RequestedThemeVariant = ThemeVariant.Light;

        var broken = new ThemeDescriptor(
            "test.brokenstartup", "Broken", ThemeVariant.Light, new Uri("avares://NoSuchAssembly/Missing.axaml"));
        ThemeRegistry.Register(broken);
        scope.Config.Theme.Value = "test.brokenstartup";

        scope.Service.Start();
        Dispatcher.UIThread.RunJobs();

        Assert.That(Application.Current.RequestedThemeVariant, Is.EqualTo(ThemeVariant.Dark));
    }

    [AvaloniaTest]
    public void FailedReplacementOfTheActiveTheme_FallsBackInsteadOfKeepingTheEvictedOne()
    {
        // A second extension takes over the applied id with a broken theme. Keeping the old
        // descriptor would leave an evicted theme active — and its owner would never be reverted,
        // because the stale Unregister at its Unload raises no Changed.
        using var scope = new ThemeScope();
        scope.Service.Start();
        Dispatcher.UIThread.RunJobs();

        var first = new RecordingThemeExtension("test.evicted", "First");
        first.Load(TestShell.ExtensionContext);
        scope.Config.Theme.Value = "test.evicted";
        Dispatcher.UIThread.RunJobs();
        Assert.That(first.AppliedCount, Is.EqualTo(1), "precondition: the first owner's theme was applied");

        ThemeRegistry.Register(
            new ThemeDescriptor(
                "test.evicted", "Broken", ThemeVariant.Light, new Uri("avares://NoSuchAssembly/Missing.axaml")));
        Dispatcher.UIThread.RunJobs();

        Assert.Multiple(() =>
        {
            Assert.That(Application.Current!.RequestedThemeVariant, Is.EqualTo(ThemeVariant.Dark));
            Assert.That(first.RevertedCount, Is.EqualTo(1), "the evicted owner should be reverted");
        });
    }

    [AvaloniaTest]
    public void ApplyTheme_AfterFailedLoad_StillAppliesAnotherTheme()
    {
        using var scope = new ThemeScope();
        scope.Service.Start();
        Dispatcher.UIThread.RunJobs();

        var broken = new ThemeDescriptor(
            "test.broken2", "Broken", ThemeVariant.Light, new Uri("avares://NoSuchAssembly/Missing.axaml"));
        ThemeRegistry.Register(broken);

        scope.Config.Theme.Value = "test.broken2";
        Dispatcher.UIThread.RunJobs();

        scope.Config.Theme.Value = BuiltinThemeIds.Light;
        Dispatcher.UIThread.RunJobs();

        Assert.That(Application.Current!.RequestedThemeVariant, Is.EqualTo(ThemeVariant.Light));
    }

    [AvaloniaTest]
    public void UnregisteringActiveTheme_NotifiesItsOwner()
    {
        // Unload removes the theme from the registry before the host reverts, so resolving the owner
        // by id at notification time finds nothing and the extension never gets to release whatever
        // it set up in OnApplied.
        using var scope = new ThemeScope();
        scope.Service.Start();
        Dispatcher.UIThread.RunJobs();

        var ext = new RecordingThemeExtension("test.owned", "Owned");
        ext.Load(TestShell.ExtensionContext);
        scope.Config.Theme.Value = "test.owned";
        Dispatcher.UIThread.RunJobs();
        Assert.That(ext.AppliedCount, Is.EqualTo(1), "precondition: the extension's theme was applied");

        ext.Unload(TestShell.ExtensionContext);
        Dispatcher.UIThread.RunJobs();

        Assert.That(ext.RevertedCount, Is.EqualTo(1));
    }

    [AvaloniaTest]
    public void ReregisteringActiveThemeWithNewOwner_NotifiesBothOwners()
    {
        // A package reload re-registers an equal-valued descriptor under the same id. The registry
        // keys ownership on the instance, so this is a new owner: the outgoing one must be reverted
        // and the incoming one applied, rather than the whole apply being skipped as "unchanged".
        using var scope = new ThemeScope();
        scope.Service.Start();
        Dispatcher.UIThread.RunJobs();

        var first = new RecordingThemeExtension("test.reload", "Reload");
        first.Load(TestShell.ExtensionContext);
        scope.Config.Theme.Value = "test.reload";
        Dispatcher.UIThread.RunJobs();
        Assert.That(first.AppliedCount, Is.EqualTo(1), "precondition: the first owner's theme was applied");

        var second = new RecordingThemeExtension("test.reload", "Reload");
        Assert.Multiple(() =>
        {
            Assert.That(second.GetThemeDescriptor(), Is.EqualTo(first.GetThemeDescriptor()),
                "precondition: the descriptors are equal-valued");
            Assert.That(second.GetThemeDescriptor(), Is.Not.SameAs(first.GetThemeDescriptor()),
                "precondition: the descriptors are distinct instances");
        });
        second.Load(TestShell.ExtensionContext);
        Dispatcher.UIThread.RunJobs();

        Assert.Multiple(() =>
        {
            Assert.That(second.AppliedCount, Is.EqualTo(1), "the new owner should be applied");
            Assert.That(first.RevertedCount, Is.EqualTo(1), "the outgoing owner should be reverted");
        });
    }

    // A trigger can post an apply job that fires only after the service is disposed (e.g. a test
    // failing between the trigger and its RunJobs); a dead service must not touch global state.
    [AvaloniaTest]
    public void PendingApplyJob_AfterDispose_MutatesNothing()
    {
        using var scope = new ThemeScope();
        Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
        scope.Service.Start();
        Dispatcher.UIThread.RunJobs();
        // The default theme carries a design accent, so "untouched" is that accent rather than null.
        Color? accentBeforeTrigger = scope.Theme.CustomAccentColor;

        var custom = Color.FromRgb(0x10, 0x89, 0x3E);
        scope.Config.Theme.Value = BuiltinThemeIds.Light;
        scope.Config.UseCustomAccentColor.Value = true;
        scope.Config.CustomAccentColor.Value = custom.ToString();
        scope.Service.Dispose();
        Dispatcher.UIThread.RunJobs();

        Assert.Multiple(() =>
        {
            Assert.That(Application.Current.RequestedThemeVariant, Is.EqualTo(ThemeVariant.Dark),
                "a pending apply job must not switch the theme after Dispose");
            Assert.That(scope.Theme.CustomAccentColor, Is.Not.EqualTo(custom),
                "a pending apply job must not seed the accent after Dispose");
            Assert.That(scope.Theme.CustomAccentColor, Is.EqualTo(accentBeforeTrigger));
        });
    }

    // OnApplied is the documented hook for apply-time resource recomputation, so it must run with this
    // theme's accent already seeded, not the outgoing one's.
    [AvaloniaTest]
    public void ThemeAccent_IsSeededBeforeTheNewOwnersOnApplied()
    {
        using var scope = new ThemeScope();
        scope.Service.Start();
        Dispatcher.UIThread.RunJobs();

        var accent = Color.FromRgb(0x8A, 0x2B, 0xE2);
        var ext = new RecordingThemeExtension("test.accentorder", "AccentOrder", accent);
        ext.Load(TestShell.ExtensionContext);
        scope.Config.Theme.Value = "test.accentorder";
        Dispatcher.UIThread.RunJobs();

        Assert.Multiple(() =>
        {
            Assert.That(ext.AppliedCount, Is.EqualTo(1), "precondition: the extension's theme was applied");
            Assert.That(ext.AccentAtApplied, Is.EqualTo(accent));
        });
    }

    // A theme of an extension on the light theme can set a key of FluentAvalonia to its own color key, and another to the accent color.
    [AvaloniaTest]
    public void A_theme_file_that_reads_color_keys_keeps_the_colors_of_the_light_theme_and_follows_the_accent()
    {
        using var scope = new ThemeScope();
        scope.Config.Theme.Value = BuiltinThemeIds.Light;
        scope.Service.Start();
        Dispatcher.UIThread.RunJobs();
        (string Key, string Token, Color Base)[] own =
        [
            ("SolidBackgroundFillColorBase", "SurfaceWindowBrush", ColorOf("SurfaceWindowBrush")),
            ("TextFillColorPrimary", "TextPrimaryBrush", ColorOf("TextPrimaryBrush")),
            ("CardStrokeColorDefault", "LineDividerBrush", ColorOf("LineDividerBrush")),
        ];
        Color secondary = ColorOf("TextSecondaryBrush");

        ThemeRegistry.Register(new ThemeDescriptor(
            "test.colorkeys", "Color keys", ThemeVariant.Light,
            new Uri("avares://Beutl.HeadlessUITests/Assets/ColorKeyTheme.axaml")));
        scope.Config.Theme.Value = "test.colorkeys";
        Dispatcher.UIThread.RunJobs();
        foreach (Color accent in new[] { Colors.DarkGreen, Colors.DarkRed })
        {
            scope.Config.UseCustomAccentColor.Value = true;
            scope.Config.CustomAccentColor.Value = accent.ToString();
            Dispatcher.UIThread.RunJobs();

            Assert.Multiple(() =>
            {
                Assert.That(ColorOf("MainWindowBackground"), Is.EqualTo(own[0].Base));
                Assert.That(ColorOf("TextFillColorPrimaryBrush"), Is.EqualTo(own[1].Base));
                Assert.That(ColorOf("CardStrokeColorDefaultBrush"), Is.EqualTo(own[2].Base));
                foreach ((string key, string token, Color expected) in own)
                {
                    Assert.That(Resource(key), Is.EqualTo(expected), key);
                    Assert.That(ColorOf(token), Is.EqualTo(expected), token);
                }

                Assert.That(ColorOf("TextSecondaryBrush"), Is.EqualTo(accent));
                Assert.That(Resource("TextFillColorSecondary"), Is.EqualTo(accent));
            });
        }

        scope.Config.Theme.Value = BuiltinThemeIds.Light;
        Dispatcher.UIThread.RunJobs();

        Assert.Multiple(() =>
        {
            foreach ((string key, string token, Color expected) in own)
            {
                Assert.That(Resource(key), Is.EqualTo(expected), key);
                Assert.That(ColorOf(token), Is.EqualTo(expected), token);
            }

            Assert.That(ColorOf("TextSecondaryBrush"), Is.EqualTo(secondary));
            Assert.That(Resource("TextFillColorSecondary"), Is.EqualTo(secondary));
        });

        static object? Resource(string key)
            => Application.Current!.TryGetResource(key, ThemeVariant.Light, out object? value) ? value : null;

        static Color ColorOf(string key) => ((ISolidColorBrush)Resource(key)!).Color;
    }

    // The accent picker offers the whole named-color palette, so a light accent is one click away while
    // the theme's text-on-accent tokens are authored for its own dark blue.
    [AvaloniaTest]
    public void TextOnAccent_StaysWhite_OnTheDesignAccent()
    {
        AssertAccentForeground(Color.FromRgb(0x25, 0x63, 0xEB), Colors.White);
    }

    [AvaloniaTest]
    public void TextOnAccent_TurnsBlack_OnALightAccent()
    {
        AssertAccentForeground(Color.FromRgb(0xFF, 0xB9, 0x00), Colors.Black);
    }

    // FluentAvalonia's light aliases hold static brushes, so this goes through TextOnAccentColors.axaml.
    [AvaloniaTest]
    public void TextOnAccent_TurnsBlack_OnALightAccent_InTheLightTheme()
    {
        AssertAccentForeground(Color.FromRgb(0xFF, 0xB9, 0x00), Colors.Black, BuiltinThemeIds.Light, ThemeVariant.Light);
    }

    // High contrast inherits the light theme but keeps FluentAvalonia's own brushes for these aliases.
    [AvaloniaTest]
    public void HighContrast_KeepsFluentAvaloniasAccentForeground()
    {
        using var scope = new ThemeScope();
        scope.Config.Theme.Value = BuiltinThemeIds.HighContrast;
        scope.Service.Start();
        scope.Config.UseCustomAccentColor.Value = true;
        scope.Config.CustomAccentColor.Value = Color.FromRgb(0x00, 0x37, 0xDA).ToString();
        Dispatcher.UIThread.RunJobs();

        ThemeVariant highContrast = FluentAvaloniaTheme.HighContrastTheme;
        Assert.Multiple(() =>
        {
            Assert.That(scope.Theme.TryGetResource("AccentButtonForeground", highContrast, out object? fluent), Is.True);
            Assert.That(Application.Current!.TryGetResource("AccentButtonForeground", highContrast, out object? resolved), Is.True);
            Assert.That(resolved, Is.SameAs(fluent));
        });
    }

    [AvaloniaTest]
    [TestCase(BuiltinThemeIds.Light)]
    [TestCase(BuiltinThemeIds.Dark)]
    [TestCase(FirstPartyThemeIds.DarkBorder)]
    [TestCase(BuiltinThemeIds.HighContrast)]
    public void OverlayCard_HasAnOpaqueThemeBackgroundWithoutBlur(string themeId)
    {
        using var scope = new ThemeScope();
        scope.Config.Theme.Value = themeId;
        scope.Service.Start();
        Dispatcher.UIThread.RunJobs();

        // A sharp split behind the card reveals any background showing through its fill.
        var backdrop = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            Children =
            {
                new Border { [Grid.ColumnProperty] = 0, Background = Brushes.Red },
                new Border { [Grid.ColumnProperty] = 1, Background = Brushes.Blue },
            }
        };
        var card = new Border
        {
            Classes = { "OverlayCard" },
            Width = 120,
            Height = 80,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        var window = new Window
        {
            Width = 240,
            Height = 160,
            Content = new Panel { Children = { backdrop, card } }
        };

        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();

            Assert.That(card.Background, Is.InstanceOf<ISolidColorBrush>());
            Color fill = ((ISolidColorBrush)card.Background!).Color;
            var expected = ((int)fill.R, (int)fill.G, (int)fill.B);
            using WriteableBitmap frame = window.CaptureRenderedFrame()!;

            Assert.Multiple(() =>
            {
                Assert.That(card.BackdropEffect, Is.Null);
                Assert.That(fill.A, Is.EqualTo(255));
                Assert.That(HeadlessTestHelpers.ReadPixel(frame, new PixelPoint(116, 80)), Is.EqualTo(expected));
                Assert.That(HeadlessTestHelpers.ReadPixel(frame, new PixelPoint(124, 80)), Is.EqualTo(expected));
            });
        }
        finally
        {
            window.Close();
        }
    }

    // Settings written while the picker still offered an alpha slider can carry one. Applying it as-is
    // would paint a fill that lets the near-black surface through, under a foreground picked from the
    // RGB channels alone — black on black. The applied accent is opaque, so the two agree again.
    [AvaloniaTest]
    public void CustomAccent_IsAppliedOpaque_SoTheForegroundMatchesWhatIsPainted()
    {
        using var scope = new ThemeScope();
        scope.Service.Start();
        Dispatcher.UIThread.RunJobs();

        scope.Config.UseCustomAccentColor.Value = true;
        scope.Config.CustomAccentColor.Value = Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF).ToString();
        Dispatcher.UIThread.RunJobs();

        bool found = Application.Current!.TryGetResource(
            "AccentButtonForeground", ThemeVariant.Dark, out object? foreground);

        Assert.Multiple(() =>
        {
            Assert.That(scope.Theme.CustomAccentColor, Is.EqualTo(Colors.White),
                "the accent Beutl applies must be opaque");
            Assert.That(found, Is.True);
            Assert.That(((ISolidColorBrush)foreground!).Color, Is.EqualTo(Colors.Black),
                "black is right against the opaque white that is actually painted");
        });
    }

    private static void AssertAccentForeground(
        Color accent, Color expected, string? theme = null, ThemeVariant? variant = null)
    {
        using var scope = new ThemeScope();
        if (theme is not null)
        {
            scope.Config.Theme.Value = theme;
        }

        scope.Service.Start();
        Dispatcher.UIThread.RunJobs();

        scope.Config.UseCustomAccentColor.Value = true;
        scope.Config.CustomAccentColor.Value = accent.ToString();
        Dispatcher.UIThread.RunJobs();

        // AccentButtonForeground rather than the color token: that alias is what a control actually
        // reads, and it only follows the token if the theme's brush takes its color dynamically.
        bool found = Application.Current!.TryGetResource(
            "AccentButtonForeground", variant ?? ThemeVariant.Dark, out object? foreground);

        Assert.Multiple(() =>
        {
            Assert.That(found, Is.True);
            Assert.That(foreground, Is.InstanceOf<ISolidColorBrush>());
            Assert.That(((ISolidColorBrush)foreground!).Color, Is.EqualTo(expected));
        });
    }

    [AvaloniaTest]
    public void The_light_theme_has_the_design_accent_also_when_it_follows_the_system()
    {
        using var scope = new ThemeScope();
        scope.Config.Theme.Value = BuiltinThemeIds.Light;
        scope.Service.Start();
        Dispatcher.UIThread.RunJobs();
        Assert.That(scope.Theme.CustomAccentColor, Is.EqualTo(AccentResolution.DesignAccent));

        scope.Config.Theme.Value = BuiltinThemeIds.System;
        Dispatcher.UIThread.RunJobs();
        ThemeVariant? followed = Application.Current!.RequestedThemeVariant;
        try
        {
            // The test platform reports no change of the system's theme, so the variant stands in for it.
            Application.Current.RequestedThemeVariant = ThemeVariant.Dark;
            Dispatcher.UIThread.RunJobs();
            Assert.That(scope.Theme.CustomAccentColor, Is.Null, "Dark (Classic) takes the accent color of the system.");

            Application.Current.RequestedThemeVariant = ThemeVariant.Light;
            Dispatcher.UIThread.RunJobs();
            Assert.That(scope.Theme.CustomAccentColor, Is.EqualTo(AccentResolution.DesignAccent));
        }
        finally
        {
            Application.Current.RequestedThemeVariant = followed;
        }
    }

    // Once Beutl stops resolving the accent, the theme's own tokens are the only defined answer again.
    [AvaloniaTest]
    public void TextOnAccent_ReturnsToTheThemesValue_WhenTheCustomAccentIsDisabled()
    {
        using var scope = new ThemeScope();
        scope.Config.Theme.Value = BuiltinThemeIds.Dark; // Has no accent color of its own.
        scope.Service.Start();
        scope.Config.UseCustomAccentColor.Value = true;
        scope.Config.CustomAccentColor.Value = Color.FromRgb(0xFF, 0xB9, 0x00).ToString();
        Dispatcher.UIThread.RunJobs();
        Assert.That(Application.Current!.Resources.ContainsKey("TextOnAccentFillColorPrimary"), Is.True,
            "precondition: the derived override is in place");

        scope.Config.UseCustomAccentColor.Value = false;
        Dispatcher.UIThread.RunJobs();

        Assert.That(Application.Current.Resources.ContainsKey("TextOnAccentFillColorPrimary"), Is.False);
    }

    [AvaloniaTest]
    public void ThemeAccentColor_SeedsTheAccent_AndLeavesWithTheTheme()
    {
        using var scope = new ThemeScope();
        scope.Service.Start();
        Dispatcher.UIThread.RunJobs();

        var accent = Color.FromRgb(0x25, 0x63, 0xEB);
        var ext = new RecordingThemeExtension("test.accent", "Accent", accent);
        ext.Load(TestShell.ExtensionContext);
        scope.Config.Theme.Value = "test.accent";
        Dispatcher.UIThread.RunJobs();

        Assert.That(scope.Theme.CustomAccentColor, Is.EqualTo(accent),
            "the applied theme's design accent should seed FluentAvalonia's accent");

        scope.Config.Theme.Value = BuiltinThemeIds.Dark;
        Dispatcher.UIThread.RunJobs();

        Assert.That(scope.Theme.CustomAccentColor, Is.Null,
            "built-ins carry no design accent, so the OS accent must come back");
    }

    [AvaloniaTest]
    public void UserCustomAccent_WinsOverThemeAccent_AndYieldsBackWhenDisabled()
    {
        using var scope = new ThemeScope();
        scope.Service.Start();
        Dispatcher.UIThread.RunJobs();

        var themeAccent = Color.FromRgb(0x25, 0x63, 0xEB);
        var custom = Color.FromRgb(0x10, 0x89, 0x3E);
        var ext = new RecordingThemeExtension("test.accent.custom", "Accent", themeAccent);
        ext.Load(TestShell.ExtensionContext);
        scope.Config.Theme.Value = "test.accent.custom";
        scope.Config.UseCustomAccentColor.Value = true;
        scope.Config.CustomAccentColor.Value = custom.ToString();
        Dispatcher.UIThread.RunJobs();

        Assert.That(scope.Theme.CustomAccentColor, Is.EqualTo(custom),
            "the user's custom accent must win over the theme's design accent");

        scope.Config.UseCustomAccentColor.Value = false;
        Dispatcher.UIThread.RunJobs();

        Assert.That(scope.Theme.CustomAccentColor, Is.EqualTo(themeAccent),
            "disabling the custom accent must fall back to the theme's design accent");
    }

    // An accent-only config change never re-enters ApplyCore, so without a dedicated hook the active
    // owner would keep recomputing nothing and its accent-derived resources would go stale.
    [AvaloniaTest]
    public void CustomAccent_NotifiesTheActiveOwner_WithTheNewAccent()
    {
        using var scope = new ThemeScope();
        scope.Service.Start();
        Dispatcher.UIThread.RunJobs();

        var themeAccent = Color.FromRgb(0x25, 0x63, 0xEB);
        var custom = Color.FromRgb(0x10, 0x89, 0x3E);
        var ext = new RecordingThemeExtension("test.accent.notify", "Notify", themeAccent);
        ext.Load(TestShell.ExtensionContext);
        scope.Config.Theme.Value = "test.accent.notify";
        Dispatcher.UIThread.RunJobs();

        Assert.Multiple(() =>
        {
            Assert.That(ext.AppliedCount, Is.EqualTo(1), "precondition: the extension's theme was applied");
            Assert.That(ext.ContextAccentAtApplied, Is.EqualTo(themeAccent),
                "OnApplied must already carry the accent, so applying is not an accent change");
            Assert.That(ext.AccentChangedCount, Is.Zero, "applying must not also report an accent change");
        });

        scope.Config.UseCustomAccentColor.Value = true;
        scope.Config.CustomAccentColor.Value = custom.ToString();
        Dispatcher.UIThread.RunJobs();

        Assert.Multiple(() =>
        {
            Assert.That(ext.AccentChangedCount, Is.EqualTo(1));
            Assert.That(ext.AccentAtChanged, Is.EqualTo(custom));
            Assert.That(ext.AppliedCount, Is.EqualTo(1), "an accent change must not re-apply the theme");
        });

        scope.Config.UseCustomAccentColor.Value = false;
        Dispatcher.UIThread.RunJobs();

        Assert.Multiple(() =>
        {
            Assert.That(ext.AccentChangedCount, Is.EqualTo(2), "yielding the custom accent back is a change too");
            Assert.That(ext.AccentAtChanged, Is.EqualTo(themeAccent));
        });
    }

    // Beutl resolves no accent here, so the owner must still hear about OS accent changes. Driven
    // through the seam because the headless platform cannot raise the event.
    [AvaloniaTest]
    public void OsAccentChange_NotifiesTheActiveOwner_WhileBeutlResolvesNoAccentOfItsOwn()
    {
        using var scope = new ThemeScope();
        scope.Service.Start();
        Dispatcher.UIThread.RunJobs();

        var ext = new RecordingThemeExtension("test.osaccent", "OsAccent");
        ext.Load(TestShell.ExtensionContext);
        scope.Config.Theme.Value = "test.osaccent";
        Dispatcher.UIThread.RunJobs();
        Assert.That(ext.AccentChangedCount, Is.Zero, "precondition: applying is not an accent change");

        scope.Service.NotifyOsAccentChanged();
        Dispatcher.UIThread.RunJobs();

        Assert.Multiple(() =>
        {
            Assert.That(ext.AccentChangedCount, Is.EqualTo(1));
            Assert.That(ext.AccentAtChanged, Is.Null,
                "Beutl resolved no accent, so the value stays in SystemAccentColor for the owner to read");
        });
    }

    // A custom accent overrides the OS one, so its movement changes nothing the owner can see.
    [AvaloniaTest]
    public void OsAccentChange_IsSilent_WhenBeutlResolvesAnAccent()
    {
        using var scope = new ThemeScope();
        scope.Service.Start();
        Dispatcher.UIThread.RunJobs();

        var ext = new RecordingThemeExtension("test.osaccent.custom", "OsAccent", Color.FromRgb(0x25, 0x63, 0xEB));
        ext.Load(TestShell.ExtensionContext);
        scope.Config.Theme.Value = "test.osaccent.custom";
        Dispatcher.UIThread.RunJobs();
        int changesBefore = ext.AccentChangedCount;

        scope.Service.NotifyOsAccentChanged();
        Dispatcher.UIThread.RunJobs();

        Assert.That(ext.AccentChangedCount, Is.EqualTo(changesBefore));
    }

    // The hook follows the applied theme, not the extension: an owner that has been reverted must not
    // keep recomputing resources for a theme the app no longer shows.
    [AvaloniaTest]
    public void CustomAccent_DoesNotNotifyARevertedOwner()
    {
        using var scope = new ThemeScope();
        scope.Service.Start();
        Dispatcher.UIThread.RunJobs();

        var ext = new RecordingThemeExtension("test.accent.reverted", "Reverted", Color.FromRgb(0x25, 0x63, 0xEB));
        ext.Load(TestShell.ExtensionContext);
        scope.Config.Theme.Value = "test.accent.reverted";
        Dispatcher.UIThread.RunJobs();
        scope.Config.Theme.Value = BuiltinThemeIds.Dark;
        Dispatcher.UIThread.RunJobs();
        Assert.That(ext.RevertedCount, Is.EqualTo(1), "precondition: the extension's theme was reverted");
        int changesBefore = ext.AccentChangedCount;

        scope.Config.UseCustomAccentColor.Value = true;
        scope.Config.CustomAccentColor.Value = Color.FromRgb(0xFF, 0xB9, 0x00).ToString();
        Dispatcher.UIThread.RunJobs();

        Assert.That(ext.AccentChangedCount, Is.EqualTo(changesBefore));
    }

    private sealed class RecordingThemeExtension(string id, string name, Color? accentColor = null) : ThemeExtension
    {
        private readonly ThemeDescriptor _descriptor = new(id, name, ThemeVariant.Dark, AccentColor: accentColor);
        public int AppliedCount;
        public int RevertedCount;
        public int AccentChangedCount;

        public Color? AccentAtApplied;
        public Color? AccentAtChanged;
        public Color? ContextAccentAtApplied;

        public override ThemeDescriptor GetThemeDescriptor() => _descriptor;

        public override void OnApplied(ThemeApplyContext context)
        {
            AppliedCount++;
            ContextAccentAtApplied = context.Accent;
            AccentAtApplied = Application.Current!.Styles.OfType<FluentAvaloniaTheme>().Single().CustomAccentColor;
        }

        public override void OnAccentChanged(ThemeApplyContext context)
        {
            AccentChangedCount++;
            AccentAtChanged = context.Accent;
        }

        public override void OnReverted() => RevertedCount++;
    }

    // ThemeRegistry is a static global that ThemeService.Start seeds with the built-ins, so each
    // test both starts from and hands back an empty registry.
    private sealed class ThemeScope : IDisposable
    {
        private readonly IResourceProvider[] _mergedOnEntry;
        private readonly ThemeVariant? _variantOnEntry;

        public ThemeScope()
        {
            ClearRegistry();
            Theme = Application.Current!.Styles.OfType<FluentAvaloniaTheme>().Single();
            // Reset before the snapshot rather than trusting the previous scope's Dispose — a test
            // that fails mid-body never reaches it, and the snapshot would then adopt the leak as
            // this scope's baseline. Only the accent and its derived tokens need it: the merged
            // dictionaries and the theme variant are restored from the snapshots below.
            ResetAccentState(Theme);
            _mergedOnEntry = [.. Application.Current.Resources.MergedDictionaries];
            _variantOnEntry = Application.Current.RequestedThemeVariant;
            Config = new ViewConfig();
            Service = new ThemeService(Theme, Config, TestShell.ExtensionContext);
        }

        public FluentAvaloniaTheme Theme { get; }

        public ViewConfig Config { get; }

        public ThemeService Service { get; }

        public void Dispose()
        {
            Service.Dispose();
            ResetAccentState(Theme);
            // The applied theme's overrides outlive the service too: ThemeService drops them only on
            // its next apply, and Dispose is not one.
            IList<IResourceProvider> merged = Application.Current!.Resources.MergedDictionaries;
            foreach (IResourceProvider applied in merged.Except(_mergedOnEntry).ToArray())
            {
                merged.Remove(applied);
            }

            Application.Current.RequestedThemeVariant = _variantOnEntry;
            ClearRegistry();
        }

        // Both the accent and the tokens derived from it are process-global — the accent on the one
        // FluentAvaloniaTheme, the tokens in the Application's own resources — so either would bleed
        // into every later [AvaloniaTest] in the assembly.
        private static void ResetAccentState(FluentAvaloniaTheme theme)
        {
            theme.CustomAccentColor = null;
            AccentResolution.ApplyTextOnAccent(Application.Current!.Resources, null);
        }

        private static void ClearRegistry()
        {
            foreach (ThemeDescriptor descriptor in ThemeRegistry.Enumerate())
            {
                ThemeRegistry.Unregister(descriptor);
            }
        }
    }
}
