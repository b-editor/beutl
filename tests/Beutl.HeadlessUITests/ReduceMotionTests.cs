using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Styling;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Language;
using Beutl.Pages.SettingsPages;
using Beutl.Testing.Headless;
using Beutl.ViewModels.SettingsPages;

namespace Beutl.HeadlessUITests;

// The Reduce motion setting (#5269): nothing travels or changes size over time, and what appears still fades in place.
[TestFixture]
public sealed class ReduceMotionTests
{
    // A window whose controls read a configuration of their own, with motion reduced.
    private sealed class Scene : IDisposable
    {
        public Scene(Control content)
        {
            Configuration.ViewConfig.ReduceMotion.Value = true;
            Window = new Window
            {
                Content = content,
                Width = 200,
                Height = 200,
            };
            ControlConfiguration.SetConfiguration(Window, Configuration);
            Window.Show();
            HeadlessTestHelpers.Render(2);
            Clock = new FrameClock(Window);
        }

        public GlobalConfiguration Configuration { get; } = new();

        public Window Window { get; }

        public FrameClock Clock { get; }

        public void Dispose()
        {
            Clock.Dispose();
            Window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void What_is_revealed_or_pops_in_fades_without_a_transform(bool pops)
    {
        var target = new Border { Width = 40, Height = 40 };
        using var scene = new Scene(target);

        if (pops)
            UiMotion.Pop(target, UiMotion.Normal);
        else
            UiMotion.Reveal(target, UiMotion.Normal);

        Assert.That(target.RenderTransform, Is.Null);
        scene.Clock.Advance(TimeSpan.FromMilliseconds(50));
        Assert.Multiple(() =>
        {
            Assert.That(target.Opacity, Is.InRange(0.02, 0.98), "It did not fade in.");
            Assert.That(target.RenderTransform, Is.Null);
        });

        scene.Clock.Advance(UiMotion.Normal);
        Assert.That(target.Opacity, Is.EqualTo(1));
    }

    [AvaloniaTest]
    public void What_leaves_fades_without_a_transform()
    {
        var target = new Border { Width = 40, Height = 40 };
        using var scene = new Scene(target);

        UiMotion.Leave(target, new Avalonia.Vector(0, 8), UiMotion.Normal);
        scene.Clock.Advance(TimeSpan.FromMilliseconds(50));
        Assert.Multiple(() =>
        {
            Assert.That(target.Opacity, Is.InRange(0.02, 0.98), "It did not fade out.");
            Assert.That(target.RenderTransform, Is.Null);
        });
    }

    [AvaloniaTest]
    public void A_size_that_would_tween_is_at_its_end_at_once()
    {
        var target = new Border { Width = 40, Height = 40 };
        using var scene = new Scene(target);
        var sizes = new List<double>();

        UiMotion.Tween(target, 1, 2, 0.001, sizes.Add);

        Assert.That(sizes, Is.EqualTo(new[] { 2d }));
    }

    [AvaloniaTest]
    public void An_overlay_fades_in_without_its_surface_growing()
    {
        var surface = new Border { Width = 100, Height = 60 };
        var overlay = new Panel { IsVisible = false, Children = { surface } };
        OverlayMotion.SetSurface(overlay, surface);
        using var scene = new Scene(overlay);

        OverlayMotion.SetIsOpen(overlay, true);
        Assert.Multiple(() =>
        {
            Assert.That(overlay.Opacity, Is.EqualTo(0));
            Assert.That(surface.RenderTransform, Is.Null);
        });

        scene.Clock.Advance(UiMotion.Normal + (FrameClock.Frame * 2));
        Assert.That(overlay.Opacity, Is.EqualTo(1));
    }

    [AvaloniaTest]
    public void A_reveal_host_takes_its_height_at_once_and_moves_again_once_the_setting_is_off()
    {
        var host = new RevealHost { Child = new Border { Height = 40 } };
        using var scene = new Scene(
            new StackPanel
            {
                Children =
                {
                    host,
                    new Border { Height = 20 },
                },
            }
        );

        host.IsOpen = true;
        scene.Clock.NextFrame();
        Assert.Multiple(() =>
        {
            Assert.That(host.Bounds.Height, Is.EqualTo(40));
            Assert.That(host.IsMoving, Is.False);
        });

        host.IsOpen = false;
        scene.Clock.NextFrame();
        Assert.Multiple(() =>
        {
            Assert.That(host.Bounds.Height, Is.EqualTo(0));
            Assert.That(host.IsMoving, Is.False);
        });

        // The setting is read where the motion starts, so it needs no restart.
        scene.Configuration.ViewConfig.ReduceMotion.Value = false;
        host.IsOpen = true;
        scene.Clock.Advance(FrameClock.Frame * 3);
        Assert.Multiple(() =>
        {
            Assert.That(host.IsMoving, Is.True);
            Assert.That(host.Bounds.Height, Is.InRange(1, 39));
        });
    }

    [AvaloniaTest]
    public void A_drill_down_panel_swaps_at_once()
    {
        var list = new Border();
        var page = new Border();
        var panel = new DrillDownPanel { Children = { list, page } };
        using var scene = new Scene(panel);

        panel.IsPageOpen = true;
        Assert.Multiple(() =>
        {
            Assert.That(list.IsVisible, Is.False);
            Assert.That(page.IsVisible, Is.True);
            Assert.That(page.IsHitTestVisible, Is.True);
        });

        panel.IsPageOpen = false;
        Assert.Multiple(() =>
        {
            Assert.That(list.IsVisible, Is.True);
            Assert.That(page.IsVisible, Is.False);
        });
    }

    [AvaloniaTest]
    public void What_settles_in_the_timeline_is_there_by_the_next_frames()
    {
        var clip = new Border
        {
            Width = 10,
            Height = 10,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        using var scene = new Scene(clip);

        Task settled = TimelineSettleAnimation
            .Create(clip, [new Setter(Layoutable.WidthProperty, 10d)], [new Setter(Layoutable.WidthProperty, 50d)])
            .RunAsync(clip);
        scene.Clock.Advance(FrameClock.Frame * 3);

        Assert.Multiple(() =>
        {
            Assert.That(settled.IsCompleted, Is.True, "The settle animation is still running.");
            Assert.That(clip.Width, Is.EqualTo(50));
        });
    }

    [AvaloniaTest]
    public async Task A_neighbour_jumps_to_its_place_and_moves_again_once_the_setting_is_off()
    {
        var spacer = new Border { Height = 20 };
        var moving = new Border { Height = 20 };
        ImplicitMotion.SetAnimatesOffset(moving, true);
        var configuration = new GlobalConfiguration();
        configuration.ViewConfig.ReduceMotion.Value = true;
        var window = new Window
        {
            Content = new StackPanel { Children = { spacer, moving } },
            Width = 200,
            Height = 200,
        };
        ControlConfiguration.SetConfiguration(window, configuration);
        try
        {
            window.Show();
            // Long enough for the animation to go on, which takes a few frames after the first layout.
            for (int i = 0; i < 6; i++)
            {
                spacer.Height++;
                HeadlessTestHelpers.Render(2);
            }

            Assert.That(ImplicitMotion.IsActive(moving), Is.False, "The move animation is on while motion is reduced.");

            configuration.ViewConfig.ReduceMotion.Value = false;
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                spacer.Height++;
                HeadlessTestHelpers.Render();
                return ImplicitMotion.IsActive(moving);
            });

            // The next move turns it off before the compositor takes the new place.
            configuration.ViewConfig.ReduceMotion.Value = true;
            spacer.Height++;
            HeadlessTestHelpers.Render();
            Assert.That(ImplicitMotion.IsActive(moving), Is.False, "The move animation stayed on.");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void The_switch_and_the_setting_follow_each_other()
    {
        // ViewSettingsPageViewModel reads the ViewConfig singleton, so hand it back unchanged.
        ViewConfig config = TestShell.Configuration.ViewConfig;
        bool original = config.ReduceMotion.Value;
        config.ReduceMotion.Value = false;
        using var viewModel = new ViewSettingsPageViewModel(TestShell.Configuration.ViewConfig);
        var page = new ViewSettingsPage { DataContext = viewModel };
        var window = new Window
        {
            Content = page,
            Width = 900,
            Height = 700,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            OptionsDisplayItem item = page.GetLogicalDescendants()
                .OfType<OptionsDisplayItem>()
                .Single(item => Equals(item.Header, SettingsStrings.ReduceMotion));
            var toggle = (ToggleSwitch)item.ActionButton!;
            Assert.That(toggle.IsChecked, Is.False);

            toggle.IsChecked = true;
            HeadlessTestHelpers.Settle();
            Assert.That(config.ReduceMotion.Value, Is.True);

            config.ReduceMotion.Value = false;
            HeadlessTestHelpers.Settle();
            Assert.That(toggle.IsChecked, Is.False);
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
            config.ReduceMotion.Value = original;
        }
    }
}
