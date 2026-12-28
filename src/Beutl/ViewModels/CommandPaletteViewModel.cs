using System.Collections.ObjectModel;
using System.Reactive.Concurrency;
using Avalonia.Threading;
using Beutl.Configuration;
using Beutl.Controls.PropertyEditors;
using Beutl.Logging;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.ViewModels;

public sealed class CommandPaletteViewModel : IDisposable
{
    private readonly ILogger<CommandPaletteViewModel> _logger = Log.CreateLogger<CommandPaletteViewModel>();
    private static readonly TimeSpan s_queryThrottle = TimeSpan.FromMilliseconds(80);
    private static readonly TimeSpan s_stateChangeThrottle = TimeSpan.FromMilliseconds(50);

    // Which text of a command a query matched, the best highest.
    private const int CategoryMatch = 1;
    private const int DescriptionMatch = 2;
    private const int NameMatch = 3;
    private const int WholeNameMatch = 4;

    private readonly CommandPaletteService _service;
    private readonly ViewConfig _viewConfig;
    internal INotificationService Notifications { get; }
    private readonly ObservableCollection<CommandPaletteItemViewModel> _filteredCommands = [];
    private IReadOnlyList<PaletteCommand> _snapshot = [];
    // The query that _filteredCommands answers.
    private string _filteredQuery = string.Empty;
    private readonly IDisposable _querySubscription;
    private readonly IDisposable _activeTabSubscription;
    private CompositeDisposable _stateChangeSubscriptions = [];
    private readonly IDisposable _promptQuerySubscription;
    private CommandPaletteInteractionSession? _interaction;
    private bool _disposed;

    public CommandPaletteViewModel(CommandPaletteService service, EditorService editorService)
        : this(service, editorService, editorService.SelectedTabItem)
    {
    }

    // shownTab is the tab of the window that has the palette, as the service has it.
    public CommandPaletteViewModel(
        CommandPaletteService service, EditorService editorService, IReadOnlyReactiveProperty<EditorTabItem?> shownTab)
    {
        _service = service;
        Notifications = editorService.AppServices.GetRequiredService<INotificationService>();
        _viewConfig = editorService.AppServices.GetRequiredService<GlobalConfiguration>().ViewConfig;
        FilteredCommands = new ReadOnlyObservableCollection<CommandPaletteItemViewModel>(_filteredCommands);

        _promptQuerySubscription = Query.Subscribe(value =>
        {
            if (Prompt.Value is { } prompt)
                TryUpdatePrompt(prompt, value);
        });

        _querySubscription = Query
            .Skip(1)
            .Throttle(s_queryThrottle)
            .ObserveOnUIDispatcher()
            .Subscribe(_ => RefreshFiltered());

        // パレット表示中にアクティブタブが切り替わったらスナップショットを取り直して
        // コマンド一覧と CanExecute 結果を最新の状態に追従させる。
        _activeTabSubscription = shownTab
            .Skip(1)
            .ObserveOnUIDispatcher()
            .Subscribe(_ =>
            {
                if (_interaction is not null)
                {
                    Close();
                }
                else if (IsOpen.Value)
                {
                    RebuildSnapshot();
                }
            });
    }

    public ReactivePropertySlim<bool> IsOpen { get; } = new(false);

    public ReactivePropertySlim<string> Query { get; } = new(string.Empty);

    public ReadOnlyObservableCollection<CommandPaletteItemViewModel> FilteredCommands { get; }

    public ReactivePropertySlim<CommandPaletteItemViewModel?> SelectedCommand { get; } = new();

    public ReactivePropertySlim<bool> HasNoResults { get; } = new(false);

    public ReactivePropertySlim<CommandPalettePromptViewModel?> Prompt { get; } = new();

    public ReactivePropertySlim<bool> IsPrompting { get; } = new(false);

    public ReactivePropertySlim<string> Placeholder { get; } = new(Strings.CommandPalette_Placeholder);

