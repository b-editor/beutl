using System.Collections.Concurrent;
using System.Text.Json;
using Beutl.Agents;
using Beutl.RemoteControl;
using Beutl.Services;

namespace Beutl.HeadlessUITests.ProjectSync;

// A project of a computer as that one lets others use it: what its Beutl answers, and what it tells by itself. The test plays the user and
// the agents of that computer.
internal sealed class OperatedProject
{
    private readonly object _gate = new();
    private readonly List<(RemoteThreadSummary Summary, List<AgentTimelineEvent> Events)> _threads = [];
    private readonly HashSet<string> _subscribed = [];
    private readonly Dictionary<string, AgentBackgroundWorkChanged> _background = [];
    private readonly Dictionary<string, AgentNextMessagePredicted> _prediction = [];
    private RemoteMethods _methods = null!;
    private int _subscribes;
    private int _histories;

    public string Id { get; private set; } = "";

    // As the list of the computer has it.
    public Func<RemoteProject> Describe { get; private set; } = null!;

    public RemoteTimelineOverview Timeline { get; private set; } = null!;

    public RemoteAgentProviders Providers { get; set; } = new([], null);

    // Its Beutl is one that does not let others use a project yet. Takes effect when the computer is started.
    public bool IsOld { get; set; }

    // Its Beutl offers threads.background to linked computers. Takes effect when the computer is started.
    public bool HasBackground { get; set; } = true;

    // What it answers to a request to stop a command in the background.
    public RemoteBackgroundStopResult StopAnswer { get; set; } = RemoteBackgroundStopResult.Unavailable;

    // How often others have the project open.
    public int OpenCount;

    // Everything that somebody has asked for, but for reading.
    public ConcurrentQueue<object> Asked { get; } = new();

    public PlayedProject Playback { get; } = new();

    public int SubscribeCount { get { lock (_gate) return _subscribes; } }

    public int HistoryCount { get { lock (_gate) return _histories; } }

    public void Set(RemoteProject project, Func<RemoteProject> describe, RemoteTimelineOverview timeline)
    {
        Id = project.Id;
        Describe = describe;
        Timeline = timeline;
    }

