using System.Reactive.Linq;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Agents;
using Beutl.Animation;
using Beutl.Editor;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using TextBlock = Beutl.Graphics.Shapes.TextBlock;

namespace Beutl.HeadlessUITests;

// What the Agent tab tells of the edits of a turn: by element, and as the frame before and after them.
[TestFixture]
[NonParallelizable]
public sealed class AgentTurnChangesTests
{
    [AvaloniaTest]
    public async Task ATurnTellsWhatItChangedByElementAndAClickGoesThere()
    {
        await using var agent = await SceneAgent.OpenAsync("Teaser");
        var window = new Window
        {
            Content = new EditView { DataContext = agent.Editor },
            Width = 1440,
            Height = 900,
            RequestedThemeVariant = ThemeVariant.Dark,
        };
        window.Show();
        try
        {
            AgentHistoryItem item = await agent.EditAsync(
                () => agent.Text.Size.Value = 80,
                () => agent.Text.Size.Value = 120,
                () => (agent.Move.X.Value, agent.Move.Y.Value) = (230, 170),
                () => agent.Scene.Children.Remove(agent.Logo)
            );
            Assert.That(item.Summary, Is.EqualTo(string.Format(AgentStrings.TurnChangeCount, 2, 3)));
            Assert.That(
                Read(item),
                Is.EqualTo(
                    new[]
                    {
                        "Title 0:00.0–0:04.0",
                        $"{Name<TextBlock>("Size")} 48 → 120",
                        $"{Name<TextBlock>("Transform")} › {GraphicsStrings.Position} (40, 24) → (230, 170)",
                        $"Logo 0:05.0–0:08.0 {Strings.VersionChange_Removed}",
                    }
                )
            );

            var tab = agent.Tab;
            Button? Row(AgentTurnChangeRow row) =>
                window.GetVisualDescendants().OfType<Button>().FirstOrDefault(button => button.DataContext == row);
            ToggleButton? toggle = null;
            await HeadlessTestHelpers.WaitUntilAsync(() =>
                (
                    toggle = window
                        .GetVisualDescendants()
                        .OfType<ToggleButton>()
                        .SingleOrDefault(button => button.Name == "HistoryToggle")
                )
                    is not null
            );
            await SettleAsync();
            HeadlessTestHelpers.Click(toggle!, move: true, ticks: 3);
            await HeadlessTestHelpers.WaitUntilAsync(() => Row(item.Rows[^1]) is not null);
            await item.PicturesShown;
            await SettleAsync();
            window
                .GetVisualDescendants()
                .OfType<AgentTimelineView>()
                .Single()
                .FindControl<ScrollViewer>("TimelineScroll")!
                .ScrollToEnd();
            await SettleAsync();
            HeadlessCapture.SaveIfRequested(window, nameof(AgentTurnChangesTests), "list");

            var selection = agent.Editor.GetRequiredService<IEditorSelection>();
            var clock = agent.Editor.GetRequiredService<IEditorClock>();
            clock.Seek(MediaTime.FromSeconds(9));
            HeadlessTestHelpers.Click(Row(item.Rows[1])!, move: true, ticks: 3);
            await SettleAsync();
            Assert.Multiple(() =>
            {
                Assert.That(selection.SelectedObject.Value, Is.SameAs(agent.Title));
                Assert.That(
                    clock.CurrentTime.Value,
                    Is.LessThan(agent.Title.Range.End),
                    "The playhead goes to the element."
                );
                Assert.That(tab.IsSelected.Value, Is.True, "The next change is a click away.");
            });

            // What is gone is shown where it was.
            var timeline = agent.Editor.FindToolTab<TimelineTabViewModel>()!;
            (TimeRange, int?)? shown = null;
            using (
                timeline
                    .PendingLocate.Where(place => place is not null)
                    .Subscribe(place => shown = (place!.Value.Item1, place.Value.Item2))
            )
            {
                HeadlessTestHelpers.Click(Row(item.Rows[3])!, move: true, ticks: 3);
                await HeadlessTestHelpers.WaitUntilAsync(() => shown is not null);
            }
            Assert.That(shown, Is.EqualTo((agent.Logo.Range, (int?)agent.Logo.ZIndex.Value)));
            Assert.That(clock.CurrentTime.Value, Is.EqualTo(agent.Logo.Start.Value));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task EditsAreToldAsTheyComeOut()
    {
        await using var agent = await SceneAgent.OpenAsync("Kinds");
        string size = Name<TextBlock>("Size"),
            effect = Name<TextBlock>("FilterEffect");
        async Task Check(string[] rows, params Action[] edits) =>
            Assert.That(Read(await agent.EditAsync(edits)).Skip(1), Is.EqualTo(rows));

        await Check([$"{Name<TextBlock>("Fill")} › {Name<SolidColorBrush>("Color")} #FF0000 → #4D8EE0"], () =>
            ((SolidColorBrush)agent.Text.Fill.Value!).Color.Value = Color.Parse("#4D8EE0")
        );
        await Check(
            [
                $"{string.Format(Strings.VersionChange_ReplacedFormat, effect)} {Name<FilterEffectGroup>()} → {Name<Blur>()}",
            ],
            () => agent.Text.FilterEffect.Value = new Blur()
        );
        await Check(
            [$"{Strings.Name} Title → Headline", $"{effect} › {Name<Blur>("Sigma")} 0, 0 → 4, 4"],
            () => ((Blur)agent.Text.FilterEffect.Value!).Sigma.Value = new(4, 4),
            () => agent.Title.Name.Value = "Headline"
        );
        await Check(
            [$"{effect} › {Strings.VersionChange_Enabled} {Strings.VersionChange_On} → {Strings.VersionChange_Off}"],
            () => agent.Text.FilterEffect.Value!.IsEnabled.Value = false
        );
        await Check([string.Format(Strings.VersionChange_AnimationAddedFormat, size)], () =>
        {
            var animation = new KeyFrameAnimation<float>();
            animation.KeyFrames.Add(new KeyFrame<float> { Value = { Value = 10 } });
            animation.KeyFrames.Add(
                new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = 20 } }
            );
            agent.Text.Size.SetKeyFrameAnimation(animation);
        });
        await Check([$"{size} {Strings.VersionChange_KeyFrameValueChanged} 20 → 55"], () =>
            ((KeyFrame<float>)agent.Text.Size.GetKeyFrameAnimation()!.KeyFrames[1]).Value.Value = 55
        );
        await Check(
            [$"{Strings.VersionChange_Moved} 0:00.0 → 0:01.5", $"{Strings.VersionChange_MovedToLayer} 1 → 5"],
            () => agent.Title.Start.Value = MediaTime.FromSeconds(1.5),
            () => agent.Title.ZIndex.Value = 5
        );
        // X alone moved, and the two are still one position. One that is animated stands alone.
        await Check([$"{Name<TextBlock>("Transform")} › {GraphicsStrings.Position} (40, 24) → (50, 24)"], () =>
            agent.Move.X.Value = 50
        );
        agent.Move.Y.SetKeyFrameAnimation(new KeyFrameAnimation<float> { KeyFrames = { new KeyFrame<float>() } });
        await Check([$"{Name<TextBlock>("Transform")} › {Name<TranslateTransform>("X")} 50 → 60"], () =>
            agent.Move.X.Value = 60
        );
        // With a second object, what is changed says whose it is.
        await Check(
            [
                string.Format(Strings.VersionChange_AddedFormat, Name<RectShape>()),
                $"{Name<TextBlock>()} › {Name<TextBlock>("Spacing")} 0 → 3",
            ],
            () => agent.Title.AddObject(new RectShape()),
            () => agent.Text.Spacing.Value = 3
        );

        AgentHistoryItem ofScene = await agent.EditAsync(
            () => agent.Scene.FrameSize.Value = new PixelSize(360, 640),
            () => agent.Scene.Markers.Add(new SceneMarker(MediaTime.FromSeconds(3), "Drop"))
        );
        Assert.That(ofScene.Summary, Is.EqualTo(string.Format(AgentStrings.TurnEditCount, 2)));
        Assert.That(
            Read(ofScene),
            Is.EqualTo(
                new[]
                {
                    Strings.VersionChange_SceneSection,
                    $"Drop {Strings.VersionChange_MarkerAdded}",
                    $"{Strings.FrameSize} 640, 360 → 360, 640",
                }
            )
        );

        // What comes to nothing in the end is not worth a list.
        var subtitle = new Element
        {
            Name = { Value = "Subtitle" },
            Length = { Value = MediaTime.FromSeconds(1) },
            Uri = agent.NewElementUri(),
        };
        AgentHistoryItem nothing = await agent.EditAsync(
            () => agent.Scene.Children.Add(subtitle),
            () => agent.Scene.Children.Remove(subtitle)
        );
        Assert.That(
            (nothing.HasChanges, nothing.Summary),
            Is.EqualTo((false, string.Format(AgentStrings.TurnEditCount, 2)))
        );

        AgentHistoryItem many = await agent.EditAsync(() =>
        {
            for (int index = 0; index < 40; index++)
            {
                agent.Scene.Children.Add(
                    new Element
                    {
                        Name = { Value = $"Dot {index}" },
                        Start = { Value = MediaTime.FromSeconds(index * 0.1) },
                        Length = { Value = MediaTime.FromSeconds(1) },
                        ZIndex = { Value = 10 + index },
                        Uri = agent.NewElementUri(),
                    }
                );
            }
        });
        Assert.Multiple(() =>
        {
            Assert.That(many.Summary, Is.EqualTo(string.Format(AgentStrings.TurnChangeCount, 40, 40)));
            Assert.That(many.Rows, Has.Count.EqualTo(30));
            Assert.That(
                (many.HasMoreChanges, many.MoreChanges),
                Is.EqualTo((true, string.Format(AgentStrings.MoreHistoryChanges, 10)))
            );
        });
    }