    public void Toggle()
    {
        if (IsOpen.Value)
        {
            Close();
        }
        else
        {
            Open();
        }
    }

    public void Open()
    {
        Close();
        Query.Value = string.Empty;
        RebuildSnapshot();
        IsOpen.Value = true;
    }

    private void RebuildSnapshot()
    {
        // _snapshot / _stateChangeSubscriptions / _filteredCommands は同期化していないため、
        // UI スレッドからのみ呼び出されることを明示的にチェックする。
        Dispatcher.UIThread.VerifyAccess();

        _snapshot = _service.EnumerateCommands();

        // 旧購読を Dispose する前に新購読を確立し、Clear→Subscribe の隙間で通知が落ちる窓を排除する。
        // 重複期間は Throttle が吸収し、後で旧購読は破棄される。
        var newSubscriptions = new CompositeDisposable();

        // 同じハンドラーから複数のコマンドが来る場合 StateChanged の observable は同一インスタンスになるため
        // Distinct で重複購読を避ける。通知時はバースト抑止のため軽くスロットリングして RefreshFiltered する。
        foreach (IObservable<Unit> observable in _snapshot
            .Select(c => c.StateChanged)
            .OfType<IObservable<Unit>>()
            .Distinct())
        {
            CoalesceStateChanges(observable)
                .ObserveOnUIDispatcher()
                .Subscribe(_ =>
                {
                    if (IsOpen.Value)
                    {
                        RefreshFiltered();
                    }
                })
                .AddTo(newSubscriptions);
        }

        CompositeDisposable previous = _stateChangeSubscriptions;
        _stateChangeSubscriptions = newSubscriptions;
        previous.Dispose();

        // Throttle 経由ではなく即時に最新のスナップショットへ反映する
        RefreshFiltered();
    }

    // Throttle は通知が途切れるまで何も流さないため、再生中に毎フレーム動く再生ヘッドの通知では
    // 再生が止まるまで再評価されない。最初の通知から s_stateChangeThrottle 後に 1 回だけ流し、
    // その間に届いた通知はまとめる。
    private static IObservable<Unit> CoalesceStateChanges(IObservable<Unit> source)
    {
        return Observable.Create<Unit>(observer =>
        {
            int pending = 0;
            var timer = new SerialDisposable();
            IDisposable subscription = source.Subscribe(
                _ =>
                {
                    if (Interlocked.Exchange(ref pending, 1) != 0) return;
                    // 予約より先に器を差し替え、予約の代入が窓より遅れても次の窓のタイマーを取り消さないようにする。
                    var window = new SingleAssignmentDisposable();
                    timer.Disposable = window;
                    window.Disposable = Scheduler.Default.Schedule(s_stateChangeThrottle, () =>
                    {
                        // 流す前に解除し、解除後の通知が次の窓を開くようにする。解除前の変化はこの後の再評価が読む。
                        Volatile.Write(ref pending, 0);
                        observer.OnNext(Unit.Default);
                    });
                },
                observer.OnError,
                // 完了は流さない。流すとタイマーごと購読が破棄され、窓の途中の再評価が落ちる。
                // 購読は RebuildSnapshot と ReleaseCommands で破棄される。
                () => { });
            return new CompositeDisposable(subscription, timer);
        });
    }

    public void Close()
    {
        CommandPaletteInteractionSession? interaction = _interaction;
        _interaction = null;
        try
        {
            interaction?.Cancel();
        }
        catch (Exception ex)
        {
            ReportInteractionFailure(ex, "A command palette cancellation callback failed.");
        }
        finally
        {
            SetPrompt(null);
            Hide();
        }
    }

    private void Hide()
    {
        IsOpen.Value = false;
        ReleaseCommands();
    }

