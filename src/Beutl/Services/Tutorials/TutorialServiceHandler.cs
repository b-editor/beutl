using System.Reactive.Subjects;
using Avalonia.Controls;
using Avalonia.Threading;
using Beutl.Configuration;
using Beutl.Logging;
using Beutl.ViewModels;
using Beutl.Views;
using Beutl.Views.Tutorial;
using Microsoft.Extensions.Logging;

namespace Beutl.Services.Tutorials;

// Runs one tutorial at a time in the whole process, in the main window in which it was started.
public sealed class TutorialServiceHandler : ITutorialService
{
    private readonly ILogger _logger = Log.CreateLogger<TutorialServiceHandler>();
    private readonly BehaviorSubject<TutorialState?> _currentTutorial = new(null);
    private readonly List<TutorialDefinition> _tutorials = [];

    // Extensions register tutorials on other threads than the UI that reads them.
    private readonly object _lock = new();

    private readonly TutorialConfig _configuration;
    private readonly Func<MainViewModel?> _findLastUsedWindow;

    // The window of the tutorial, from the request to start it until it has ended, and the window on the screen that takes the
    // tutorial with it when it closes.
    private MainViewModel? _window;
    private Window? _shownWindow;

    public TutorialServiceHandler(TutorialConfig configuration)
        : this(configuration, static () => null) { }

    // findLastUsedWindow is called on the UI thread.
    internal TutorialServiceHandler(TutorialConfig configuration, Func<MainViewModel?> findLastUsedWindow)
    {
        _configuration = configuration;
        _findLastUsedWindow = findLastUsedWindow;
    }

    // The window that the tutorial runs in, or that one would start in now.
    internal MainViewModel? Window => _window ?? _findLastUsedWindow();

    public IObservable<TutorialState?> CurrentTutorial => _currentTutorial.AsObservable();

    public TutorialState? GetCurrentState() => _currentTutorial.Value;

    public void Register(TutorialDefinition tutorial)
    {
        lock (_lock)
        {
            if (_tutorials.All(t => t.Id != tutorial.Id))
            {
                _tutorials.Add(tutorial);
            }
        }
    }

    public void Unregister(string tutorialId)
    {
        TutorialState? current = _currentTutorial.Value;
        if (current?.Definition.Id == tutorialId)
        {
            CancelTutorial();
        }
        lock (_lock)
        {
            _tutorials.RemoveAll(t => t.Id == tutorialId);
        }
    }

    public Task StartTutorial(string tutorialId, bool autoFulfillPrerequisites = false) =>
        StartTutorial(tutorialId, autoFulfillPrerequisites, window: null);

