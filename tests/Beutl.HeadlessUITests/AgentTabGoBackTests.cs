using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Services;
using Beutl.Testing.Headless;
using Moq;

namespace Beutl.HeadlessUITests;

// Regenerate response, Edit from here and Fork from here in a thread whose turns edited the scene.
public sealed class AgentTabGoBackTests
{
    private static readonly string[] s_changes = ["Element 'Title' (TextBlock): Size 72 -> 120"];

    [AvaloniaTest]
    public async Task RegenerateAsksWhatBecomesOfTheSceneOnlyWhenTheTurnLeftEditsInIt()
    {
        using var ui = new AgentTabPhase5Tests.JapaneseDock();
        await using var workspace = new AgentTabTestWorkspace { TransactionCount = 2 };
        using var model = workspace.CreateWorkspace(workspace.Editor);
        var requests = Answer(workspace.Bridge, "タイトルを 120 px にして、中央に置きました。");
        AgentTurnEdits? edits = null;
        workspace.TurnEdits = _ => edits;
        await model.InitializeAsync();
        var (view, window) = Open(model);
        try
        {
            async Task<Guid> Retried(int count)
            {
                await HeadlessTestHelpers.WaitUntilAsync(() => requests.Count == count && !model.IsRunning);
                HeadlessTestHelpers.Render(4);
                return requests[^1].TurnId;
            }
            model.Prompt = "タイトルを大きくして";
            await model.SendAsync();
            Guid turn = await Retried(1);

            Click(RetryButton(view));
            turn = await Retried(2);
            Assert.That(
                (workspace.RevertedTurns.Count, requests[^1].KeptEdits),
                Is.EqualTo((0, (IReadOnlyList<string>?)null)),
                "The user had undone the edits, so nothing is asked and nothing is told."
            );

            edits = new(1, 2, s_changes, null);
            var menu = OpenMenu(RetryButton(view));
            Capture(window, "go-back-retry");
            Assert.That(
                Items(menu),
                Is.EqualTo(
                    new[]
                    {
                        (AgentStrings.RetryTurnRevertingScene, (string?)null, true),
                        (AgentStrings.RetryTurnKeepingScene, null, true),
                    }
                )
            );
            Click((Control)menu.Items[0]!);
            Guid reverted = turn;
            turn = await Retried(3);
            Assert.Multiple(() =>
            {
                Assert.That(menu.IsOpen, Is.False);
                Assert.That(workspace.RevertedTurns, Is.EqualTo(new[] { new[] { reverted } }));
                Assert.That(workspace.ForgottenTurns, Does.Contain(reverted));
                Assert.That(requests[^1].KeptEdits, Is.Null);
                Assert.That(requests.Select(request => request.Text), Is.All.EqualTo("タイトルを大きくして"));
                Assert.That(model.Timeline.OfType<AgentUserItem>().Single().TurnId, Is.EqualTo(turn));
            });

            edits = edits with { Obstacle = AgentStrings.SceneEditedSinceTurn };
            menu = OpenMenu(RetryButton(view));
            Capture(window, "go-back-retry-blocked");
            Assert.That(
                Items(menu)[0],
                Is.EqualTo((AgentStrings.RetryTurnRevertingScene, AgentStrings.SceneEditedSinceTurn, false))
            );
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            HeadlessTestHelpers.Render(4);
            Assert.That(
                (menu.IsOpen, requests.Count, model.IsRunning),
                Is.EqualTo((false, 3, false)),
                "Closing the menu does nothing."
            );

            menu = OpenMenu(RetryButton(view));
            Click((Control)menu.Items[1]!);
            await Retried(4);
            Assert.Multiple(() =>
            {
                Assert.That(workspace.RevertedTurns, Has.Count.EqualTo(1));
                Assert.That(requests[^1].KeptEdits, Is.EqualTo(s_changes));
            });
        }
        finally
        {
            Close(window);
        }
    }

