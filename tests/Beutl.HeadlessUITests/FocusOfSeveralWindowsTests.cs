using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.VersionControl.Views;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

// Avalonia has one focus for all windows. What asks in one of them must not get what the user types in another (#5304).
[TestFixture, NonParallelizable]
public sealed class FocusOfSeveralWindowsTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);

    private TextBox _textInFirst = null!;
    private TextBox _textInSecond = null!;
    private Window _first = null!;
    private Window _second = null!;

    private void ShowWindows()
    {
        _textInFirst = new TextBox();
        _textInSecond = new TextBox();
        _first = new Window
        {
            Content = _textInFirst,
            Width = 600,
            Height = 400,
        };
        _second = new Window
        {
            Content = _textInSecond,
            Width = 600,
            Height = 400,
        };
        WindowFocusGuard.Add(_first);
        WindowFocusGuard.Add(_second);
        _first.Show();
        _second.Show();
        HeadlessTestHelpers.Settle();
        GoTo(_first);
        _textInFirst.Focus();
        GoTo(_second);
        _textInSecond.Focus();
    }

    [TearDown]
    public void TearDown()
    {
        _first?.Close();
        _second?.Close();
        (_first, _second) = (null!, null!);
    }

    [AvaloniaTest]
    public async Task A_question_gets_the_keys_once_the_user_comes_to_its_window()
    {
        ShowWindows();
        var dialog = new FAContentDialog
        {
            PrimaryButtonText = "Yes",
            CloseButtonText = "No",
            DefaultButton = FAContentDialogButton.Primary,
        };
        Task<FAContentDialogResult> answer = dialog.ShowForAsync(_first);
        HeadlessTestHelpers.Render(3);

        Type(_second, "a");
        Press(_second, PhysicalKey.Enter);
        Assert.Multiple(() =>
        {
            Assert.That(_textInSecond.Text, Is.EqualTo("a"));
            Assert.That(answer.IsCompleted, Is.False);
        });

        GoTo(_first);
        Press(_first, PhysicalKey.Enter);
        Assert.That(await AnswerAsync(answer), Is.EqualTo(FAContentDialogResult.Primary));

        // It goes on where it was in this window, and not in the one the user came from.
        Type(_first, "b");
        Assert.That((_textInFirst.Text, _textInSecond.Text), Is.EqualTo(("b", "a")));
        GoTo(_second);
        Type(_second, "c");
        Assert.That((_textInFirst.Text, _textInSecond.Text), Is.EqualTo(("b", "ac")));
    }

    [AvaloniaTest]
    public async Task The_prompt_for_the_Git_identity_gets_the_keys_once_the_user_comes_to_its_window()
    {
        ShowWindows();
        var flyout = new VersionControlPickerFlyout();
        Task<VersionControlIdentityInput?> answer = flyout.ShowIdentityAsync(
            _textInFirst,
            "Title",
            "Name",
            "Email",
            "",
            "me@example.com",
            CancellationToken.None
        );
        HeadlessTestHelpers.Render(3);

        Type(_second, "a");
        Assert.That((_textInSecond.Text, flyout.PrimaryTextBox.Text), Is.EqualTo(("a", "")));

        GoTo(_first);
        Type(_first, "Me");
        flyout
            .Presenter!.GetVisualDescendants()
            .OfType<Button>()
            .Single(button => button.Name == "AcceptButton")
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.That(
            await answer.WaitAsync(s_timeout),
            Is.EqualTo(new VersionControlIdentityInput("Me", "me@example.com"))
        );
    }

    // It gives the focus back when it closes, as when the work that asks is canceled.
    [AvaloniaTest]
    public async Task A_question_that_goes_by_itself_leaves_the_keys_where_the_user_is()
    {
        ShowWindows();
        GoTo(_first);
        var dialog = new FAContentDialog { CloseButtonText = "No" };
        Task<FAContentDialogResult> answer = dialog.ShowForAsync(_first);
        HeadlessTestHelpers.Render(3);
        GoTo(_second);

        dialog.Hide();
        await AnswerAsync(answer);

        Type(_second, "a");
        Assert.That((_textInFirst.Text, _textInSecond.Text), Is.EqualTo((null as string, "a")));
        GoTo(_first);
        Type(_first, "b");
        Assert.That((_textInFirst.Text, _textInSecond.Text), Is.EqualTo(("b", "a")));
    }

    // The windows that belong to a main window share the keys with it, and nothing changes for those that have nothing to do with one.
    [AvaloniaTest]
    public void The_focus_goes_on_to_every_other_window()
    {
        ShowWindows();
        TextBox inTool = new(),
            inStranger = new();
        Window tool = new() { Content = inTool },
            stranger = new() { Content = inStranger };
        tool.Show(_first);
        stranger.Show();
        HeadlessTestHelpers.Settle();
        try
        {
            GoTo(_second, tool, stranger);
            Assert.That(inTool.Focus(), Is.False, "It belongs to the first window.");
            Assert.That(inStranger.Focus(), Is.True);

            GoTo(tool, stranger);
            Assert.That(_textInFirst.Focus(), Is.True);
        }
        finally
        {
            stranger.Close();
        }
    }

    // The windows as App makes them, and the presentation, whose keys end it.
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_main_window_asks_without_taking_the_keys_of_the_one_the_user_is_in(bool isPresenting)
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2, asInApp: true);
        MainViewModel asking = windows[0];
        await TwoMainWindows.OpenProjectAsync(asking, TwoMainWindows.WriteProject("asking"));
        Window used = windows.WindowOf(windows[1]);
        if (isPresenting)
        {
            var presentation = new PresentationWindow(TwoMainWindows.EditorOf(asking).Player);
            presentation.ShowOnScreen(windows.WindowOf(asking), null, fullscreen: false);
            used = presentation;
        }

        var text = new TextBox();
        used.Content = text;
        windows.GoTo(used);
        HeadlessTestHelpers.Render();
        Assert.That(text.Focus(), Is.True);

        var dialog = new FAContentDialog { CloseButtonText = "No" };
        Task<FAContentDialogResult> answer = dialog.ShowForAsync(asking.EditorService);
        HeadlessTestHelpers.Render(3);

        Assert.That(TopLevel.GetTopLevel(dialog), Is.SameAs(windows.WindowOf(asking)));
        Assert.That(text.IsFocused, Is.True);
        dialog.Hide();
        await AnswerAsync(answer);
    }

    // The headless platform leaves every window active that once was.
    private void GoTo(Window window, params Window[] others)
    {
        foreach (Window left in new[] { window, _first, _second }.Concat(others))
        {
            if (left.IsActive)
                Deactivate(left);
        }

        window.Activate();
        HeadlessTestHelpers.Render(2);
    }

    private static void Type(Window window, string text)
    {
        window.KeyTextInput(text);
        HeadlessTestHelpers.Settle();
    }

    private static void Press(Window window, PhysicalKey key)
    {
        window.KeyPressQwerty(key, RawInputModifiers.None);
        window.KeyReleaseQwerty(key, RawInputModifiers.None);
        HeadlessTestHelpers.Render(2);
    }

    // A dialog takes a moment to close.
    private static async Task<FAContentDialogResult> AnswerAsync(Task<FAContentDialogResult> answer)
    {
        await HeadlessTestHelpers.WaitUntilAsync(
            () =>
            {
                HeadlessTestHelpers.Render();
                return answer.IsCompleted;
            },
            s_timeout,
            "The dialog is not answered."
        );
        HeadlessTestHelpers.Render(2);
        return await answer;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "HandleDeactivated")]
    private static extern void Deactivate(WindowBase window);
}