    // Starts it in window, or in the one used last when nobody says where, as when an extension starts it.
    internal async Task StartTutorial(string tutorialId, bool autoFulfillPrerequisites, MainViewModel? window)
    {
        TutorialDefinition? tutorial;
        lock (_lock)
        {
            tutorial = _tutorials.Find(t => t.Id == tutorialId);
        }

        if (tutorial == null)
        {
            _logger.LogWarning("Tutorial not found: {TutorialId}", tutorialId);
            return;
        }

        // An extension can call this on any thread.
        window = Dispatcher.UIThread.CheckAccess()
            ? EnterWindow(window)
            : await Dispatcher.UIThread.InvokeAsync(() => EnterWindow(window));
        if (!await CanStartAsync(tutorial, autoFulfillPrerequisites))
        {
            await Dispatcher.UIThread.InvokeAsync(() => LeaveWindowUnlessRunning(window));
            return;
        }

        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            try
            {
                await App.WaitWindowOpened();
                if (!ReferenceEquals(_window, window))
                {
                    _logger.LogInformation(
                        "Did not start the tutorial, as its window has closed or another one was started: {TutorialId}",
                        tutorialId
                    );
                    return;
                }

                FollowWindow();
                var state = new TutorialState(tutorial, 0);
                _currentTutorial.OnNext(state);
                UpdateOverlay(_window, state);

                state.CurrentStep.OnShown?.Invoke();
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Failed to start tutorial");
            }
        });
    }

    private async Task<bool> CanStartAsync(TutorialDefinition tutorial, bool autoFulfillPrerequisites)
    {
        // 前提条件の確認と自動満足
        if (tutorial.CanStart == null || tutorial.CanStart())
            return true;

        if (!autoFulfillPrerequisites || tutorial.FulfillPrerequisites == null)
        {
            _logger.LogInformation("Tutorial cannot start: {TutorialId}", tutorial.Id);
            return false;
        }

        try
        {
            _logger.LogInformation("Fulfilling prerequisites for: {TutorialId}", tutorial.Id);
            bool fulfilled = await tutorial.FulfillPrerequisites();

            if (!fulfilled)
            {
                _logger.LogWarning("Failed to fulfill prerequisites for: {TutorialId}", tutorial.Id);
                return false;
            }

            // 前提条件が満たされたか再確認
            if (!tutorial.CanStart())
            {
                _logger.LogWarning("Prerequisites still not met after fulfillment for: {TutorialId}", tutorial.Id);
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Exception during prerequisite fulfillment for: {TutorialId}", tutorial.Id);
            return false;
        }
    }

    // The window is the tutorial's from here on, whichever one the user goes to while the prerequisites are fulfilled. One that
    // runs in another window, or is about to, ends.
    private MainViewModel? EnterWindow(MainViewModel? window)
    {
        window ??= _findLastUsedWindow();
        if (!ReferenceEquals(_window, window))
        {
            CancelTutorial();
            LeaveWindow();
            _window = window;
            FollowWindow();
        }

        return window;
    }

    // The window can still be about to be made when a tutorial is started at startup.
    private void FollowWindow()
    {
        if (_shownWindow is not null || _window?.EditorService.Window is not { } shown)
            return;

        _shownWindow = shown;
        shown.Closed += OnWindowClosed;
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        EndTutorial(isCompleted: false);
        LeaveWindow();
    }

    private void LeaveWindow()
    {
        _shownWindow?.Closed -= OnWindowClosed;
        _shownWindow = null;
        _window = null;
    }

    // The tutorial of a request that came to nothing goes on when it runs in the same window.
    private void LeaveWindowUnlessRunning(MainViewModel? window)
    {
        if (_currentTutorial.Value is null && ReferenceEquals(_window, window))
            LeaveWindow();
    }

    public void AdvanceStep()
    {
        TutorialState? current = _currentTutorial.Value;
        if (current == null || current.IsLastStep)
            return;

        TutorialStep step = current.CurrentStep;
        if (step.CanAdvance != null && !step.CanAdvance())
            return;

        MoveToStep(current.Definition, step, current.CurrentStepIndex + 1);
    }

    public void PreviousStep()
    {
        TutorialState? current = _currentTutorial.Value;
        if (current == null || current.IsFirstStep)
            return;

        MoveToStep(current.Definition, current.CurrentStep, current.CurrentStepIndex - 1);
    }

    private void MoveToStep(TutorialDefinition definition, TutorialStep leaving, int stepIndex)
    {
        leaving.OnDismissed?.Invoke();

        var newState = new TutorialState(definition, stepIndex);
        _currentTutorial.OnNext(newState);
        Dispatcher.UIThread.Post(() =>
        {
            // It can have ended with its window, and the step would act in another one.
            if (!ReferenceEquals(_currentTutorial.Value, newState))
                return;

            UpdateOverlay(_window, newState);
            newState.CurrentStep.OnShown?.Invoke();
        });
    }

    // 最後のステップまで到達した場合は完了として記録
    public void CancelTutorial() => EndTutorial(isCompleted: _currentTutorial.Value?.IsLastStep == true);

    private void EndTutorial(bool isCompleted)
    {
        TutorialState? current = _currentTutorial.Value;
        if (current == null)
            return;

        current.CurrentStep.OnDismissed?.Invoke();

        if (isCompleted)
        {
            MarkTutorialCompleted(current.Definition.Id);
        }

        _currentTutorial.OnNext(null);
        MainViewModel? window = _window;
        LeaveWindow();
        Dispatcher.UIThread.Post(() => UpdateOverlay(window, null));
    }

    public bool IsTutorialCompleted(string tutorialId)
    {
        return _configuration.CompletedTutorialIds.Value.Contains(tutorialId);
    }

    public IReadOnlyList<TutorialDefinition> GetAvailableTutorials()
    {
        lock (_lock)
        {
            return [.. _tutorials];
        }
    }

    private void MarkTutorialCompleted(string tutorialId)
    {
        _configuration.MarkCompleted(tutorialId);
    }

    private static void UpdateOverlay(MainViewModel? window, TutorialState? state)
    {
        MainView? mainView = window?.EditorService.Window is { } shown ? MainWindows.FindMainView(shown) : null;
        mainView?.FindControl<TutorialOverlay>("TutorialOverlayPanel")?.UpdateState(state);
    }
}
