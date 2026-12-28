using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.GraphEditorTab.Views;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Components.VersionControl.Views;
using Beutl.Editor.Components.Views;
using Beutl.Language;
using Beutl.Media;
using Beutl.Pages.SettingsPages;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls.Primitives;

namespace Beutl.HeadlessUITests;

// The popups look like the panels they open over: docs/development/ui-design.md has the measures. With
// BEUTL_HEADLESS_CAPTURE_DIR set, each of them is saved in the dark and the light theme.
[TestFixture]
[NonParallelizable]
public sealed class PopupDesignTests
{
    private static readonly (string Name, Func<PopupFlyoutBase> Create)[] s_popups =
    [
        ("rename", () => new RenameFlyout { Text = "Title" }),
        ("template", () => new SaveAsTemplateFlyout()),
        ("bpm-grid", () => new BpmGridFlyout()),
        ("bpm-estimate", () =>
        {
            var flyout = new BpmEstimateFlyout(
                new Scene(), new Element(), TestShell.FontManager, TestShell.Decoders, new BpmGridOptions(90, 6, MediaTime.Zero, false), _ => { });
            flyout.EstimateView.ShowResult(128, 0.4375);
            return flyout;
        }),
        ("marker", () => new MarkerEditFlyout { MarkerName = "Chorus", Note = "Cut here", CanSend = true }),
        ("scale", () => new KeyFrameValueScaleFlyout("X")),
        ("velocity", () => new KeyFrameVelocityFlyout(new(0, 0.33, 100, 0.33), true, true)),
        ("spring", () => new KeyFrameSpringFlyout(new(1, 100, 10, 0))),
        ("shortcut", () => new KeyMapFlyout { Title = "Save", Gesture = new KeyGesture(Key.S, KeyModifiers.Control) }),
        ("expression", () => new ExpressionEditorFlyout { ExpressionText = "Sin(Time)" }),
        ("color", () => new SimpleColorPickerFlyout()),
        ("color-live", () =>
        {
            var flyout = new SimpleColorPickerFlyout();
            flyout.ShowHideButtons(false);
            return flyout;
        }),
        ("grading", () => new GradingColorPickerFlyout()),
        ("brush", () => new BrushEditorFlyout { Title = GraphicsStrings.Fill }),
    ];

    private static IEnumerable<string> Names => s_popups.Select(popup => popup.Name);

    [AvaloniaTest]
    [TestCaseSource(nameof(Names))]
    public void A_popup_has_the_head_the_fields_and_the_foot_of_a_panel(string name)
    {
        foreach (ThemeVariant variant in new[] { ThemeVariant.Light, ThemeVariant.Dark })
        {
            using ThemeVariantScope theme = ThemeVariantScope.Use(variant);
            using var scope = new PopupScope(name);
            HeadlessCapture.SaveIfRequested(scope.Presenter, nameof(PopupDesignTests), $"{name}-{variant}");
            Assert.Multiple(() =>
            {
                DraggablePickerFlyoutPresenter presenter = scope.Presenter;
                Rect inside = new Rect(presenter.Bounds.Size).Deflate(presenter.BorderThickness);
                Assert.That(presenter.CornerRadius, Is.EqualTo(new Avalonia.CornerRadius(12)));
                Assert.That(scope.Bounds(scope.Part<Panel>("DragArea")!).Height, Is.EqualTo(40));

                TextBlock title = scope.Part<TextBlock>("TitleText")!;
                Assert.That(title.Text, Is.Not.Empty.And.Not.EndsWith("…"));
                Assert.That(title.FontWeight, Is.EqualTo(Avalonia.Media.FontWeight.Normal));
                Assert.That(scope.Bounds(title).X, Is.EqualTo(inside.X + 8), "The title starts where the fields do.");

                // A choice has a border of its own in that of its field.
                foreach (Border field in scope.Shown<Border>()
                    .Where(border => border.Name == "FieldBorder" && border.FindAncestorOfType<ComboBox>() is null))
                {
                    Rect bounds = scope.Bounds(field);
                    Assert.That(bounds.X, Is.GreaterThanOrEqualTo(inside.X + 8));
                    Assert.That(bounds.Right, Is.LessThanOrEqualTo(inside.Right - 8));
                    Assert.That(bounds.Height, Is.GreaterThanOrEqualTo(32));
                }

                Button close = scope.Part<Button>("CloseButton")!;
                Assert.That(close.IsVisible, Is.EqualTo(!presenter.ShowHideButtons), "A foot that cancels takes the place of the cross.");
                if (close.IsVisible)
                {
                    Rect closes = scope.Bounds(close);
                    Assert.That((inside.Right - closes.Right, closes.Y - inside.Y), Is.EqualTo((6d, 6d)),
                        "It is as far from the right edge as from the top.");
                }
                else
                {
                    Button accept = scope.Part<Button>("AcceptButton")!;
                    Rect cancels = scope.Bounds(scope.Part<Button>("DismissButton")!);
                    Rect accepts = scope.Bounds(accept);
                    Assert.That(accept.Classes, Does.Contain("accent"), "The main action comes last, in the accent color.");
                    Assert.That((cancels.Height, accepts.Height), Is.EqualTo((32d, 32d)));
                    Assert.That((cancels.X, accepts.Right), Is.EqualTo((inside.X + 8, inside.Right - 8)));
                    Assert.That((accepts.X - cancels.Right, accepts.Bottom), Is.EqualTo((8d, inside.Bottom - 8)));
                }
            });
        }
    }