    public void Register(RemoteMethods methods)
    {
        _methods = methods;
        lock (_gate) _subscribed.Clear();
        OpenCount = 0;
        if (IsOld) return;

        methods.Add<RemoteProjectOpenParams, RemoteProjectOpened>(RemoteProjectMethods.Capability, RemoteProjectMethods.Open, (_, parameters, _) =>
        {
            if (parameters.Id != Id) throw new RemoteRpcException(RemoteErrorCodes.ProjectNotFound, "No project has this ID.");

            Interlocked.Increment(ref OpenCount);
            RemoteSceneSummary scene = Describe().Scene!;
            lock (_gate)
            {
                return Task.FromResult(new RemoteProjectOpened(
                    Describe(), Joined: true, [new RemoteSceneInfo(Timeline.Scene, "Main", scene.Width, scene.Height, scene.FrameRate, scene.Duration)],
                    [.. _threads.Select(thread => thread.Summary)], Timeline.Scene));
            }
        });
        methods.Add<RemoteProjectCloseParams, object?>(RemoteProjectMethods.Capability, RemoteProjectMethods.Close, (_, _, _) =>
        {
            Interlocked.Decrement(ref OpenCount);
            return Task.FromResult<object?>(null);
        });
        methods.Add<RemoteTimelineParams, RemoteTimelineOverview>(RemoteTimelineMethods.Capability, RemoteTimelineMethods.Subscribe, (_, _, _) => Task.FromResult(Timeline));
        Playback.Register(methods, () => Id);
        const string threads = RemoteThreadMethods.Capability, write = RemoteThreadWriteMethods.Capability, edit = RemoteThreadWriteMethods.EditCapability;
        methods.AddCapability(RemoteThreadMethods.PagingCapability);
        methods.AddCapability(RemoteThreadMethods.RewindCapability);
        methods.Add<RemoteThreadListParams, RemoteThreadList>(threads, RemoteThreadMethods.List, (_, _, _) =>
        {
            lock (_gate) return Task.FromResult(new RemoteThreadList([.. _threads.Select(thread => thread.Summary)]));
        });
        methods.Add<RemoteThreadHistoryParams, RemoteThreadHistory>(threads, RemoteThreadMethods.History, (_, parameters, _) =>
        {
            lock (_gate)
            {
                _histories++;
                return Task.FromResult(new RemoteThreadHistory([.. Find(parameters.ThreadId).Events.Select(Write)], 0, HasMore: false));
            }
        });
        methods.Add<RemoteThreadParams, RemoteThreadSubscribed>(threads, RemoteThreadMethods.Subscribe, (_, parameters, _) =>
        {
            lock (_gate)
            {
                (RemoteThreadSummary summary, List<AgentTimelineEvent> events) = Find(parameters.ThreadId);
                _subscribes++;
                Guid? last = events.LastOrDefault(entry => entry.TurnId is not null)?.TurnId;
                Notify(summary.Id, [.. events.Where(entry => entry.TurnId is not null && entry.TurnId == last)], replace: true);
                _subscribed.Add(summary.Id);
                // The present state follows the stored part, as on a real host.
                if (_background.TryGetValue(summary.Id, out AgentBackgroundWorkChanged? work) && work.HasWork)
                    Notify(summary.Id, [work]);
                if (_prediction.TryGetValue(summary.Id, out AgentNextMessagePredicted? predicted))
                    Notify(summary.Id, [predicted]);
                return Task.FromResult(new RemoteThreadSubscribed(summary.State != RemoteAgentState.Idle, last?.ToString("D")));
            }
        });
        methods.Add(write, RemoteThreadWriteMethods.Providers, (_, _) => Task.FromResult(Providers));
        methods.Add<RemoteThreadCreateParams, RemoteThreadCreated>(write, RemoteThreadWriteMethods.Create, (_, parameters, _) =>
        {
            Asked.Enqueue(parameters);
            return Task.FromResult(new RemoteThreadCreated(AddThread("", parameters.ProviderId).ToString("D")));
        });
        methods.Add<RemoteThreadSendParams, RemoteThreadSent>(write, RemoteThreadWriteMethods.Send, (_, parameters, _) =>
        {
            Guid thread = Guid.Parse(parameters.ThreadId), turn = Guid.Parse(parameters.TurnId!);
            // A test that sees that it has asked goes on with the turn that this begins, or with what the others below leave it as.
            lock (_gate)
            {
                Asked.Enqueue(parameters);
                Begin(thread, turn, parameters.Text);
            }
            return Task.FromResult(new RemoteThreadSent(turn.ToString("D")));
        });
        methods.Add<RemotePermissionResponseParams, object?>(write, RemoteThreadWriteMethods.RespondPermission, (_, parameters, _) =>
        {
            Guid thread = Guid.Parse(parameters.ThreadId);
            lock (_gate)
            {
                Asked.Enqueue(parameters);
                SetState(thread, RemoteAgentState.Working);
                Tell(new AgentPermissionResolved(thread, GetTurn(thread), DateTimeOffset.UtcNow, parameters.RequestId, parameters.Decision switch
                {
                    RemotePermissionDecision.AllowOnce => AgentPermissionDecision.AllowOnce,
                    RemotePermissionDecision.AllowAlways => AgentPermissionDecision.AllowAlways,
                    RemotePermissionDecision.RejectAlways => AgentPermissionDecision.RejectAlways,
                    _ => AgentPermissionDecision.RejectOnce,
                }, WasPresented: true));
            }
            return Task.FromResult<object?>(null);
        });
        methods.Add<RemoteQuestionAnswerParams, object?>(write, RemoteThreadWriteMethods.AnswerQuestion, (_, parameters, _) =>
        {
            Guid thread = Guid.Parse(parameters.ThreadId);
            lock (_gate)
            {
                Asked.Enqueue(parameters);
                SetState(thread, RemoteAgentState.Working);
                Tell(new AgentUserQuestionResolved(thread, GetTurn(thread), DateTimeOffset.UtcNow, parameters.RequestId, Answered: true));
            }
            return Task.FromResult<object?>(null);
        });
        methods.Add<RemoteThreadParams, object?>(write, RemoteThreadWriteMethods.CancelTurn, (_, parameters, _) =>
        {
            Guid thread = Guid.Parse(parameters.ThreadId);
            lock (_gate)
            {
                Asked.Enqueue(parameters);
                SetState(thread, RemoteAgentState.Idle);
                Tell(new AgentTurnCancelled(thread, GetTurn(thread), DateTimeOffset.UtcNow));
            }
            return Task.FromResult<object?>(null);
        });
        methods.Add<RemoteSurfaceResponseParams, object?>(RemoteThreadWriteMethods.SurfaceCapability, RemoteThreadWriteMethods.RespondSurface, (_, parameters, _) =>
        {
            Asked.Enqueue(parameters);
            return Task.FromResult<object?>(null);
        });
        methods.AddForComputers<RemoteThreadEditParams, RemoteThreadSummary>(edit, RemoteThreadWriteMethods.Edit, (_, parameters, _) =>
        {
            Asked.Enqueue(parameters);
            lock (_gate)
            {
                int index = _threads.FindIndex(thread => thread.Summary.Id == parameters.ThreadId);
                RemoteThreadSummary summary = _threads[index].Summary;
                summary = summary with
                {
                    Title = parameters.Title ?? summary.Title,
                    IsPinned = parameters.IsPinned ?? summary.IsPinned,
                    IsArchived = parameters.IsArchived ?? summary.IsArchived,
                    PermissionMode = parameters.PermissionMode ?? summary.PermissionMode,
                };
                if (parameters.Model is { } model) summary = summary with { Provider = model.ProviderId, Model = model.Model, ReasoningEffort = model.ReasoningEffort };
                _threads[index] = (summary, _threads[index].Events);
                return Task.FromResult(summary);
            }
        });
        methods.AddForComputers<RemoteThreadParams, object?>(edit, RemoteThreadWriteMethods.Delete, (_, parameters, _) =>
        {
            Asked.Enqueue(parameters);
            lock (_gate) _threads.RemoveAll(thread => thread.Summary.Id == parameters.ThreadId);
            return Task.FromResult<object?>(null);
        });
        if (HasBackground)
        {
            methods.AddForComputers<RemoteThreadBackgroundStopParams, RemoteBackgroundStopResult>(
                RemoteThreadWriteMethods.BackgroundCapability, RemoteThreadWriteMethods.StopBackgroundTask, (_, parameters, _) =>
                {
                    Asked.Enqueue(parameters);
                    return Task.FromResult(StopAnswer);
                });
        }
    }