    private void ReleaseCommands()
    {
        SelectedCommand.Value = null;

        // パレットを閉じた時点で snapshot 内の closure に閉じ込めたハンドラー参照と購読を解放し、
        // 開いていない間にハンドラーや Subject を不必要に保持しないようにする。
        _filteredCommands.Clear();
        _snapshot = [];
        CompositeDisposable previous = _stateChangeSubscriptions;
        _stateChangeSubscriptions = [];
        previous.Dispose();
    }

    public Task ExecuteSelectedAsync()
    {
        if (Prompt.Value is { } prompt)
        {
            try
            {
                prompt.Submit(Query.Value);
            }
            catch (Exception ex)
            {
                Close();
                ReportInteractionFailure(ex, "A command palette validator failed.");
                return Task.CompletedTask;
            }

            return Task.CompletedTask;
        }

        if (_interaction is not null)
            return Task.CompletedTask;

        CommandPaletteItemViewModel? item = SelectedCommand.Value;
        if (item is { IsEnabled: true })
        {
            return ExecuteCommandAsync(item);
        }

        return Task.CompletedTask;
    }

    private async Task ExecuteCommandAsync(CommandPaletteItemViewModel item)
    {
        var interaction = new CommandPaletteInteractionSession(this, item.DisplayName);
        _interaction = interaction;
        RememberCommand(item.Command.Id);
        try
        {
            Task operation = item.ExecuteAsync(interaction);

            // Ordinary commands still close immediately. A handler can request a prompt either
            // synchronously or after an await; only this invocation may reopen the palette.
            if (Prompt.Value is null)
                Hide();
            await operation;
        }
        catch (OperationCanceledException) when (interaction.CancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_interaction, interaction))
            {
                _interaction = null;
                SetPrompt(null);
                Hide();
            }

