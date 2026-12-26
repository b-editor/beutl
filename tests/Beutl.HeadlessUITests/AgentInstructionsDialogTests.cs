using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Language;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class AgentInstructionsDialogTests
{
    [AvaloniaTest]
    public async Task The_instructions_are_kept_where_agents_read_them_and_reach_an_open_session_with_its_next_turn()
    {
        await using var stage = new Stage();
        // Only a session with an ID can be taken up again.
        stage.Workspace.Bridge.Script = (request, _) =>
        {
            stage.Workspace.Bridge.Emit(
                new AgentSessionStateChanged(
                    request.ThreadId,
                    request.TurnId,
                    DateTimeOffset.UtcNow,
                    AgentSessionState.Open,
                    "session"
                )
            );
            return Task.CompletedTask;
        };
        await stage.Model.InitializeAsync();
        await stage.SendAsync("Cut the pauses");
        await stage.OpenAsync();
        Assert.Multiple(() =>
        {
            Assert.That(stage.IsEnabled("PrimaryButton"), Is.False);
            Assert.That(stage.IsShown("DraftButton"), Is.True);
            Assert.That(stage.IsShown("ImportIntoClaudeFile"), Is.False);
        });

        stage.Window.KeyTextInput("- Titles are white");
        // A new line, and not the button that Enter presses elsewhere.
        stage.Press(PhysicalKey.Enter);
        stage.Window.KeyTextInput("The logo stays");
        HeadlessTestHelpers.Render(2);
        Assert.That((stage.IsEnabled("PrimaryButton"), stage.IsShown("DraftButton")), Is.EqualTo((true, false)));
        await stage.CloseWithAsync("PrimaryButton");
        Assert.That(File.ReadAllText(stage.FilePath), Is.EqualTo("- Titles are white\n- The logo stays\n"));

        Assert.That(stage.Workspace.Bridge.ClosedSessions, Is.Empty);
        await stage.SendAsync("Add the credits");
        Assert.That(stage.Workspace.Bridge.ClosedSessions, Has.Count.EqualTo(1));

        await stage.OpenAsync();
        Assert.That(stage.Editor!.Text, Is.EqualTo("- Titles are white\n- The logo stays\n"));
        Assert.That(stage.IsEnabled("PrimaryButton"), Is.False);
        stage.Press(PhysicalKey.Escape);
        await stage.WaitClosedAsync();
    }

    [AvaloniaTest]
    public async Task Only_Cancel_throws_away_what_was_written()
    {
        await using var stage = new Stage();
        await stage.Model.InitializeAsync();
        await stage.OpenAsync();
        stage.Window.KeyTextInput("The logo stays");
        stage.Press(PhysicalKey.Escape);
        stage.Press(PhysicalKey.Enter);
        await Task.Delay(400);
        HeadlessTestHelpers.Render(2);
        Assert.That(stage.Editor?.Text?.ReplaceLineEndings("\n"), Is.EqualTo("The logo stays\n"));

        await stage.CloseWithAsync("CloseButton");
        Assert.That(File.Exists(stage.FilePath), Is.False);
    }

    [AvaloniaTest]
    public async Task A_version_from_elsewhere_is_replaced_only_after_a_word()
    {
        await using var stage = new Stage();
        File.WriteAllText(stage.FilePath, "- Mine\n");
        await stage.Model.InitializeAsync();
        await stage.OpenAsync();
        stage.Editor!.Text = "- Mine, too\n";
        File.WriteAllText(stage.FilePath, "- The agent's\n");
        HeadlessTestHelpers.Render(2);
        stage.Click("PrimaryButton");
        await HeadlessTestHelpers.WaitUntilAsync(() => stage.IsShown("ProblemBar"));
        Assert.That(stage.Find<FAInfoBar>("ProblemBar")!.Message, Is.EqualTo(AgentStrings.ProjectInstructionsChanged));
        Assert.That(File.ReadAllText(stage.FilePath), Is.EqualTo("- The agent's\n"));

        await stage.CloseWithAsync("PrimaryButton");
        Assert.That(File.ReadAllText(stage.FilePath), Is.EqualTo("- Mine, too\n"));
    }

    [AvaloniaTest]
    public async Task The_agent_can_be_asked_to_draft_what_is_empty()
    {
        await using var stage = new Stage();
        await stage.Model.InitializeAsync();
        stage.Model.Prompt = "The music stays.";
        await stage.OpenAsync();
        await stage.CloseWithAsync("DraftButton");
        await HeadlessTestHelpers.WaitUntilAsync(() =>
            stage.View.GetVisualDescendants().OfType<AgentComposerPromptBox>().Single().IsFocused
        );
        Assert.Multiple(() =>
        {
            Assert.That(
                stage.Model.Prompt,
                Is.EqualTo("The music stays.\n\n" + AgentStrings.DraftProjectInstructionsPrompt)
            );
            Assert.That(stage.Workspace.Submissions, Is.Empty);
            Assert.That(File.Exists(stage.FilePath), Is.False);
        });
    }

    [AvaloniaTest]
    public async Task A_CLAUDE_file_that_hides_the_instructions_can_import_them()
    {
        await using var stage = new Stage();
        string claude = Path.Combine(stage.Workspace.Root, "CLAUDE.md");
        File.WriteAllText(stage.FilePath, "- The logo stays\n");
        File.WriteAllText(claude, "Answer in Japanese.\n");
        await stage.Model.InitializeAsync();
        await stage.OpenAsync();
        Assert.That(
            (stage.IsShown("ImportIntoClaudeFile"), stage.IsEnabled("PrimaryButton")),
            Is.EqualTo((true, true))
        );
        stage.Click("ImportIntoClaudeFile");
        Assert.That(stage.IsEnabled("PrimaryButton"), Is.False, "There is nothing to save.");
        stage.Click("ImportIntoClaudeFile");
        await stage.CloseWithAsync("PrimaryButton");
        Assert.That(File.ReadAllText(claude), Is.EqualTo("Answer in Japanese.\n\n@AGENTS.md\n"));

        await stage.OpenAsync();
        Assert.That(stage.IsShown("ImportIntoClaudeFile"), Is.False);
    }

    [AvaloniaTest]
    public async Task What_cannot_be_read_is_told_in_the_tab()
    {
        await using var stage = new Stage();
        File.WriteAllBytes(stage.FilePath, [0x83, 0x89, 0x83, 0x78]);
        await stage.Model.InitializeAsync();
        stage.ClickMenu();
        await HeadlessTestHelpers.WaitUntilAsync(() => stage.Model.Diagnostic is not null);
        Assert.That(stage.Dialog, Is.Null);
    }

    private sealed class Stage : IAsyncDisposable
    {
        public Stage()
        {
            Model = Workspace.CreateWorkspace(Workspace.Editor);
            View = new AgentTabView { DataContext = Model };
            Window = AgentTabViewTests.CreateDockWindow(View, Avalonia.Styling.ThemeVariant.Dark, 760, 620);
            Window.Show();
            HeadlessTestHelpers.Render(5);
        }

        public AgentTabTestWorkspace Workspace { get; } = new();
        public AgentTabViewModel Model { get; }
        public AgentTabView View { get; }
        public Window Window { get; }
        public string FilePath => Path.Combine(Workspace.Root, "AGENTS.md");
        public AgentInstructionsDialog? Dialog =>
            Window.GetVisualDescendants().OfType<AgentInstructionsDialog>().SingleOrDefault();
        public AgentComposerPromptBox? Editor => Find<AgentComposerPromptBox>("Editor");

        public T? Find<T>(string name)
            where T : Control =>
            Dialog?.GetVisualDescendants().OfType<T>().SingleOrDefault(control => control.Name == name);

        public bool IsShown(string name) => Find<Control>(name) is { IsEffectivelyVisible: true };

        public bool IsEnabled(string name) => Find<Control>(name) is { IsEffectivelyEnabled: true };

        public async Task SendAsync(string text)
        {
            Model.Prompt = text;
            await Model.SendAsync();
        }

        public void ClickMenu()
        {
            HeadlessTestHelpers.Render(3);
            var actions = View.GetVisualDescendants()
                .OfType<Button>()
                .Single(button => button.Name == "ThreadActionsButton");
            HeadlessTestHelpers.Click(actions, move: true, ticks: 5);
            var item = ((MenuFlyout)actions.Flyout!)
                .Items.OfType<MenuItem>()
                .Single(item => Equals(item.Header, AgentStrings.ProjectInstructions));
            HeadlessTestHelpers.Click(item, move: true, ticks: 5);
        }

        public async Task OpenAsync()
        {
            ClickMenu();
            await HeadlessTestHelpers.WaitUntilAsync(() => Editor is { IsFocused: true });
            // It grows into place.
            await Task.Delay(300);
            HeadlessTestHelpers.Render(3);
        }

        public void Press(PhysicalKey key)
        {
            Window.KeyPressQwerty(key, RawInputModifiers.None);
            Window.KeyReleaseQwerty(key, RawInputModifiers.None);
        }

        public void Click(string name) => HeadlessTestHelpers.Click(Find<Control>(name)!, move: true, ticks: 3);

        public async Task CloseWithAsync(string button)
        {
            Click(button);
            await WaitClosedAsync();
        }

        public Task WaitClosedAsync() => HeadlessTestHelpers.WaitUntilAsync(() => Dialog is null);

        public async ValueTask DisposeAsync()
        {
            Window.Close();
            HeadlessTestHelpers.Settle();
            Model.Dispose();
            await Workspace.DisposeAsync();
        }
    }
}
