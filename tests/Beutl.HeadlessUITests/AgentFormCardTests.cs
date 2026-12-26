using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.AgentTab.GenerativeUi;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Language;
using Beutl.Testing.Headless;
using SkiaSharp;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class AgentFormCardTests
{
    private const string CaptureFixture = "agent-rich-form";
    private const string Title = "Title setup";
    private const string MissingFont = "Beutl Missing Font 4813";

    [AvaloniaTest]
    public async Task Form_fits_the_dock_sends_typed_answers_and_shows_a_summary_after_reload()
    {
        await using var workspace = new AgentTabTestWorkspace();
        string images = Directory.CreateDirectory(Path.Combine(workspace.Root, "renders")).FullName;
        string installedFont = InstalledFontFamily();
        var surface = new AgentUiSurface(
            "title-setup",
            Title,
            new AgentUiFormNode([
                new AgentUiChoiceField(
                    "looks",
                    "Looks",
                    [
                        new AgentUiChoiceOption(
                            "warm",
                            "Warm",
                            "Orange glow",
                            Image: WritePng(images, "warm.png", SKColor.Parse("#d0773a"))
                        ),
                        new AgentUiChoiceOption("gone", "Gone", Image: Path.Combine(images, "gone.png")),
                        new AgentUiChoiceOption("cool", "Cool", Color: "#3A73D0"),
                        new AgentUiChoiceOption("wide", "Widescreen", Aspect: "16:9"),
                    ],
                    Multiple: true,
                    Help: "Pick any that fit.",
                    Required: true
                ),
                new AgentUiNumberField("threshold", "Silence threshold", -60, 0, 5, "dB", -40),
                new AgentUiColorField("accent", "Accent color", Required: true),
                new AgentUiPaletteField("palette", "Palette", ["#112233"], 3, Help: "Up to three colors."),
                new AgentUiDurationField("hold", "Hold", 2.5, 0.5, 10, Required: true),
                new AgentUiFontField("font", "Title font", [installedFont, MissingFont], Required: true),
                new AgentUiToggleField("captions", "Burn in captions"),
                new AgentUiTextField("note", "Note", Placeholder: "Anything else?", MaxLength: 40),
            ])
        );
        workspace.Bridge.Script = (request, _) =>
        {
            if (request.Text == "Ask me")
                EmitPresentUi(workspace, request, surface, "questions");
            return Task.CompletedTask;
        };

        using var vm = workspace.CreateWorkspace(workspace.Editor);
        await vm.InitializeAsync();
        vm.Prompt = "Ask me";
        await vm.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() =>
            !vm.IsRunning && vm.DisplayTimeline.OfType<AgentSurfaceItem>().Any()
        );
        AgentSurfaceItem item = vm.DisplayTimeline.OfType<AgentSurfaceItem>().Single();
        int UserMessages() => vm.Timeline.OfType<AgentUserItem>().Count();

        using var theme = AgentTabViewTests.UseDockTheme(ThemeVariant.Dark);
        var view = new AgentTabView { DataContext = vm };
        Window window = AgentTabViewTests.CreateDockWindow(view, ThemeVariant.Dark, 420, 1500);
        try
        {
            window.Show();
            AgentFormCard card = await WaitForFormAsync(view);
            var looks = card.Editor<AgentFormChoiceEditor>("looks");
            var threshold = card.Editor<AgentFormNumberEditor>("threshold");
            var accent = card.Editor<AgentFormColorEditor>("accent");
            var palette = card.Editor<AgentFormPaletteEditor>("palette");
            var hold = card.Editor<AgentFormDurationEditor>("hold");
            var font = card.Editor<AgentFormFontEditor>("font");
            var captions = card.Editor<AgentFormToggleEditor>("captions");
            var note = card.Editor<AgentFormTextEditor>("note");

            // Every field fits the narrow dock; images load or show a placeholder, and fonts preview in their own face.
            Assert.Multiple(() =>
            {
                Assert.That(card.Editors, Has.Count.EqualTo(8));
                foreach (AgentFormFieldEditor editor in card.Editors)
                {
                    // Help reaches keyboard and screen reader users through the input, not only the pointer's info glyph.
                    if (!string.IsNullOrWhiteSpace(editor.Field.Help))
                    {
                        Control[] focusable = editor
                            .Root.GetLogicalDescendants()
                            .OfType<Control>()
                            .Where(control => control.Focusable && control.Name != "InfoGlyph")
                            .ToArray();
                        Assert.That(focusable, Is.Not.Empty, editor.Field.Id);
                        Assert.That(
                            focusable.Select(Avalonia.Automation.AutomationProperties.GetHelpText),
                            Has.All.EqualTo(editor.Field.Help),
                            editor.Field.Id
                        );
                    }
                    Assert.That(editor.Root.Bounds.Width, Is.GreaterThan(100), editor.Field.Id);
                    Assert.That(
                        editor.Root.TranslatePoint(new Point(editor.Root.Bounds.Width, 0), card)!.Value.X,
                        Is.LessThanOrEqualTo(card.Bounds.Width + 0.5),
                        editor.Field.Id
                    );
                }
                Assert.That(
                    looks.OptionButtons.Select(button =>
                        button.TranslatePoint(new Point(button.Bounds.Width, 0), card)!.Value.X
                    ),
                    Has.All.LessThanOrEqualTo(card.Bounds.Width + 0.5)
                );
                Assert.That(looks.PlaceholderStates, Is.EqualTo(new[] { false, true }));
                Assert.That(font.InstalledStates, Is.EqualTo(new[] { true, false }));
                Assert.That(font.OptionNames[0].FontFamily.Name, Is.EqualTo(installedFont));
                Assert.That(threshold.Value, Is.EqualTo(-40));
                Assert.That(hold.Box.Text, Is.EqualTo("00:00:02.50"));
                Assert.That(card.SubmitButton.IsEffectivelyVisible, Is.True);
                Assert.That(card.Summary.IsVisible, Is.False);
            });
            HeadlessCapture.SaveIfRequested(view, CaptureFixture, "form-open-420");

            // Required fields block Submit with an inline error, and nothing is sent.
            hold.Box.Text = "";
            Click(card.SubmitButton);
            HeadlessTestHelpers.Render(2);
            Assert.Multiple(() =>
            {
                Assert.That(looks.Error, Is.EqualTo(AgentStrings.SurfaceFormRequiredError));
                Assert.That(accent.Error, Is.EqualTo(AgentStrings.SurfaceFormRequiredError));
                Assert.That(hold.Error, Is.EqualTo(AgentStrings.SurfaceFormRequiredError));
                Assert.That(font.Error, Is.EqualTo(AgentStrings.SurfaceFormRequiredError));
                Assert.That(threshold.Error, Is.Null);
                Assert.That(note.Error, Is.Null);
                Assert.That(
                    card.Editors.Where(editor => editor.Error is not null)
                        .Select(editor =>
                            editor
                                .Root.GetVisualDescendants()
                                .OfType<TextBlock>()
                                .Single(text => text.Name == "FormFieldError")
                                .IsEffectivelyVisible
                        ),
                    Has.All.True
                );
                Assert.That(UserMessages(), Is.EqualTo(1));
                Assert.That(card.IsCompleted, Is.False);
            });

            // A time that is not a timecode, or one out of range, is refused too.
            hold.Box.Text = "soon";
            Click(card.SubmitButton);
            Assert.That(hold.Error, Is.EqualTo(AgentStrings.SurfaceFormDurationInvalid));
            hold.Box.Text = "00:00:12.00";
            Click(card.SubmitButton);
            Assert.That(
                hold.Error,
                Is.EqualTo(
                    string.Format(
                        CultureInfo.CurrentCulture,
                        AgentStrings.SurfaceFormOutOfRange,
                        "00:00:00.50",
                        "00:00:10.00"
                    )
                )
            );
            Assert.That(UserMessages(), Is.EqualTo(1));

            // Fill in the form: slider (snapped to its step), color picker, multiple choice, duration, palette, font, toggle and text.
            threshold.Slider.Value = -12.4;
            Click(accent.Button);
            HeadlessTestHelpers.Render(2);
            Assert.That(accent.Flyout?.IsOpen, Is.True);
            accent.Flyout!.ColorPicker.SetColor(Color.FromUInt32(0xFF3366CC));
            accent.Flyout.Hide();
            looks.OptionButtons[2].IsChecked = true;
            looks.OptionButtons[3].IsChecked = true;
            hold.Box.Text = "00:00:03.25";
            Click(palette.AddButton);
            HeadlessTestHelpers.Render(2);
            Assert.That(palette.Flyout?.IsOpen, Is.True);
            palette.Flyout!.ColorPicker.SetColor(Color.FromUInt32(0xFF00AA55));
            palette.Flyout.Hide();
            font.Picker.SelectedIndex = 0;
            captions.Switch.IsChecked = true;
            note.Box.Text = "  Keep it short  ";
            HeadlessTestHelpers.Render(2);
            Assert.Multiple(() =>
            {
                Assert.That(threshold.Box.Value, Is.EqualTo(-10m));
                Assert.That(accent.Color, Is.EqualTo(0xFF3366CC));
                Assert.That(palette.Colors, Is.EqualTo(new uint[] { 0xFF112233, 0xFF00AA55 }));
                Assert.That(card.Editors.Select(editor => editor.Error), Has.All.Null);
            });

            // A draft in the composer is never replaced: Submit is refused and the form stays open.
            vm.Prompt = "My own draft";
            Click(card.SubmitButton);
            HeadlessTestHelpers.Render(3);
            Assert.Multiple(() =>
            {
                Assert.That(vm.Prompt, Is.EqualTo("My own draft"));
                Assert.That(card.IsCompleted, Is.False);
                Assert.That(card.SubmitButton.IsEnabled, Is.True);
                Assert.That(UserMessages(), Is.EqualTo(1));
            });
            vm.Prompt = null;

            Click(card.SubmitButton);
            await HeadlessTestHelpers.WaitUntilAsync(() => !vm.IsRunning && UserMessages() == 2);
            HeadlessTestHelpers.Render(3);
            string sent = vm.Timeline.OfType<AgentUserItem>().Last().Text;
            JsonObject values = ExtractJson(sent);
            Assert.Multiple(() =>
            {
                Assert.That(
                    sent,
                    Does.StartWith(
                        string.Format(CultureInfo.CurrentCulture, AgentStrings.SurfaceFormAnswersPrompt, Title)
                    )
                );
                Assert.That(sent, Does.Contain("- Silence threshold: -10 dB"));
                Assert.That(sent, Does.Contain("- Looks: Cool, Widescreen"));
                Assert.That(
                    values.Select(pair => pair.Key),
                    Is.EqualTo(new[] { "looks", "threshold", "accent", "palette", "hold", "font", "captions", "note" })
                );
                Assert.That(
                    values["looks"]!.AsArray().Select(id => id!.GetValue<string>()),
                    Is.EqualTo(new[] { "cool", "wide" })
                );
                Assert.That(values["threshold"]!.GetValueKind(), Is.EqualTo(JsonValueKind.Number));
                Assert.That(values["threshold"]!.GetValue<double>(), Is.EqualTo(-10));
                Assert.That(values["accent"]!.GetValue<string>(), Is.EqualTo("#FF3366CC"));
                Assert.That(
                    values["palette"]!.AsArray().Select(color => color!.GetValue<string>()),
                    Is.EqualTo(new[] { "#FF112233", "#FF00AA55" })
                );
                Assert.That(values["hold"]!.GetValue<double>(), Is.EqualTo(3.25));
                Assert.That(values["font"]!.GetValue<string>(), Is.EqualTo(installedFont));
                Assert.That(values["captions"]!.GetValueKind(), Is.EqualTo(JsonValueKind.True));
                Assert.That(values["note"]!.GetValue<string>(), Is.EqualTo("Keep it short"));
            });

            // The form collapses into its answers and cannot be sent again. Its state is saved after the send starts, so
            // the collapse can follow the sent message by a moment.
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return card.IsCompleted;
                },
                message: "The form did not complete after its answer was sent."
            );
            Assert.Multiple(() =>
            {
                Assert.That(card.IsCompleted, Is.True);
                Assert.That(card.Summary.IsEffectivelyVisible, Is.True);
                Assert.That(card.SubmitButton.IsEffectivelyVisible, Is.False);
                Assert.That(SummaryValues(card)["Accent color"], Is.EqualTo("#FF3366CC"));
                Assert.That(SummaryValues(card)["Hold"], Is.EqualTo("00:00:03.25"));
            });
            Click(card.SubmitButton);
            HeadlessTestHelpers.Render(2);
            Assert.That(UserMessages(), Is.EqualTo(2));
            HeadlessCapture.SaveIfRequested(view, CaptureFixture, "form-submitted-420");
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }

        // The thread keeps the answers; reopening it shows the summary and no Submit button.
        var entries = await workspace.Runtime.LoadTimelineAsync(workspace.ProjectPath, vm.SelectedThread!.Id);
        AgentUiSurfaceStateChanged state = entries.OfType<AgentUiSurfaceStateChanged>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(
                (state.SurfaceTurnId, state.ToolCallId, state.SurfaceId),
                Is.EqualTo((item.TurnId, "questions", "title-setup"))
            );
            Assert.That(state.SelectedOptionId, Is.Null);
            Assert.That(state.FormSkipped, Is.False);
            Assert.That(state.FormValues?.GetProperty("hold").GetDouble(), Is.EqualTo(3.25));
        });
        var restored = new AgentThreadTimeline();
        restored.Restore(entries);
        AgentSurfaceItem restoredItem = restored.Items.OfType<AgentSurfaceItem>().Single();
        Assert.That(restoredItem.Choices.FormResult, Is.Not.Null);

        var restoredView = new AgentSurfaceView { DataContext = restoredItem, Surface = restoredItem.Surface };
        var restoredWindow = new Window
        {
            Width = 420,
            Height = 900,
            RequestedThemeVariant = ThemeVariant.Dark,
            Content = restoredView,
        };
        try
        {
            restoredWindow.Show();
            HeadlessTestHelpers.Render(3);
            AgentFormCard card = restoredView.GetVisualDescendants().OfType<AgentFormCard>().Single();
            Assert.Multiple(() =>
            {
                Assert.That(card.IsCompleted, Is.True);
                Assert.That(card.Summary.IsEffectivelyVisible, Is.True);
                Assert.That(
                    restoredView
                        .GetVisualDescendants()
                        .OfType<Button>()
                        .Where(button =>
                            button.IsEffectivelyVisible && button.Name is "FormSubmitButton" or "FormSkipButton"
                        ),
                    Is.Empty
                );
                Assert.That(SummaryValues(card), Has.Count.EqualTo(8));
                Assert.That(SummaryValues(card)["Looks"], Is.EqualTo("Cool, Widescreen"));
                Assert.That(SummaryValues(card)["Burn in captions"], Is.EqualTo(AgentStrings.SurfaceFormOn));
            });
            HeadlessCapture.SaveIfRequested(restoredView, CaptureFixture, "form-restored-420");
        }
        finally
        {
            restoredWindow.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Skip_sends_a_short_note_and_the_reopened_thread_shows_the_form_as_skipped()
    {
        await using var workspace = new AgentTabTestWorkspace();
        var surface = new AgentUiSurface(
            "pacing",
            "Pacing",
            new AgentUiFormNode(
                [new AgentUiNumberField("gap", "Gap", 0, 500, 10, "ms", 120, Required: true)],
                SkipLabel: "Decide for me"
            )
        );
        workspace.Bridge.Script = (request, _) =>
        {
            if (request.Text == "Ask me")
                EmitPresentUi(workspace, request, surface, "pacing-call");
            return Task.CompletedTask;
        };

        using var vm = workspace.CreateWorkspace(workspace.Editor);
        await vm.InitializeAsync();
        vm.Prompt = "Ask me";
        await vm.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() =>
            !vm.IsRunning && vm.DisplayTimeline.OfType<AgentSurfaceItem>().Any()
        );

        var view = new AgentTabView { DataContext = vm };
        Window window = AgentTabViewTests.CreateDockWindow(view, ThemeVariant.Dark, 420, 900);
        try
        {
            window.Show();
            AgentFormCard card = await WaitForFormAsync(view);
            Assert.That(card.SkipButton.Content, Is.InstanceOf<StackPanel>());
            Assert.That(
                ((StackPanel)card.SkipButton.Content!).Children.OfType<TextBlock>().Single().Text,
                Is.EqualTo("Decide for me")
            );

            Click(card.SkipButton);
            string expected = AgentFormAnswers.BuildSkipPrompt("Pacing");
            await HeadlessTestHelpers.WaitUntilAsync(() =>
                !vm.IsRunning && vm.Timeline.OfType<AgentUserItem>().Any(user => user.Text == expected)
            );
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return card.IsCompleted;
                },
                message: "The form did not complete after it was skipped."
            );
            HeadlessTestHelpers.Render(2);
            Assert.Multiple(() =>
            {
                Assert.That(card.IsCompleted, Is.True);
                Assert.That(card.SubmitButton.IsEffectivelyVisible, Is.False);
                Assert.That(SummaryState(card), Is.EqualTo(AgentStrings.SurfaceFormSkipped));
                Assert.That(SummaryValues(card), Is.Empty);
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }

        var entries = await workspace.Runtime.LoadTimelineAsync(workspace.ProjectPath, vm.SelectedThread!.Id);
        AgentUiSurfaceStateChanged state = entries.OfType<AgentUiSurfaceStateChanged>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(state.FormSkipped, Is.True);
            Assert.That(state.FormValues, Is.Null);
        });
        var restored = new AgentThreadTimeline();
        restored.Restore(entries);
        AgentSurfaceItem restoredItem = restored.Items.OfType<AgentSurfaceItem>().Single();
        var restoredView = new AgentSurfaceView { DataContext = restoredItem, Surface = restoredItem.Surface };
        var restoredWindow = new Window
        {
            Width = 420,
            Height = 600,
            Content = restoredView,
        };
        try
        {
            restoredWindow.Show();
            HeadlessTestHelpers.Render(2);
            AgentFormCard card = restoredView.GetVisualDescendants().OfType<AgentFormCard>().Single();
            Assert.Multiple(() =>
            {
                Assert.That(card.IsCompleted, Is.True);
                Assert.That(SummaryState(card), Is.EqualTo(AgentStrings.SurfaceFormSkipped));
                Assert.That(card.SubmitButton.IsEffectivelyVisible, Is.False);
            });
        }
        finally
        {
            restoredWindow.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [Test]
    public void Durations_read_Beutl_timecodes_at_the_frame_rate()
    {
        var rate = new Rational(30, 1);
        Assert.Multiple(() =>
        {
            Assert.That(
                AgentFormAnswers.TryParseDuration("00:00:02.50", rate, out double a) ? a : double.NaN,
                Is.EqualTo(2.5)
            );
            Assert.That(
                AgentFormAnswers.TryParseDuration("00:00:02:15", rate, out double b) ? b : double.NaN,
                Is.EqualTo(2.5)
            );
            Assert.That(AgentFormAnswers.TryParseDuration("75f", rate, out double c) ? c : double.NaN, Is.EqualTo(2.5));
            Assert.That(
                AgentFormAnswers.TryParseDuration("2.5s", rate, out double d) ? d : double.NaN,
                Is.EqualTo(2.5)
            );
            Assert.That(AgentFormAnswers.TryParseDuration("1:05", rate, out double e) ? e : double.NaN, Is.EqualTo(65));
            Assert.That(
                AgentFormAnswers.TryParseDuration("00:00:02:15", new Rational(60, 1), out double f) ? f : double.NaN,
                Is.EqualTo(2.25)
            );
            Assert.That(AgentFormAnswers.TryParseDuration("+1m", rate, out double g) ? g : double.NaN, Is.EqualTo(60));
            Assert.That(AgentFormAnswers.TryParseDuration("soon", rate, out _), Is.False);
            Assert.That(AgentFormAnswers.TryParseDuration("-2s", rate, out _), Is.False);
            Assert.That(AgentFormAnswers.TryParseDuration("@intro", rate, out _), Is.False);
        });
    }

    [AvaloniaTest]
    public async Task Escape_and_shift_tab_in_a_field_stay_with_the_form()
    {
        await using var workspace = new AgentTabTestWorkspace
        {
            DefaultPermissionMode = AgentPermissionMode.Supervised,
        };
        var surface = new AgentUiSurface(
            "names",
            "Names",
            new AgentUiFormNode([new AgentUiTextField("title", "Title"), new AgentUiTextField("subtitle", "Subtitle")])
        );
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        workspace.Bridge.Script = async (request, ct) =>
        {
            if (request.Text != "Ask me")
                return;
            EmitPresentUi(workspace, request, surface, "names-call");
            await release.Task.WaitAsync(ct);
        };

        using var vm = workspace.CreateWorkspace(workspace.Editor);
        await vm.InitializeAsync();
        vm.Prompt = "Ask me";
        Task run = vm.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() =>
            vm.IsRunning && vm.DisplayTimeline.OfType<AgentSurfaceItem>().Any()
        );

        using var theme = AgentTabViewTests.UseDockTheme(ThemeVariant.Dark);
        var view = new AgentTabView { DataContext = vm };
        Window window = AgentTabViewTests.CreateDockWindow(view, ThemeVariant.Dark, 420, 720);
        try
        {
            window.Show();
            AgentFormCard card = await WaitForFormAsync(view);
            TextBox title = card.Editor<AgentFormTextEditor>("title").Box;
            TextBox subtitle = card.Editor<AgentFormTextEditor>("subtitle").Box;

            // A running turn: Escape in the field must not arm the stop shortcut.
            subtitle.Focus();
            Press(window, PhysicalKey.Escape);
            Assert.That(vm.ShowEscapeStopHint, Is.False);
            Assert.That(vm.IsRunning, Is.True);

            release.SetResult();
            await run.WaitAsync(TimeSpan.FromSeconds(10));
            HeadlessTestHelpers.Render(2);
            subtitle.Focus();
            Press(window, PhysicalKey.Tab, RawInputModifiers.Shift);
            Assert.That(title.IsKeyboardFocusWithin, Is.True);
            // The next presses walk focus back out of the card, and none of them may change the permission mode either.
            Press(window, PhysicalKey.Tab, RawInputModifiers.Shift);
            Press(window, PhysicalKey.Tab, RawInputModifiers.Shift);
            HeadlessCapture.SaveIfRequested(view, "agent-card-keys", "after-three-shift-tabs");
            Assert.That(vm.SelectedPermissionMode.Mode, Is.EqualTo(AgentPermissionMode.Supervised));

            // In the composer, Shift+Tab still cycles the permission mode.
            view.FocusComposer();
            Press(window, PhysicalKey.Tab, RawInputModifiers.Shift);
            await HeadlessTestHelpers.WaitUntilAsync(() =>
                vm.SelectedPermissionMode.Mode == AgentPermissionMode.AutoAcceptEdits
            );
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    private static void Press(Window window, PhysicalKey key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        window.KeyPressQwerty(key, modifiers);
        window.KeyReleaseQwerty(key, modifiers);
        HeadlessTestHelpers.Render(2);
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static string? SummaryState(AgentFormCard card) =>
        card.Summary.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Name == "FormSummaryState").Text;

    private static Dictionary<string, string?> SummaryValues(AgentFormCard card) =>
        card
            .Summary.GetVisualDescendants()
            .OfType<Grid>()
            .Where(grid => grid.Name == "FormSummaryRow")
            .ToDictionary(
                grid => grid.Children.OfType<TextBlock>().First().Text!,
                grid =>
                    grid.GetVisualDescendants()
                        .OfType<SelectableTextBlock>()
                        .Single(text => text.Name == "FormSummaryValue")
                        .Text
            );

    private static JsonObject ExtractJson(string message)
    {
        const string fence = "```json";
        int start = message.IndexOf(fence, StringComparison.Ordinal);
        Assert.That(start, Is.GreaterThanOrEqualTo(0), message);
        start += fence.Length;
        int end = message.IndexOf("```", start, StringComparison.Ordinal);
        Assert.That(end, Is.GreaterThan(start), message);
        return JsonNode.Parse(message[start..end])!.AsObject();
    }

    // A family the headless platform can draw, so its option previews in its own face.
    internal static string InstalledFontFamily()
    {
        IFontCollection fonts = FontManager.Current.SystemFonts;
        string? name = fonts
            .Select(family => family.Name)
            .FirstOrDefault(family =>
                family != MissingFont
                && fonts.TryGetGlyphTypeface(family, FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, out _)
            );
        Assume.That(name, Is.Not.Null, "No system font is installed.");
        return name!;
    }

    private static void EmitPresentUi(
        AgentTabTestWorkspace workspace,
        AgentTurnRequest request,
        AgentUiSurface surface,
        string toolCallId
    )
    {
        string envelope = JsonSerializer.Serialize(
            new
            {
                isSuccess = true,
                value = new
                {
                    uiVersion = AgentUiSurfaceLimits.CurrentSchemaVersion,
                    surface = AgentUiSurfaceCodec.ToJsonElement(surface),
                },
            }
        );
        var now = DateTimeOffset.UtcNow;
        workspace.Bridge.Emit(
            new AgentToolCallStarted(
                request.ThreadId,
                request.TurnId,
                now,
                toolCallId,
                "mcp__beutl__present_ui",
                "beutl"
            )
        );
        workspace.Bridge.Emit(
            new AgentToolCallCompleted(
                request.ThreadId,
                request.TurnId,
                now,
                toolCallId,
                AgentToolStatus.Completed,
                [new AgentToolOutput("text", envelope)]
            )
        );
        workspace.Bridge.Emit(
            new AgentAssistantMessageCompleted(request.ThreadId, request.TurnId, now, "A few questions first.")
        );
    }

    private static async Task<AgentFormCard> WaitForFormAsync(Visual view)
    {
        AgentFormCard? card = null;
        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            card = view.GetVisualDescendants()
                .OfType<AgentFormCard>()
                .FirstOrDefault(control => control.IsEffectivelyVisible);
            return card is not null;
        });
        await card!.ImagesLoaded;
        HeadlessTestHelpers.Render(3);
        return card;
    }

    private static string WritePng(string directory, string name, SKColor color)
    {
        string path = Path.Combine(directory, name);
        using var bitmap = new SKBitmap(320, 180);
        using (var canvas = new SKCanvas(bitmap))
            canvas.Clear(color);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using (var stream = File.Create(path))
            data.SaveTo(stream);
        return path;
    }

    [AvaloniaTest]
    public void Editors_keep_numbers_on_their_grid_answer_exact_defaults_and_leave_empty_answers_null()
    {
        var services = new AgentUiSurfaceServices(
            new AgentUiSurfaceChoices(),
            null,
            _ => Task.FromResult(false),
            (_, _, _) => Task.FromResult(false),
            () => new Rational(30, 1),
            null
        );

        // A grid that starts at 0.25 keeps its quarter even when Step is a whole number.
        var number = new AgentFormNumberEditor(
            new AgentUiNumberField("gain", "Gain", 0.25, 5.25, Step: 1, Default: 0.25)
        );
        Assert.That(number.GetValue()!.GetValue<double>(), Is.EqualTo(0.25));
        number.Slider.Value = 5.2;
        Assert.That(number.GetValue()!.GetValue<double>(), Is.EqualTo(5.25));

        // When the range is not a whole number of steps, the top stays on the grid rather than at Max.
        var thirds = new AgentFormNumberEditor(new AgentUiNumberField("count", "Count", 0, 11, Step: 3));
        thirds.Slider.Value = 11;
        Assert.That(thirds.GetValue()!.GetValue<double>(), Is.EqualTo(9));

        // A decimal Max that is a whole number of steps stays reachable despite floating-point error.
        var tenths = new AgentFormNumberEditor(new AgentUiNumberField("mix", "Mix", 0, 0.3, Step: 0.1));
        tenths.Slider.Value = 0.3;
        Assert.That(tenths.GetValue()!.GetValue<double>(), Is.EqualTo(0.3));

        // The box shows the default rounded to hundredths, but an untouched box answers the exact default.
        var duration = new AgentFormDurationEditor(new AgentUiDurationField("hold", "Hold", Default: 2.345), services);
        Assert.That(duration.GetValue()!.GetValue<double>(), Is.EqualTo(2.345));

        // Unanswered optional fields are null, as present_ui documents.
        var choice = new AgentFormChoiceEditor(
            new AgentUiChoiceField(
                "looks",
                "Looks",
                [new AgentUiChoiceOption("warm", "Warm"), new AgentUiChoiceOption("cool", "Cool")],
                Multiple: true
            )
        );
        var palette = new AgentFormPaletteEditor(new AgentUiPaletteField("palette", "Palette"));
        Assert.Multiple(() =>
        {
            Assert.That(choice.GetValue(), Is.Null);
            Assert.That(palette.GetValue(), Is.Null);
        });
    }
}