            interaction.Dispose();
        }
    }

    // A change of the settings saves them, which can fail. The command, which may itself be Save, runs all the same.
    private void RememberCommand(string commandId)
    {
        try
        {
            _viewConfig.UpdateRecentCommand(commandId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to update the recent commands. Command: {CommandId}", commandId);
        }
    }

    internal async Task<object?> RequestPromptAsync(
        CommandPaletteInteractionSession interaction,
        Func<CommandPalettePromptViewModel> createPrompt, string value, CancellationToken cancellationToken)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            return await Dispatcher.UIThread.InvokeAsync(() =>
                RequestPromptAsync(interaction, createPrompt, value, cancellationToken));
        }

        if (_disposed || !ReferenceEquals(_interaction, interaction)
            || interaction.CancellationToken.IsCancellationRequested || cancellationToken.IsCancellationRequested)
            return null;

        if (Prompt.Value is { IsCompleted: false })
            throw new InvalidOperationException("Await the current command prompt before requesting another one.");

        CommandPalettePromptViewModel prompt = createPrompt();
        SetPrompt(prompt);
        ReleaseCommands();
        Query.Value = value;
        if (!ReferenceEquals(_interaction, interaction) || !ReferenceEquals(Prompt.Value, prompt)
            || !TryUpdatePrompt(prompt, value))
            return null;
        IsOpen.Value = true;

        using CancellationTokenRegistration registration = cancellationToken.Register(() =>
            Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(_interaction, interaction) && ReferenceEquals(Prompt.Value, prompt)
                    && !prompt.IsCompleted)
                    Close();
            }));
        object? answer = await prompt.Completion;
        HideAfterAnsweredPrompt(prompt);
        return answer;
    }

    // Posted as the handler resumes from the answer, so a next step it requests straight away keeps the
    // palette open. Posted with the answer instead, it would race that resumption, which runtime async
    // delivers through the thread pool (dotnet/runtime#137351). A handler that goes on to other work (opening
    // a project, committing) must not leave the answered prompt on screen; a later request reopens it.
    private void HideAfterAnsweredPrompt(CommandPalettePromptViewModel prompt)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(Prompt.Value, prompt) && IsOpen.Value)
                Hide();
        }, DispatcherPriority.Background);
    }

    private bool TryUpdatePrompt(CommandPalettePromptViewModel prompt, string value)
    {
        try
        {
            prompt.Update(value);
            return true;
        }
        catch (Exception ex)
        {
            Close();
            ReportInteractionFailure(ex, "A command palette validator failed.");
            return false;
        }
    }

    private void ReportInteractionFailure(Exception exception, string message)
    {
        _logger.LogError(exception, "{Message}", message);
        Notifications.ShowError(MessageStrings.UnexpectedError, MessageStrings.OperationFailed);
    }

    private void SetPrompt(CommandPalettePromptViewModel? prompt)
    {
        CommandPalettePromptViewModel? previous = Prompt.Value;
        Prompt.Value = prompt;
        IsPrompting.Value = prompt is not null;
        Placeholder.Value = prompt?.Placeholder ?? Strings.CommandPalette_Placeholder;
        previous?.Dispose();
    }

    public void MoveSelection(int delta)
    {
        if (Prompt.Value is { IsPick: true } prompt)
        {
            prompt.MoveSelection(delta);
            return;
        }
        if (_filteredCommands.Count == 0)
        {
            SelectedCommand.Value = null;
            return;
        }

        int currentIndex = SelectedCommand.Value is { } current
            ? _filteredCommands.IndexOf(current)
            : -1;
        int next = currentIndex + delta;
        if (next < 0) next = 0;
        if (next >= _filteredCommands.Count) next = _filteredCommands.Count - 1;
        SelectedCommand.Value = _filteredCommands[next];
    }

    public void SelectFirst()
    {
        if (Prompt.Value is { IsPick: true } prompt)
        {
            prompt.SelectedChoice.Value = prompt.FilteredChoices.FirstOrDefault();
            return;
        }
        SelectedCommand.Value = _filteredCommands.FirstOrDefault();
    }

    public void SelectLast()
    {
        if (Prompt.Value is { IsPick: true } prompt)
        {
            prompt.SelectedChoice.Value = prompt.FilteredChoices.LastOrDefault();
            return;
        }
        SelectedCommand.Value = _filteredCommands.LastOrDefault();
    }

    // CanExecute はパレットを開いた時点とクエリ変更時に評価するほか、
    // RebuildSnapshot で購読した StateChanged 通知 (s_stateChangeThrottle 経由) でも再評価される。
    private void RefreshFiltered()
    {
        if (_interaction is not null) return;
        string query = Query.Value?.Trim() ?? string.Empty;

        var matches = new List<(CommandPaletteItemViewModel Item, int Position)>();
        foreach (PaletteCommand command in _snapshot)
        {
            if (ScoreMatch(command, query) is not { } match)
            {
                continue;
            }

            bool isEnabled;
            try
            {
                isEnabled = command.CanExecute();
            }
            catch
            {
                isEnabled = false;
            }

            matches.Add((new CommandPaletteItemViewModel(command, isEnabled, match.Relevance), match.Position));
        }

        string[] recent = [.. _viewConfig.RecentCommands];

        // What is left equal keeps the order of the snapshot, where each extension's commands stand together in the order
        // it declares them. Sorted by name, pairs such as previous and next would come apart.
        CommandPaletteItemViewModel[] ordered =
        [
            .. matches
                .OrderByDescending(match => match.Item.Relevance)
                .ThenByDescending(match => match.Item.IsEnabled)
                .ThenBy(match => Array.IndexOf(recent, match.Item.Command.Id) is >= 0 and var index ? index : recent.Length)
                .ThenByDescending(match => match.Position)
                .Select(match => match.Item)
        ];

        // Another query asks for its own best match; the same one, evaluated again, keeps what the user selected.
        ApplyFilteredCommands(ordered, keepSelection: query == _filteredQuery);
        _filteredQuery = query;
        HasNoResults.Value = _filteredCommands.Count == 0 && !string.IsNullOrEmpty(query);
    }

    // Clear+Add せず、同じ PaletteCommand インスタンスかつ IsEnabled が同一の項目は再利用して
    // リスト更新時のチラつきを抑える。RebuildSnapshot 後は Id が同じでも別インスタンスの
    // デリゲートを保持する PaletteCommand に差し替わるため、参照同一性で比較して必ず置換する。
    private void ApplyFilteredCommands(CommandPaletteItemViewModel[] next, bool keepSelection)
    {
        string? previousSelectedId = keepSelection ? SelectedCommand.Value?.Command.Id : null;

        int common = Math.Min(_filteredCommands.Count, next.Length);
        for (int i = 0; i < common; i++)
        {
            CommandPaletteItemViewModel existing = _filteredCommands[i];
            CommandPaletteItemViewModel candidate = next[i];
            if (!ReferenceEquals(existing.Command, candidate.Command)
                || existing.IsEnabled != candidate.IsEnabled)
            {
                _filteredCommands[i] = candidate;
            }
        }

        while (_filteredCommands.Count > next.Length)
        {
            _filteredCommands.RemoveAt(_filteredCommands.Count - 1);
        }

        for (int i = _filteredCommands.Count; i < next.Length; i++)
        {
            _filteredCommands.Add(next[i]);
        }

        CommandPaletteItemViewModel? preserved = previousSelectedId is null
            ? null
            : _filteredCommands.FirstOrDefault(i => i.Command.Id == previousSelectedId);
        SelectedCommand.Value = preserved ?? _filteredCommands.FirstOrDefault();
    }

    // Relevance says which text matched, and Position how early in it. The list ranks what can run and what was run
    // recently between the two, so the place in the text only orders commands that are otherwise alike.
    private static (int Relevance, int Position)? ScoreMatch(PaletteCommand command, string query)
    {
        if (string.IsNullOrEmpty(query))
        {
            return (0, 0);
        }

        PaletteSearchText english = command.EnglishSearchText;
        (string Text, int Relevance)[] texts =
        [
            (SearchWords.Fold(command.DisplayName), NameMatch), (SearchWords.Fold(english.DisplayName), NameMatch),
            (SearchWords.Fold(command.Description), DescriptionMatch), (SearchWords.Fold(english.Description), DescriptionMatch),
            (SearchWords.Fold(command.CategoryName), CategoryMatch), (SearchWords.Fold(english.CategoryName), CategoryMatch),
        ];
        (int Relevance, int Position) Best(string needle) => texts.Max(text => ScoreText(text.Text, needle, text.Relevance));

        (int Relevance, int Position) phrase = Best(SearchWords.Fold(query));
        if (phrase.Relevance > 0) return (phrase.Relevance + WholeNameMatch, phrase.Position);

        string[] words = SearchWords.Parse(query).Words;
        if (words.Length < 2) return null;

        // The words apart rank below the typed phrase anywhere, and by their weakest.
        (int Relevance, int Position) weakest = words.Min(Best);
        return weakest.Relevance > 0 ? weakest : null;
    }

    // (0, 0) when the text does not have the needle.
    private static (int Relevance, int Position) ScoreText(string haystack, string needle, int relevance)
    {
        int idx = haystack.IndexOf(needle, StringComparison.Ordinal);
        if (idx < 0 || haystack.Length == 0) return (0, 0);

        if (relevance == NameMatch && haystack.Length == needle.Length) relevance = WholeNameMatch;
        int position = idx == 0 ? 2 : char.IsLetterOrDigit(haystack[idx - 1]) ? 0 : 1;
        return (relevance, position);
    }

    public void Dispose()
    {
        _disposed = true;
        Close();
        _promptQuerySubscription.Dispose();
        _querySubscription.Dispose();
        _activeTabSubscription.Dispose();
        _stateChangeSubscriptions.Dispose();
        IsOpen.Dispose();
        Query.Dispose();
        SelectedCommand.Dispose();
        HasNoResults.Dispose();
        Prompt.Dispose();
        IsPrompting.Dispose();
        Placeholder.Dispose();
    }
}