    [AvaloniaTest]
    public async Task WhatTheUserEditsMeanwhileIsNotTheAgents()
    {
        await using var agent = await SceneAgent.OpenAsync("Meanwhile");
        AgentHistoryItem item = await agent.RunAsync(async request =>
        {
            await agent.Workspace.EditAsync(request, agent.Editor, () => agent.Text.Size.Value = 80);
            agent.Logo.ZIndex.Value = 7;
            agent.Editor.HistoryManager.Commit("Move to layer 7");
            await agent.Workspace.EditAsync(request, agent.Editor, () => agent.Text.Size.Value = 90);
        });
        Assert.That(Read(item), Is.EqualTo(new[] { "Title 0:00.0–0:04.0", $"{Name<TextBlock>("Size")} 48 → 90" }));
    }

    [AvaloniaTest]
    public async Task ThePicturesShowTheMomentThatChangedAndGoWithTheHistoryOfTheScene()
    {
        await using var agent = await SceneAgent.OpenAsync("Pictures");
        var clock = agent.Editor.GetRequiredService<IEditorClock>();
        clock.Seek(MediaTime.FromSeconds(1));
        AgentHistoryItem item = await agent.EditAsync(() =>
            ((SolidColorBrush)((RectShape)agent.Logo.Objects[0]).Fill.Value!).Color.Value = Colors.Blue
        );
        // What comes after the turn does not show in its pictures.
        ((SolidColorBrush)((RectShape)agent.Logo.Objects[0]).Fill.Value!).Color.Value = Colors.Lime;
        agent.Editor.HistoryManager.Commit("Recolor");
        Assert.That(item.Pictures, Is.Null);
        item.IsExpanded = true;
        AgentTurnPictures pictures = item.Pictures!;
        Assert.That(
            (pictures.Before.FrameWidth, pictures.Before.FrameHeight, pictures.Before.IsDrawn),
            Is.EqualTo((640, 360, false))
        );
        await item.PicturesShown;
        Assert.Multiple(() =>
        {
            Assert.That(
                pictures.After.Label,
                Is.EqualTo($"{AgentStrings.SurfaceCompareAfter} · 0:06.5"),
                "The middle of the logo, which the playhead is not on."
            );
            Assert.That(ColorAtCenter(pictures.Before), Is.EqualTo((255, 0, 0)));
            Assert.That(ColorAtCenter(pictures.After), Is.EqualTo((0, 0, 255)));
        });

        // At the playhead, if it shows there as well.
        clock.Seek(MediaTime.FromSeconds(5.5));
        item = await agent.EditAsync(() => ((RectShape)agent.Logo.Objects[0]).Width.Value = 300);
        item.IsExpanded = true;
        await item.PicturesShown;
        Assert.That(item.Pictures!.After.Label, Does.EndWith("0:05.5"));

        // Something that was moved or trimmed looks the same where it still is.
        clock.Seek(MediaTime.FromSeconds(0.5));
        await ExpectMomentAsync("0:05.5", () => agent.Logo.Start.Value = MediaTime.FromSeconds(6));
        await ExpectMomentAsync("0:02.5", () => agent.Title.Length.Value = MediaTime.FromSeconds(1));
        agent.Title.Length.Value = MediaTime.FromSeconds(6.5);
        agent.Editor.HistoryManager.Commit("Lengthen");
        // Both are there from 6 s to 6.5 s only.
        await ExpectMomentAsync(
            "0:06.2",
            () => agent.Text.Size.Value = 90,
            () => ((RectShape)agent.Logo.Objects[0]).Width.Value = 100
        );
        // A layer hides what is on it.
        var layer = new TimelineLayer { ZIndex = { Value = agent.Logo.ZIndex.Value }, IsVideoMuted = { Value = true } };
        await ExpectMomentAsync("0:07.5", () => agent.Scene.Layers.Add(layer));
        agent.Scene.Layers.Remove(layer);
        // The length of a shadow is not that of the element.
        var shadow = new FlatShadow { Length = { Value = 20 }, Brush = { Value = new SolidColorBrush(Colors.White) } };
        ((RectShape)agent.Logo.Objects[0]).FilterEffect.Value = shadow;
        Element[] dots =
        [
            .. Enumerable.Range(0, 7).Select(index => agent.Add($"Dot {index}", new RectShape(), index * 0.5, 0.5, 10)),
        ];
        agent.Editor.HistoryManager.Commit("Add a shadow and dots");
        clock.Seek(MediaTime.FromSeconds(8));
        await ExpectMomentAsync(
            "0:08.0",
            [() => shadow.Length.Value = 80, .. dots.Select(dot => (Action)(() => dot.Name.Value += "!"))]
        );

        // A name looks the same.
        item = await agent.EditAsync(() => agent.Logo.Name.Value = "Mark");
        item.IsExpanded = true;
        await item.PicturesShown;
        Assert.That((item.Pictures, item.HasChanges), Is.EqualTo(((AgentTurnPictures?)null, true)));

        // As after a restart: the thread has the list, and nothing is left to draw.
        using var again = agent.Workspace.Host.CreateWorkspace(agent.Editor)!;
        await again.InitializeAsync();
        agent.Workspace.Host.ForgetTurn(item.TurnId!.Value);
        AgentHistoryItem stored = again.Timeline.OfType<AgentHistoryItem>().Last();
        Assert.That(Read(stored), Is.EqualTo(Read(item)));
        stored.IsExpanded = true;
        await stored.PicturesShown;
        Assert.That(stored.Pictures, Is.Null);

        async Task ExpectMomentAsync(string time, params Action[] edits)
        {
            AgentHistoryItem row = await agent.EditAsync(edits);
            row.IsExpanded = true;
            await row.PicturesShown;
            Assert.That(row.Pictures?.After.Label, Is.EqualTo($"{AgentStrings.SurfaceCompareAfter} · {time}"));
        }
    }