    [AvaloniaTest]
    public async Task EditFromHereTakesTheEditsOfEveryLaterTurnAndAForkIsToldOfThem()
    {
        using var ui = new AgentTabPhase5Tests.JapaneseDock();
        await using var workspace = new AgentTabTestWorkspace { TransactionCount = 2 };
        using var model = workspace.CreateWorkspace(workspace.Editor);
        var requests = Answer(workspace.Bridge, "変更しました。");
        workspace.TurnEdits = turns =>
        {
            var left = turns
                .Where(turn => !workspace.RevertedTurns.Any(ids => ids.Contains(turn.TurnId!.Value)))
                .ToArray();
            return left.Length == 0
                ? null
                : new(
                    left.Length,
                    left.Sum(turn => turn.TransactionCount),
                    [.. left.Select(turn => $"edit of {turn.TurnId}")],
                    null
                );
        };
        await model.InitializeAsync();
        foreach (string prompt in new[] { "タイトルを追加して", "タイトルを大きくして", "終わりにフェードを付けて" })
        {
            model.Prompt = prompt;
            await model.SendAsync();
        }
        var (view, window) = Open(model);
        try
        {
            Guid[] turns = [.. requests.Select(request => request.TurnId)];
            var source = model.SelectedThread!;

            // A fork asks nothing: its source still has the later turns. The agent learns what they left in the scene.
            await model.ForkFromMessageAsync(model.Timeline.OfType<AgentAssistantItem>().First());
            model.Prompt = "字幕も付けて";
            await model.SendAsync();
            Assert.Multiple(() =>
            {
                Assert.That(workspace.RevertedTurns, Is.Empty);
                Assert.That(requests[^1].KeptEdits, Is.EqualTo(turns[1..].Select(turn => $"edit of {turn}")));
            });
            await model.SelectThreadAsync(source);
            HeadlessTestHelpers.Render(4);
            var second = model.Timeline.OfType<AgentUserItem>().ElementAt(1);
            var menu = OpenMenu(Find<Button>(view, "EditUserMessage", second));
            Capture(window, "go-back-edit");
            Assert.That(
                Items(menu),
                Is.EqualTo(
                    new[]
                    {
                        (
                            AgentStrings.EditFromHereRevertingScene,
                            string.Format(AgentStrings.TurnEditsToUndo, 2, 4),
                            true
                        ),
                        (AgentStrings.EditFromHereKeepingScene, (string?)null, true),
                    }
                )
            );
            Click((Control)menu.Items[0]!);
            await HeadlessTestHelpers.WaitUntilAsync(() => model.SelectedThread?.Id != source.Id && model.CanManage);
            Assert.Multiple(() =>
            {
                Assert.That(workspace.RevertedTurns.Single(), Is.EquivalentTo(turns[1..]));
                Assert.That(model.Prompt, Is.EqualTo("タイトルを大きくして"));
                Assert.That(model.Timeline.OfType<AgentUserItem>().Select(item => item.TurnId), Is.EqualTo(turns[..1]));
                Assert.That(model.SelectedThread!.KeptEdits, Is.Null);
            });
        }
        finally
        {
            Close(window);
        }
    }

    [AvaloniaTest]
    public async Task WhatTheAgentDidByItselfAfterATurnLeavesTheConversationWithIt()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        var bridge = workspace.Bridge;
        var turns = new List<Guid>();
        AgentBackgroundWorkChanged Work(Guid thread, bool waitsForTurn) =>
            new(thread, null, DateTimeOffset.UtcNow, [], waitsForTurn);
        bridge.Script = (request, _) =>
        {
            turns.Add(request.TurnId);
            bridge.Emit(Work(request.ThreadId, waitsForTurn: false));
            bridge.Emit(
                new AgentAssistantMessageCompleted(
                    request.ThreadId,
                    request.TurnId,
                    DateTimeOffset.UtcNow,
                    "Done.",
                    Guid.NewGuid().ToString()
                )
            );
            return Task.CompletedTask;
        };
        await model.InitializeAsync();
        model.Prompt = "Render the intro and place it";
        await model.SendAsync();
        bridge.Emit(Work(model.SelectedThread!.Id, waitsForTurn: true));
        await HeadlessTestHelpers.WaitUntilAsync(() => turns.Count == 2 && !model.IsRunning);