    private (RemoteThreadSummary Summary, List<AgentTimelineEvent> Events) Find(string id)
        => _threads.Find(thread => thread.Summary.Id == id) is { Summary: not null } found ? found : throw new RemoteRpcException(RemoteErrorCodes.ThreadNotFound, "No thread has this ID.");

    private static RemoteTimelineEntry Write(AgentTimelineEvent entry) => new(JsonSerializer.SerializeToElement(entry, AgentTimelineJson.Options));

    private void Notify(string thread, AgentTimelineEvent[] events, bool replace = false)
    {
        // The two events of threads.background go only to a linked computer that negotiated it.
        string capability = events.Length > 0 && events.All(entry => entry is AgentBackgroundWorkChanged or AgentNextMessagePredicted)
            ? RemoteThreadWriteMethods.BackgroundCapability
            : RemoteThreadMethods.Capability;
        _methods.Notify(capability, RemoteThreadMethods.Event, new RemoteThreadEvents(thread, [.. events.Select(Write)], replace));
    }

    // ---- what happens over there

    public Guid AddThread(string title, string provider = "claude-code", params Func<Guid, AgentTimelineEvent>[] events)
    {
        var id = Guid.NewGuid();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        lock (_gate)
        {
            _threads.Insert(0, (new RemoteThreadSummary(
                id.ToString("D"), title, provider, IsPinned: false, IsArchived: false, IsUnread: false, RemoteAgentState.Idle, now, LastActivityAt: now,
                PermissionMode: RemotePermissionMode.Auto), [.. events.Select(create => create(id))]));
        }

        return id;
    }

    public RemoteThreadSummary GetThread(Guid thread)
    {
        lock (_gate) return Find(thread.ToString("D")).Summary;
    }

    public Guid GetTurn(Guid thread)
    {
        lock (_gate) return Find(thread.ToString("D")).Events.Last(entry => entry.TurnId is not null).TurnId!.Value;
    }

    public void SetState(Guid thread, RemoteAgentState state)
    {
        lock (_gate)
        {
            int index = _threads.FindIndex(known => known.Summary.Id == thread.ToString("D"));
            _threads[index] = (_threads[index].Summary with { State = state }, _threads[index].Events);
        }
    }

