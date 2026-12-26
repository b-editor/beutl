using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Language;
using Beutl.Testing.Headless;
using SkiaSharp;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class AgentOptionCompareCardTests
{
    private const string CaptureFixture = "agent-option-compare";
    private const string Looks = "Title card looks";

    [AvaloniaTest]
    public async Task Gallery_fits_the_dock_applies_options_and_keeps_the_choice_after_reload()
    {
        await using var workspace = new AgentTabTestWorkspace();
        var openedLinks = new List<AgentMarkdownLink>();
        workspace.OpenMarkdownLink = (link, _) =>
        {
            openedLinks.Add(link);
            return Task.FromResult(true);
        };
        string images = Directory.CreateDirectory(Path.Combine(workspace.Root, "renders")).FullName;
        var surface = new AgentUiSurface(
            "title-looks",
            Looks,
            new AgentUiOptionGalleryNode([
                new AgentUiOption(
                    "warm",
                    "Warm",
                    WritePng(images, "warm.png", SKColor.Parse("#d0773a")),
                    "Orange glow, soft shadow",
                    "A",
                    new AgentUiPromptAction("Use warm", "Apply the warm title look.")
                ),
                new AgentUiOption(
                    "cool",
                    "Cool",
                    new Uri(WritePng(images, "cool.png", SKColor.Parse("#3a73d0"))).AbsoluteUri,
                    "Blue tint",
                    Action: new AgentUiNavigateAction("Show", "beutl://time/2")
                ),
                new AgentUiOption(
                    "mono",
                    "Mono",
                    WritePng(images, "mono.png", SKColor.Parse("#8a8a8a")),
                    "Black and white"
                ),
                new AgentUiOption("missing", "Missing", Path.Combine(images, "gone.png"), "The render was deleted"),
            ])
        );
        var warmTurn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        workspace.Bridge.Script = (request, _) =>
        {
            if (request.Text == "Propose looks")
                EmitPresentUi(workspace, request, surface);
            return request.Text == "Apply the warm title look." ? warmTurn.Task : Task.CompletedTask;
        };

        using var vm = workspace.CreateWorkspace(workspace.Editor);
        await vm.InitializeAsync();
        vm.Prompt = "Propose looks";
        await vm.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() =>
            !vm.IsRunning && vm.DisplayTimeline.OfType<AgentSurfaceItem>().Any()
        );
        AgentSurfaceItem item = vm.DisplayTimeline.OfType<AgentSurfaceItem>().Single();

        using var theme = AgentTabViewTests.UseDockTheme(ThemeVariant.Dark);

        // Narrow dock: one column, and the deleted render shows the neutral placeholder.
        var narrowView = new AgentTabView { DataContext = vm };
        Window narrow = AgentTabViewTests.CreateDockWindow(narrowView, ThemeVariant.Dark, 420, 900);
        try
        {
            narrow.Show();
            AgentOptionGalleryCard card = await WaitForGalleryAsync(narrowView);
            Assert.Multiple(() =>
            {
                Assert.That(card.ColumnCount, Is.EqualTo(1));
                Assert.That(card.TileViews, Has.Count.EqualTo(4));
                Assert.That(card.TileViews.Select(tile => tile.Bounds.X).Distinct(), Has.Exactly(1).Items);
                Assert.That(card.PlaceholderStates, Is.EqualTo(new[] { false, false, false, true }));
                Assert.That(
                    card.TileViews.Select(tile => tile.TranslatePoint(new Point(tile.Bounds.Width, 0), card)!.Value.X),
                    Has.All.LessThanOrEqualTo(card.Bounds.Width + 0.5)
                );
            });
            HeadlessCapture.SaveIfRequested(narrowView, CaptureFixture, "option-gallery-420");
        }
        finally
        {
            narrow.Close();
            HeadlessTestHelpers.Settle();
        }

        var view = new AgentTabView { DataContext = vm };
        Window window = AgentTabViewTests.CreateDockWindow(view, ThemeVariant.Dark, 700, 900);
        try
        {
            window.Show();
            AgentOptionGalleryCard card = await WaitForGalleryAsync(view);
            Assert.Multiple(() =>
            {
                Assert.That(card.ColumnCount, Is.EqualTo(2));
                Assert.That(card.TileViews.Select(tile => tile.Bounds.X).Distinct(), Has.Exactly(2).Items);
                Assert.That(card.TileViews.Select(tile => tile.Bounds.Y).Distinct(), Has.Exactly(2).Items);
                Assert.That(TileStates(card), Is.All.EqualTo("open"));
            });

            // Apply sends the option's prompt and marks it chosen at once; the others are marked not chosen and stay
            // available while the agent works on the choice.
            ApplyButton(card, "Warm").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            // The other tiles are enabled again once Apply returns, a dispatcher pass after the choice is marked.
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return vm.IsRunning && TileStates(card)[0] == "chosen" && ApplyButton(card, "Cool").IsEnabled;
                },
                message: "The other options did not stay available while the agent worked on the choice."
            );
            warmTurn.TrySetResult();
            await HeadlessTestHelpers.WaitUntilAsync(() =>
                !vm.IsRunning
                && vm.Timeline.OfType<AgentUserItem>().Any(user => user.Text == "Apply the warm title look.")
            );
            HeadlessTestHelpers.Render(3);
            Assert.Multiple(() =>
            {
                Assert.That(TileStates(card), Is.EqualTo(new[] { "chosen", "not-chosen", "not-chosen", "not-chosen" }));
                Assert.That(ApplyButton(card, "Warm").IsEnabled, Is.False);
                Assert.That(Descendant<Border>(card.TileViews[0], "OptionChosenBadge").IsVisible, Is.True);
                Assert.That(Descendant<Border>(card.TileViews[1], "OptionChosenBadge").IsVisible, Is.False);
            });
            HeadlessCapture.SaveIfRequested(view, CaptureFixture, "option-gallery-chosen-700");

            // Navigate options open their link; an option without an action sends the selection back as a prompt.
            ApplyButton(card, "Cool").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTestHelpers.WaitUntilAsync(() => TileStates(card)[1] == "chosen");
            Assert.That(openedLinks.Select(link => link.Kind), Is.EqualTo(new[] { AgentMarkdownLinkKind.Time }));

            ApplyButton(card, "Mono").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            string selection = string.Format(
                CultureInfo.CurrentCulture,
                AgentStrings.SurfaceOptionPrompt,
                "Mono",
                "mono",
                Looks
            );
            // The option is marked once its choice is saved, which can land after the turn its prompt started has ended.
            await HeadlessTestHelpers.WaitUntilAsync(() =>
                !vm.IsRunning
                && vm.Timeline.OfType<AgentUserItem>().Any(user => user.Text == selection)
                && TileStates(card)[2] == "chosen"
            );
            HeadlessTestHelpers.Render(2);
            Assert.That(TileStates(card), Is.EqualTo(new[] { "not-chosen", "not-chosen", "chosen", "not-chosen" }));

            // A draft in the composer is never replaced, and the refused option is not marked.
            vm.Prompt = "My own draft";
            ApplyButton(card, "Missing").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            HeadlessTestHelpers.Render(3);
            Assert.Multiple(() =>
            {
                Assert.That(vm.Prompt, Is.EqualTo("My own draft"));
                Assert.That(TileStates(card)[2], Is.EqualTo("chosen"));
            });
            vm.Prompt = null;

            // A choice that reaches the item from elsewhere, such as another tab on this thread, shows at once.
            item.Choices.Choose("cool");
            HeadlessTestHelpers.Render(2);
            Assert.That(TileStates(card), Is.EqualTo(new[] { "not-chosen", "chosen", "not-chosen", "not-chosen" }));
        }
        finally
        {
            // A failed assertion must not leave the held turn running, or disposing the workspace waits for it.
            warmTurn.TrySetResult();
            window.Close();
            HeadlessTestHelpers.Settle();
        }

        // The thread keeps every applied option; replaying it shows the last one as chosen.
        var entries = await workspace.Runtime.LoadTimelineAsync(workspace.ProjectPath, vm.SelectedThread!.Id);
        Assert.That(
            entries
                .OfType<AgentUiSurfaceStateChanged>()
                .Select(entry => (entry.SurfaceTurnId, entry.ToolCallId, entry.SelectedOptionId)),
            Is.EqualTo(
                new[] { (item.TurnId, "looks", "warm"), (item.TurnId, "looks", "cool"), (item.TurnId, "looks", "mono") }
            )
        );
        var restored = new AgentThreadTimeline();
        restored.Restore(entries);
        AgentSurfaceItem restoredItem = restored.Items.OfType<AgentSurfaceItem>().Single();
        Assert.That(
            restoredItem.Choices.GetChosenOptionId((AgentUiOptionGalleryNode)restoredItem.Surface.Body),
            Is.EqualTo("mono")
        );

        var restoredView = new AgentSurfaceView { DataContext = restoredItem, Surface = restoredItem.Surface };
        var restoredWindow = new Window
        {
            Width = 700,
            Height = 900,
            RequestedThemeVariant = ThemeVariant.Dark,
            Content = restoredView,
        };
        try
        {
            restoredWindow.Show();
            HeadlessTestHelpers.Render(2);
            AgentOptionGalleryCard card = restoredView.GetVisualDescendants().OfType<AgentOptionGalleryCard>().Single();
            Assert.That(TileStates(card), Is.EqualTo(new[] { "not-chosen", "not-chosen", "chosen", "not-chosen" }));
        }
        finally
        {
            restoredWindow.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Nested_gallery_keeps_the_applied_option_after_thread_reload()
    {
        await using var workspace = new AgentTabTestWorkspace();
        workspace.OpenMarkdownLink = (_, _) => Task.FromResult(true);
        var image = WritePng(workspace.Root, "look.png", SKColors.Orange);
        var surface = new AgentUiSurface(
            "nested-looks",
            Looks,
            new AgentUiOptionGalleryNode([
                new AgentUiOption("warm", "Warm", image, Action: new AgentUiNavigateAction("Show", "beutl://time/2")),
                new AgentUiOption("cool", "Cool", image, Action: new AgentUiNavigateAction("Show", "beutl://time/3")),
            ])
        );
        workspace.Bridge.Script = (request, _) =>
        {
            EmitPresentUi(workspace, request, surface, parentToolCallId: "review");
            return Task.CompletedTask;
        };

        using var vm = workspace.CreateWorkspace(workspace.Editor);
        await vm.InitializeAsync();
        vm.Prompt = "Propose looks in a subagent";
        await vm.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() =>
            !vm.IsRunning && vm.Timeline.OfType<AgentToolItem>().Any(tool => tool.ToolCallId == "review")
        );
        var parent = vm.Timeline.OfType<AgentToolItem>().Single(tool => tool.ToolCallId == "review");
        var child = parent.Children.OfType<AgentToolItem>().Single();
        Assert.That(vm.DisplayTimeline.OfType<AgentSurfaceItem>(), Is.Empty);

        using var theme = AgentTabViewTests.UseDockTheme(ThemeVariant.Dark);
        var view = new AgentTabView { DataContext = vm };
        var window = AgentTabViewTests.CreateDockWindow(view, ThemeVariant.Dark, 700, 900);
        try
        {
            window.Show();
            vm.DisplayTimeline.OfType<AgentTurnWorkItem>().Single().IsExpanded = true;
            AgentToolView parentView = await WaitForToolViewAsync(view, parent);
            parentView.FindControl<Expander>("WorkExpander")!.IsExpanded = true;
            AgentToolView childView = await WaitForToolViewAsync(view, child);
            childView.FindControl<ToggleButton>("ToolToggle")!.IsChecked = true;
            AgentOptionGalleryCard card = await WaitForGalleryAsync(childView);
            ApplyButton(card, "Cool").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTestHelpers.WaitUntilAsync(() => TileStates(card)[1] == "chosen");
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }

        var entries = await workspace.Runtime.LoadTimelineAsync(workspace.ProjectPath, vm.SelectedThread!.Id);
        Assert.That(
            entries
                .OfType<AgentUiSurfaceStateChanged>()
                .Select(entry => (entry.SurfaceTurnId, entry.ToolCallId, entry.SurfaceId, entry.SelectedOptionId)),
            Is.EqualTo(new[] { (child.TurnId, "looks", "nested-looks", "cool") })
        );

        var restored = new AgentThreadTimeline();
        restored.Restore(entries);
        var restoredChild = restored
            .Items.OfType<AgentToolItem>()
            .Single(tool => tool.ToolCallId == "review")
            .Children.OfType<AgentToolItem>()
            .Single();
        var restoredView = new AgentSurfaceView { DataContext = restoredChild, Surface = restoredChild.RichSurface };
        var restoredWindow = new Window
        {
            Width = 700,
            Height = 900,
            Content = restoredView,
        };
        try
        {
            restoredWindow.Show();
            AgentOptionGalleryCard card = await WaitForGalleryAsync(restoredView);
            Assert.That(TileStates(card), Is.EqualTo(new[] { "not-chosen", "chosen" }));
        }
        finally
        {
            restoredWindow.Close();
            HeadlessTestHelpers.Settle();
        }

        static async Task<AgentToolView> WaitForToolViewAsync(Visual root, AgentToolItem item)
        {
            AgentToolView? tool = null;
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                tool = root.GetVisualDescendants()
                    .OfType<AgentToolView>()
                    .FirstOrDefault(view => view.IsEffectivelyVisible && ReferenceEquals(view.DataContext, item));
                return tool is not null;
            });
            return tool!;
        }
    }

    [AvaloniaTest]
    public async Task Compare_card_moves_its_split_by_drag_and_arrow_keys_and_shows_images_side_by_side()
    {
        string directory = Directory.CreateTempSubdirectory("agent-compare-").FullName;
        try
        {
            var before = SKColor.Parse("#c0392b");
            var after = SKColor.Parse("#2e86de");
            var surface = new AgentUiSurface(
                "grade",
                "Color grade",
                new AgentUiCompareNode(
                    new AgentUiCompareImage(WritePng(directory, "before.png", before), "Original"),
                    new AgentUiCompareImage(WritePng(directory, "after.png", after))
                )
            );

            using var theme = AgentTabViewTests.UseDockTheme(ThemeVariant.Dark);
            var view = new AgentSurfaceView { Surface = surface };
            var window = new Window
            {
                Width = 420,
                Height = 600,
                RequestedThemeVariant = ThemeVariant.Dark,
                Content = view,
            };
            try
            {
                window.Show();
                AgentCompareCard card = view.GetVisualDescendants().OfType<AgentCompareCard>().Single();
                await card.ImagesLoaded;
                await RenderUntilHitTestableAsync(window);
                AgentCompareSlider slider = card.Slider;
                Assert.Multiple(() =>
                {
                    Assert.That(slider.Before, Is.Not.Null);
                    Assert.That(slider.After, Is.Not.Null);
                    Assert.That(slider.Split, Is.EqualTo(0.5));
                    Assert.That(card.ShowsPlaceholder, Is.False);
                    Assert.That(card.IsSideBySide, Is.False);
                    // 16:9 images keep their shape.
                    Assert.That(slider.Bounds.Height, Is.EqualTo(slider.Bounds.Width * 9 / 16).Within(1));
                });

                // Dragging moves the divider with the pointer, and only while the button is held.
                Point At(double fraction) =>
                    slider
                        .TranslatePoint(new Point(slider.Bounds.Width * fraction, slider.Bounds.Height / 2), window)!
                        .Value;
                window.MouseMove(At(0.5));
                window.MouseDown(At(0.25), MouseButton.Left);
                Assert.That(slider.Split, Is.EqualTo(0.25).Within(0.01));
                window.MouseMove(At(0.8), RawInputModifiers.LeftMouseButton);
                Assert.That(slider.Split, Is.EqualTo(0.8).Within(0.01));
                window.MouseUp(At(0.8), MouseButton.Left);
                window.MouseMove(At(0.1));
                Assert.That(slider.Split, Is.EqualTo(0.8).Within(0.01));
                Assert.That(slider.IsFocused, Is.True);

                window.KeyPress(Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft, null);
                Assert.That(slider.Split, Is.EqualTo(0.8 - AgentCompareSlider.KeyStep).Within(0.01));
                window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
                window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
                Assert.That(slider.Split, Is.EqualTo(0.8 + AgentCompareSlider.KeyStep).Within(0.01));
                window.KeyPress(Key.Home, RawInputModifiers.None, PhysicalKey.Home, null);
                Assert.That(slider.Split, Is.EqualTo(0));

                // The before image is drawn left of the divider and the after image right of it.
                slider.Split = 0.5;
                HeadlessTestHelpers.Render(2);
                using (WriteableBitmap frame = window.CaptureRenderedFrame()!)
                {
                    Assert.Multiple(() =>
                    {
                        Assert.That(PixelAt(frame, At(0.25)), Is.EqualTo(Rgb(before)));
                        Assert.That(PixelAt(frame, At(0.75)), Is.EqualTo(Rgb(after)));
                    });
                }
                HeadlessCapture.SaveIfRequested(view, CaptureFixture, "compare-split-420");

                card.ModeToggle.IsChecked = true;
                HeadlessTestHelpers.Render(2);
                Assert.Multiple(() =>
                {
                    Assert.That(card.IsSideBySide, Is.True);
                    Assert.That(slider.IsEffectivelyVisible, Is.False);
                    Assert.That(
                        card.GetVisualDescendants()
                            .OfType<Button>()
                            .Where(button =>
                                button.IsEffectivelyVisible && AutomationProperties.GetName(button) is "Original"
                            )
                            .Select(button => button.Bounds.Width),
                        Has.Exactly(1).GreaterThan(100)
                    );
                });
                HeadlessCapture.SaveIfRequested(view, CaptureFixture, "compare-side-by-side-420");
            }
            finally
            {
                window.Close();
                HeadlessTestHelpers.Settle();
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task Compare_card_shows_a_placeholder_for_an_image_it_cannot_open()
    {
        string directory = Directory.CreateTempSubdirectory("agent-compare-missing-").FullName;
        try
        {
            string notAnImage = Path.Combine(directory, "notes.png");
            await File.WriteAllTextAsync(notAnImage, "not a png");
            var surface = new AgentUiSurface(
                "grade",
                "Color grade",
                new AgentUiCompareNode(
                    new AgentUiCompareImage(WritePng(directory, "before.png", SKColors.Gray)),
                    new AgentUiCompareImage(notAnImage)
                )
            );

            var view = new AgentSurfaceView { Surface = surface };
            var window = new Window
            {
                Width = 420,
                Height = 600,
                Content = view,
            };
            try
            {
                window.Show();
                AgentCompareCard card = view.GetVisualDescendants().OfType<AgentCompareCard>().Single();
                await card.ImagesLoaded;
                HeadlessTestHelpers.Render(2);
                Assert.Multiple(() =>
                {
                    Assert.That(card.Slider.Before, Is.Not.Null);
                    Assert.That(card.Slider.After, Is.Null);
                    Assert.That(card.ShowsPlaceholder, Is.True);
                });
            }
            finally
            {
                window.Close();
                HeadlessTestHelpers.Settle();
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task A_gallery_inside_a_tool_row_resolves_relative_images_and_keeps_long_badges_short()
    {
        string directory = Directory.CreateTempSubdirectory("agent-gallery-nested-").FullName;
        try
        {
            WritePng(directory, "warm.png", SKColors.Orange);
            WritePng(directory, "cool.png", SKColors.SteelBlue);
            var surface = new AgentUiSurface(
                "looks",
                "Looks",
                new AgentUiOptionGalleryNode([
                    new AgentUiOption("warm", "Warm", "warm.png", Badge: new string('W', 64)),
                    new AgentUiOption("cool", "Cool", "cool.png"),
                ])
            );
            // A card inside a tool row has the tool, not a promoted surface item, as its DataContext.
            var tool = new AgentToolItem(
                new AgentToolCallStarted(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, "t", "Task")
            )
            {
                ProjectDirectory = directory,
            };

            var view = new AgentSurfaceView { DataContext = tool, Surface = surface };
            var window = new Window
            {
                Width = 420,
                Height = 700,
                Content = view,
            };
            try
            {
                window.Show();
                AgentOptionGalleryCard card = await WaitForGalleryAsync(view);
                Border badge = Descendant<Border>(card, "OptionBadge");
                TextBlock title = card.GetVisualDescendants().OfType<TextBlock>().First(text => text.Text == "Warm");
                Assert.Multiple(() =>
                {
                    Assert.That(card.PlaceholderStates, Is.EqualTo(new[] { false, false }));
                    Assert.That(badge.Bounds.Width, Is.LessThanOrEqualTo(120));
                    Assert.That(title.Bounds.Width, Is.GreaterThan(20));
                });

                // The choice belongs to the tool: the same view bound to another tool shows nothing chosen, and binding it
                // back to the first tool shows that tool's choice again.
                tool.SurfaceChoices.Choose("warm");
                card = await WaitForGalleryAsync(view);
                Assert.That(TileStates(card), Is.EqualTo(new[] { "chosen", "not-chosen" }));
                var other = new AgentToolItem(
                    new AgentToolCallStarted(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, "u", "Task")
                )
                {
                    ProjectDirectory = directory,
                };
                view.DataContext = other;
                view.Surface = null;
                view.Surface = surface;
                card = await WaitForGalleryAsync(view);
                Assert.That(TileStates(card), Is.EqualTo(new[] { "open", "open" }));
                view.DataContext = tool;
                view.Surface = null;
                view.Surface = surface;
                card = await WaitForGalleryAsync(view);
                Assert.That(TileStates(card), Is.EqualTo(new[] { "chosen", "not-chosen" }));
            }
            finally
            {
                window.Close();
                HeadlessTestHelpers.Settle();
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void EmitPresentUi(
        AgentTabTestWorkspace workspace,
        AgentTurnRequest request,
        AgentUiSurface surface,
        string? parentToolCallId = null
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
        if (parentToolCallId is not null)
            workspace.Bridge.Emit(
                new AgentToolCallStarted(request.ThreadId, request.TurnId, now, parentToolCallId, "Task")
            );
        workspace.Bridge.Emit(
            new AgentToolCallStarted(
                request.ThreadId,
                request.TurnId,
                now,
                "looks",
                "mcp__beutl__present_ui",
                "beutl",
                ParentToolCallId: parentToolCallId
            )
        );
        workspace.Bridge.Emit(
            new AgentToolCallCompleted(
                request.ThreadId,
                request.TurnId,
                now,
                "looks",
                AgentToolStatus.Completed,
                [new AgentToolOutput("text", envelope)],
                ParentToolCallId: parentToolCallId
            )
        );
        if (parentToolCallId is not null)
            workspace.Bridge.Emit(
                new AgentToolCallCompleted(
                    request.ThreadId,
                    request.TurnId,
                    now,
                    parentToolCallId,
                    AgentToolStatus.Completed
                )
            );
        workspace.Bridge.Emit(
            new AgentAssistantMessageCompleted(request.ThreadId, request.TurnId, now, "Pick a look.")
        );
    }

    private static async Task<AgentOptionGalleryCard> WaitForGalleryAsync(Visual view)
    {
        AgentOptionGalleryCard? card = null;
        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            card = view.GetVisualDescendants()
                .OfType<AgentOptionGalleryCard>()
                .FirstOrDefault(control => control.IsEffectivelyVisible);
            return card is not null;
        });
        await card!.PreviewsLoaded;
        HeadlessTestHelpers.Render(3);
        return card;
    }

    private static async Task RenderUntilHitTestableAsync(Window window) =>
        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return window.InputHitTest(new Point(window.Bounds.Width / 2, 20)) is not null;
        });

    private static string[] TileStates(AgentOptionGalleryCard card) =>
        card
            .TileViews.Select(tile =>
                tile.Classes.Contains(AgentOptionGalleryCard.ChosenClass) ? "chosen"
                : tile.Classes.Contains(AgentOptionGalleryCard.NotChosenClass) ? "not-chosen"
                : "open"
            )
            .ToArray();

    private static Button ApplyButton(AgentOptionGalleryCard card, string title) =>
        Descendant<Button>(
            card.TileViews.Single(tile => AutomationProperties.GetName(tile) == title),
            "OptionApplyButton"
        );

    private static T Descendant<T>(Visual root, string name)
        where T : Control => root.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);

    private static (int R, int G, int B) Rgb(SKColor color) => (color.Red, color.Green, color.Blue);

    private static (int R, int G, int B) PixelAt(WriteableBitmap frame, Point point) =>
        HeadlessTestHelpers.ReadPixel(frame, new PixelPoint((int)point.X, (int)point.Y));

    // A 16:9 PNG of one color with a lighter band, so captures show which image is where.
    internal static string WritePng(string directory, string name, SKColor color)
    {
        string path = Path.Combine(directory, name);
        using var bitmap = new SKBitmap(480, 270);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(color);
            var band = new SKColor(
                (byte)Math.Min(255, color.Red + 50),
                (byte)Math.Min(255, color.Green + 50),
                (byte)Math.Min(255, color.Blue + 50)
            );
            using var paint = new SKPaint { Color = band };
            canvas.DrawRect(0, 200, 480, 30, paint);
        }
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using (var stream = File.Create(path))
            data.SaveTo(stream);
        return path;
    }
}