        await model.RetryMessageAsync(model.Timeline.OfType<AgentAssistantItem>().First());
        await HeadlessTestHelpers.WaitUntilAsync(() => turns.Count == 3 && !model.IsRunning);
        Assert.That(workspace.ForgottenTurns, Is.EquivalentTo(turns[..2]));
    }

    [AvaloniaTest]
    public async Task AConversationStaysWhenItsSceneCouldNotGoBack()
    {
        var notifications = new AgentTabPhase5Tests.RecordingNotifications();
        var editor = new Mock<IEditorContext>();
        editor.Setup(context => context.GetService(typeof(INotificationService))).Returns(notifications);
        await using var workspace = new AgentTabTestWorkspace { Editor = editor.Object, TransactionCount = 1 };
        using var model = workspace.CreateWorkspace(workspace.Editor);
        var requests = Answer(workspace.Bridge, "Done.");
        workspace.TurnEdits = _ => new(1, 1, s_changes, null);
        await model.InitializeAsync();
        model.Prompt = "Enlarge the title";
        await model.SendAsync();

        // Another agent edits the scene while the menu is open.
        workspace.RevertResult = AgentTurnRevertResult.HistoryChanged;
        await model.AskToRetry(model.Timeline.OfType<AgentAssistantItem>().Single())!.RevertAsync();
        await model.AskToEditFrom(model.Timeline.OfType<AgentUserItem>().Single())!.RevertAsync();
        Assert.Multiple(() =>
        {
            Assert.That(notifications.Items.Count(item => item.Message == AgentStrings.HistoryChanged), Is.EqualTo(2));
            Assert.That(requests, Has.Count.EqualTo(1));
            Assert.That(model.Timeline.OfType<AgentUserItem>().Single().TurnId, Is.EqualTo(requests[0].TurnId));
            Assert.That(model.IsRunning, Is.False);
        });
    }

    private static List<AgentTurnRequest> Answer(AgentTabTestBridge bridge, string text)
    {
        var requests = new List<AgentTurnRequest>();
        bridge.Script = (request, _) =>
        {
            requests.Add(request);
            bridge.Emit(
                new AgentAssistantMessageCompleted(
                    request.ThreadId,
                    request.TurnId,
                    DateTimeOffset.UtcNow,
                    text,
                    Guid.NewGuid().ToString()
                )
            );
            return Task.CompletedTask;
        };
        return requests;
    }

    private static Button RetryButton(Control view) =>
        view.GetVisualDescendants()
            .OfType<Button>()
            .Single(button => button is { Name: "RetryAssistantMessage", IsEffectivelyVisible: true });

    private static T Find<T>(Control root, string name, object dataContext)
        where T : Control =>
        root.GetVisualDescendants()
            .OfType<T>()
            .First(control => control.Name == name && ReferenceEquals(control.DataContext, dataContext));

    private static MenuFlyout OpenMenu(Button button)
    {
        Click(button);
        var menu = (MenuFlyout)FlyoutBase.GetAttachedFlyout(button)!;
        Assert.That(menu.IsOpen, Is.True);
        return menu;
    }

    private static (string? Label, string? Detail, bool IsEnabled)[] Items(MenuFlyout menu) =>
        [
            .. menu
                .Items.OfType<MenuItem>()
                .Select(item =>
                {
                    var texts = ((StackPanel)item.Header!)
                        .Children.OfType<TextBlock>()
                        .Select(text => text.Text)
                        .ToArray();
                    return (texts[0], texts.ElementAtOrDefault(1), item.IsEffectivelyEnabled);
                }),
        ];

    private static (AgentTabView View, Window Window) Open(AgentTabViewModel model)
    {
        var view = new AgentTabView { DataContext = model };
        var window = AgentTabViewTests.CreateDockWindow(view, ThemeVariant.Dark, 390, 610);
        window.Show();
        HeadlessTestHelpers.Render(5);
        return (view, window);
    }

    private static void Close(Window window)
    {
        window.Close();
        HeadlessTestHelpers.Settle();
    }

    private static void Click(Control control)
    {
        FrameClock.SkipMotion(TopLevel.GetTopLevel(control)!);
        HeadlessTestHelpers.Click(control, move: true, ticks: 4);
    }

    private static void Capture(Window window, string name)
    {
        HeadlessTestHelpers.Render(6);
        HeadlessCapture.SaveIfRequested(window, string.Empty, name);
    }
}