    // Somebody has written a message, here or over there, and the agent begins.
    public Guid Begin(Guid thread, Guid turn, string text)
    {
        SetState(thread, RemoteAgentState.Working);
        lock (_gate)
        {
            // The first message names it.
            int index = _threads.FindIndex(known => known.Summary.Id == thread.ToString("D"));
            if (_threads[index].Summary.Title.Length == 0) _threads[index] = (_threads[index].Summary with { Title = text }, _threads[index].Events);
        }

        Tell(new AgentUserMessage(thread, turn, DateTimeOffset.UtcNow, text));
        Tell(new AgentTurnStarted(thread, turn, DateTimeOffset.UtcNow));
        return turn;
    }

    public void Tell(AgentTimelineEvent entry)
    {
        lock (_gate)
        {
            string id = entry.ThreadId.ToString("D");
            // Neither is stored, as on the computer that has the agents, but both are part of the present state.
            if (entry is AgentBackgroundWorkChanged background)
                _background[id] = background;
            else if (entry is AgentNextMessagePredicted predicted)
                _prediction[id] = predicted;
            else
            {
                if (entry is AgentTurnStarted or AgentThreadProviderChanged or AgentContextCleared)
                    _prediction.Remove(id);
                if (entry is AgentThreadProviderChanged or AgentContextCleared)
                    _background.Remove(id);
                Find(id).Events.Add(entry);
            }
            if (_subscribed.Contains(id)) Notify(id, [entry]);
        }
    }

    // Something of a newer Beutl.
    public void TellUnknown(Guid thread) => _methods.Notify(RemoteThreadMethods.Capability, RemoteThreadMethods.Event, new RemoteThreadEvents(
        thread.ToString("D"), [new RemoteTimelineEntry(JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["$type"] = "from-the-future" }))]));

    // The agent answers, and the turn is over.
    public void Finish(Guid thread, string answer)
    {
        Guid turn = GetTurn(thread);
        Tell(new AgentAssistantMessageCompleted(thread, turn, DateTimeOffset.UtcNow, answer, "answer"));
        SetState(thread, RemoteAgentState.Idle);
        Tell(new AgentTurnCompleted(thread, turn, DateTimeOffset.UtcNow));
    }

    public AgentPermissionRequest AskPermission(Guid thread, string tool, string description)
    {
        Guid turn = GetTurn(thread);
        var request = new AgentPermissionRequest(Guid.NewGuid().ToString("N"), thread, turn, tool, Description: description);
        SetState(thread, RemoteAgentState.NeedsApproval);
        Tell(new AgentPermissionRequested(thread, turn, DateTimeOffset.UtcNow, request));
        return request;
    }

    public AgentUserQuestionRequest AskQuestion(Guid thread, params AgentQuestion[] questions)
    {
        Guid turn = GetTurn(thread);
        var request = new AgentUserQuestionRequest(Guid.NewGuid().ToString("N"), thread, turn, questions);
        SetState(thread, RemoteAgentState.NeedsApproval);
        Tell(new AgentUserQuestionRequested(thread, turn, DateTimeOffset.UtcNow, request));
        return request;
    }

    public void Rewind(Guid thread, Guid turn)
    {
        Guid? through;
        lock (_gate)
        {
            string id = thread.ToString("D");
            List<AgentTimelineEvent> events = Find(id).Events;
            events.RemoveRange(events.FindIndex(entry => entry.TurnId == turn), events.Count - events.FindIndex(entry => entry.TurnId == turn));
            through = events.LastOrDefault(entry => entry.TurnId is not null)?.TurnId;
            _prediction.Remove(id);
            _background.Remove(id);
        }

        TellRewound(new RemoteThreadRewound(thread.ToString("D"), turn.ToString("D"), through?.ToString("D")));
    }

    // Only the notification, also one that no Beutl can read. What it has in the thread stays.
    public void TellRewound(RemoteThreadRewound? rewound) => _methods.Notify(RemoteThreadMethods.Capability, RemoteThreadMethods.Rewound, rewound);

    public void Show(RemoteTimelineOverview timeline)
    {
        Timeline = timeline;
        _methods.Notify(RemoteTimelineMethods.Capability, RemoteTimelineMethods.Changed, timeline);
    }

    // Its user does not want it used from elsewhere any more.
    public void End()
    {
        OpenCount = 0;
        _methods.Notify(RemoteProjectMethods.Capability, RemoteProjectMethods.Ended, new RemoteProjectEnded(Id));
    }
}
