using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Beutl.Editor.Components.Helpers;

// Avalonia has one focus for all windows, and every key goes to it, whichever window the user is in. Work can ask something in one
// main window while the user types in another, and the question would get those keys: Enter would answer it unseen.
//
// So while the user is in one of the windows added here, or in one that belongs to it, the focus goes by itself to none of the
// others. What wanted the focus over there gets it once the user comes.
internal static class WindowFocusGuard
{
    private static readonly ConditionalWeakTable<WindowBase, object> s_guarded = [];
    private static readonly ConditionalWeakTable<Window, State> s_states = [];

    // Not active any more while the user is in another app.
    private static WeakReference<Window>? s_lastActive;
    private static bool s_isInstalled;

    // For the windows that the user works in, each with those that belong to it: the main ones, and the presentation, which has no
    // owner. Called on the UI thread.
    public static void Add(Window window)
    {
        s_guarded.AddOrUpdate(window, window);
        if (s_isInstalled)
            return;

        s_isInstalled = true;
        WindowBase.IsActiveProperty.Changed.AddClassHandler<Window>(
            static (changed, e) =>
            {
                if (e.GetNewValue<bool>())
                    s_lastActive = new(changed);
            }
        );
        InputElement.GettingFocusEvent.AddClassHandler<InputElement>(OnGettingFocus);
    }

    // A dialog in window has closed, and would have given the focus back to the window that the user came from.
    public static void ReturnFocus(Window window)
    {
        if (
            !window.IsActive
            || window.FocusManager?.GetFocusedElement() is not null
            || !s_states.TryGetValue(window, out State? state)
        )
        {
            return;
        }

        (state.Before ?? window.Content as IInputElement)?.Focus();
        state.Before = null;
    }

    private static void OnGettingFocus(InputElement element, FocusChangingEventArgs e)
    {
        // On the element itself, as the event of one in a flyout does not get to the window.
        if (element != e.Source || AppHelper.FindWindow(element) is not { } window)
            return;

        if (window.IsActive)
            GiveToWhatWantedIt(window, e);
        else if (e.NavigationMethod != NavigationMethod.Pointer && IsUserInAnotherOne(window))
            KeepForLater(window, e);
    }

    private static bool IsUserInAnotherOne(Window window) =>
        s_lastActive is { } reference
        && reference.TryGetTarget(out Window? user)
        && user is { IsActive: true, IsVisible: true }
        && FindGuarded(user) is { } used
        && FindGuarded(window) is { } guarded
        && used != guarded;

    private static void KeepForLater(Window window, FocusChangingEventArgs e)
    {
        IInputElement? wanted = e.NewFocusedElement;
        if (!e.TryCancel())
            return;

        State state = s_states.GetOrCreateValue(window);
        if (state.Wanted is null)
            window.Activated += OnActivated;
        state.Wanted = wanted;
    }

    // The user has come, and the window gives the focus to what had it there before.
    private static void GiveToWhatWantedIt(Window window, FocusChangingEventArgs e)
    {
        if (
            !s_states.TryGetValue(window, out State? state)
            || Take(window, state) is not { } wanted
            || wanted == e.NewFocusedElement
        )
        {
            return;
        }

        IInputElement? before = e.NewFocusedElement;
        if (CanFocus(wanted) && e.TrySetNewFocusedElement(wanted))
            state.Before = before;
    }

    // A window in which nothing had the focus gives it to nobody.
    private static void OnActivated(object? sender, EventArgs e)
    {
        var window = (Window)sender!;
        Dispatcher.UIThread.Post(() =>
        {
            if (
                s_states.TryGetValue(window, out State? state)
                && Take(window, state) is { } wanted
                && window.FocusManager?.GetFocusedElement() is null
            )
            {
                wanted.Focus();
            }
        });
    }

    private static IInputElement? Take(Window window, State state)
    {
        IInputElement? wanted = state.Wanted;
        state.Wanted = null;
        window.Activated -= OnActivated;
        return wanted;
    }

    private static bool CanFocus(IInputElement element) =>
        element
            is Visual { IsEffectivelyVisible: true } visual
                and IInputElement { Focusable: true, IsEffectivelyEnabled: true }
        && visual.IsAttachedToVisualTree();

    // The one added here that window is, or belongs to.
    private static WindowBase? FindGuarded(WindowBase? window)
    {
        while (window is not null && !s_guarded.TryGetValue(window, out _))
            window = window.Owner;

        return window;
    }

    private sealed class State
    {
        // What asked for the focus while the user was elsewhere.
        public IInputElement? Wanted { get; set; }

        // What had the focus in the window when that got it.
        public IInputElement? Before { get; set; }
    }
}