    // As when the editor of one has closed during the turn.
    [Test]
    public void ATurnOfWhichOnlySomeScenesAreDescribedKeepsTheNamesOfItsEdits()
    {
        AgentHistoryItem Create(params AgentTurnSceneEdits[] scenes) =>
            new(
                new AgentTurnHistoryRecorded(
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    DateTimeOffset.UtcNow,
                    3,
                    ["Move title", "Agent edit", "Agent edit"],
                    scenes
                ),
                "Opening",
                new(_ => Task.CompletedTask, _ => { }, _ => null, _ => Task.FromResult<AgentTurnFrames?>(null))
            );
        var described = new AgentTurnSceneEdits(
            "Opening",
            2,
            Guid.NewGuid().ToString(),
            [],
            [new(Guid.NewGuid().ToString(), "Title", AgentElementStatus.Added, 0, 1, 0, [])],
            1,
            1
        );
        AgentHistoryItem all = Create(described),
            some = Create(described, new AgentTurnSceneEdits("End card", 1));
        Assert.Multiple(() =>
        {
            Assert.That((all.Rows.Count, all.Changes.Count), Is.EqualTo((1, 0)));
            Assert.That((some.Rows.Count, some.Changes.Count, some.HasMoreChanges), Is.EqualTo((0, 3, false)));
            Assert.That(some.Summary, Does.Contain("3").And.Contain("End card"));
        });
    }