    [AvaloniaTest]
    public void The_words_of_the_popups_are_whole_in_every_language()
    {
        CultureInfo previous = CultureInfo.CurrentUICulture;
        var cut = new List<string>();
        try
        {
            foreach (CultureInfo culture in LocalizeService.Instance.SupportedCultures())
            {
                CultureInfo.CurrentUICulture = culture;
                foreach (string name in Names)
                {
                    using var scope = new PopupScope(name);
                    cut.AddRange(scope.Shown<TextBlock>()
                        .Where(text => text.Name != "PART_ContentPresenter" && text.TextLayout.TextLines.Any(line => line.HasCollapsed))
                        .Select(text => $"{culture.Name} {name}: {text.Text}"));
                }
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }

        Assert.That(cut, Is.Empty);
    }

    // The box keeps the value from before the text, which nobody sees.
    [AvaloniaTest]
    [TestCase("bpm-grid")]
    [TestCase("bpm-estimate")]
    [TestCase("scale")]
    [TestCase("velocity")]
    [TestCase("spring")]
    public void A_number_that_was_cleared_is_not_confirmed(string name)
    {
        using var scope = new PopupScope(name);
        TextBox box = scope.Shown<TextBox>().First();
        Button accept = scope.Part<Button>("AcceptButton")!;

        box.Focus();
        box.Text = "";
        HeadlessTestHelpers.Click(accept, move: true);
        Assert.That(scope.IsOpen, Is.True);
        Assert.That(box.IsKeyboardFocusWithin, Is.True);

        box.Text = "2";
        HeadlessTestHelpers.Click(accept, move: true);
        Assert.That(scope.IsOpen, Is.False);
    }

    // Without a head of its own, a popup has the same room around its fields.
    [AvaloniaTest]
    public void A_plain_flyout_has_the_room_of_a_panel_around_it()
    {
        var anchor = new Button { VerticalAlignment = VerticalAlignment.Top };
        using var host = new ControlHost(anchor, 400, 400);
        var flyout = new Flyout { Content = new TextBox { Text = "Text" } };
        flyout.ShowAt(anchor);
        HeadlessTestHelpers.Render(3);
        FlyoutPresenter presenter = host.Window.GetVisualDescendants().OfType<FlyoutPresenter>().Single();
        Assert.That(presenter.Padding, Is.EqualTo(new Thickness(8)));
        flyout.Hide();
    }

    // Several texts have their names in their boxes, and the title loses the ellipsis of the menu that opened the popup.
    [AvaloniaTest]
    public void Version_control_asks_in_the_same_popup()
    {
        var anchor = new Button { VerticalAlignment = VerticalAlignment.Top };
        using var host = new ControlHost(anchor, 500, 500);
        var flyout = new VersionControlPickerFlyout();
        _ = flyout.ShowIdentityAsync(anchor, "Identity…", "Name", "Email", "Beutl", null, default);
        HeadlessTestHelpers.Render(3);
        HeadlessCapture.SaveIfRequested(flyout.Presenter!, nameof(PopupDesignTests), "version-control-identity");
        Assert.Multiple(() =>
        {
            Assert.That(flyout.Presenter!.Title, Is.EqualTo("Identity"));
            Assert.That(flyout.Presenter.GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsEffectivelyVisible).Select(text => text.Text),
                Is.SupersetOf(new[] { "Name", "Email" }));
        });

        flyout.Hide();
        _ = flyout.ShowTextInputAsync(anchor, "New Branch…", "branch", null);
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That(flyout.Presenter!.Title, Is.EqualTo("New Branch"));
            Assert.That((flyout.PrimaryTextBox.Theme, flyout.PrimaryTextBox.Tag), Is.EqualTo(((ControlTheme?)null, (object?)null)));
            Assert.That(flyout.SecondaryTextBox.IsVisible, Is.False);
        });
        flyout.Hide();
    }

    private sealed class PopupScope : IDisposable
    {
        private readonly PopupFlyoutBase _flyout;
        private readonly ControlHost _host;

        public PopupScope(string name)
        {
            var anchor = new Button { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top };
            _host = new ControlHost(anchor, 560, 760);
            _flyout = s_popups.Single(popup => popup.Name == name).Create();
            _flyout.ShowAt(anchor);
            HeadlessTestHelpers.Render(4);
            Presenter = _host.Window.GetVisualDescendants().OfType<DraggablePickerFlyoutPresenter>().Single();
        }

        public DraggablePickerFlyoutPresenter Presenter { get; }

        public bool IsOpen => _flyout.IsOpen;

        public IEnumerable<T> Shown<T>() where T : Control
            => Presenter.GetVisualDescendants().OfType<T>().Where(control => control.IsEffectivelyVisible);

        public T? Part<T>(string name) where T : Control
            => Presenter.GetVisualDescendants().OfType<T>().FirstOrDefault(control => control.Name == name);

        public Rect Bounds(Control control) => new(control.TranslatePoint(default, Presenter)!.Value, control.Bounds.Size);

        public void Dispose()
        {
            _flyout.Hide();
            _host.Dispose();
            HeadlessTestHelpers.Settle();
        }
    }
}