    private static (int R, int G, int B) ColorAtCenter(AgentTurnPicture picture)
    {
        using var stream = new MemoryStream();
        picture.Preview!.Load()!.Save(stream);
        using SKBitmap bitmap = SKBitmap.Decode(stream.ToArray());
        SKColor color = bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2);
        // JPEG changes the colors a little.
        return (color.Red / 250 * 255, color.Green / 250 * 255, color.Blue / 250 * 255);
    }

    private static string[] Read(AgentHistoryItem item) =>
        [
            .. item.Rows.Select(row =>
                row switch
                {
                    AgentChangedSceneRow scene => $"[{scene.Name}]",
                    AgentChangedElementRow element => string.Join(
                        " ",
                        new[] { element.Name, element.Span, element.Badge }.OfType<string>()
                    ),
                    _ => ((AgentChangeRow)row).Description,
                }
            ),
        ];

    private static string Name<T>(string? property = null) =>
        property is null
            ? TypeDisplayHelpers.GetLocalizedName(typeof(T))
            : TypeDisplayHelpers.GetLocalizedName(
                typeof(T).GetProperty(property, BindingFlags.Public | BindingFlags.Instance)!
            );

    // Waits until what has come into the tab stands still.
    private static async Task SettleAsync()
    {
        await Task.Delay(500);
        HeadlessTestHelpers.Render(10);
    }

    // A scene with a title and, later, a logo, and an agent that edits it as its tools would.
    private sealed class SceneAgent : IAsyncDisposable
    {
        public required AgentEditorTestWorkspace Workspace { get; init; }
        public required Scene Scene { get; init; }
        public required EditViewModel Editor { get; init; }
        public required AgentTabViewModel Tab { get; init; }
        public Element Title { get; private set; } = null!;
        public TextBlock Text { get; } =
            new()
            {
                Text = { Value = "Out now" },
                Size = { Value = 48 },
                Fill = { Value = new SolidColorBrush(Colors.Red) },
                Transform = { Value = new TranslateTransform(40, 24) },
            };
        public TranslateTransform Move => (TranslateTransform)Text.Transform.Value!;
        public Element Logo { get; private set; } = null!;

        public static async Task<SceneAgent> OpenAsync(string name)
        {
            TestGpu.RequireAnyDevice();
            var (_, scene, editor) = await TestShell.OpenNewSceneAsync(
                name,
                640,
                360,
                duration: MediaTime.FromSeconds(12)
            );
            var workspace = new AgentEditorTestWorkspace("agent-changes");
            editor.DockHost.OpenToolTabFromExtension(AgentTabExtension.Instance, target: null);
            var tab = editor.FindToolTab<AgentTabViewModel>()!;
            await tab.InitializeAsync();
            await HeadlessTestHelpers.WaitUntilAsync(() => tab.SelectedProvider?.IsAvailable == true);
            var agent = new SceneAgent
            {
                Workspace = workspace,
                Scene = scene,
                Editor = editor,
                Tab = tab,
            };
            agent.Title = agent.Add("Title", agent.Text, 0, 4, 1);
            agent.Logo = agent.Add(
                "Logo",
                new RectShape
                {
                    Width = { Value = 200 },
                    Height = { Value = 200 },
                    Fill = { Value = new SolidColorBrush(Colors.Red) },
                },
                5,
                3,
                2
            );
            editor.HistoryManager.Commit("Set up the scene");
            return agent;
        }

        public Element Add(string name, EngineObject content, double start, double length, int layer)
        {
            var element = new Element
            {
                Name = { Value = name },
                Start = { Value = MediaTime.FromSeconds(start) },
                Length = { Value = MediaTime.FromSeconds(length) },
                ZIndex = { Value = layer },
                Uri = NewElementUri(),
            };
            element.AddObject(content);
            Scene.Children.Add(element);
            return element;
        }

        public Uri NewElementUri() =>
            new(Path.Combine(Path.GetDirectoryName(Scene.Uri!.LocalPath)!, $"{Guid.NewGuid():N}.belm"));

        // The row of a turn that makes these edits, each on its own.
        public Task<AgentHistoryItem> EditAsync(params Action[] edits) =>
            RunAsync(request => Workspace.EditAsync(request, Editor, edits));

        public async Task<AgentHistoryItem> RunAsync(Func<AgentTurnRequest, Task> work)
        {
            int before = Tab.Timeline.OfType<AgentHistoryItem>().Count();
            Workspace.Bridge.Script = async (request, _) =>
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => work(request));
            Tab.Prompt = "Go on";
            await Tab.SendAsync();
            await HeadlessTestHelpers.WaitUntilAsync(() =>
                Tab.Timeline.OfType<AgentHistoryItem>().Count() == before + 1
            );
            return Tab.Timeline.OfType<AgentHistoryItem>().Last();
        }

        public ValueTask DisposeAsync() => Workspace.DisposeAsync();
    }
}
