using Avalonia.Threading;
using Beutl.Logging;
using Beutl.RemoteControl;
using Microsoft.Extensions.Logging;

namespace Beutl.Services.ProjectSync;

// What the windows show of projects on other computers: those that the computers list, and how those are that they share with this one.
// It is as of a moment ago, so that the windows never wait for what the computers do right now. Used on the UI thread.
internal sealed class ProjectSyncOverview : IAsyncDisposable
{
    private static readonly TimeSpan s_interval = TimeSpan.FromMilliseconds(100);

    private readonly ILogger _logger = Log.CreateLogger<ProjectSyncOverview>();
    private readonly ProjectSynchronizer _synchronizer;
    private readonly OtherProjects _others;
    private readonly AsyncSignal _news = new();
    private readonly CancellationTokenSource _closing = new();
    private readonly List<Preparation> _preparing = [];
    private readonly Task _following;
    // By the file that is shared, and by the one that it is after all links.
    private IReadOnlyDictionary<string, IReadOnlyList<SyncedStatus>> _statuses = new Dictionary<string, IReadOnlyList<SyncedStatus>>();
    private IReadOnlyDictionary<string, IReadOnlyList<SyncedStatus>> _canonicalStatuses = new Dictionary<string, IReadOnlyList<SyncedStatus>>();

    // The files of a project are being read, before it is sent or while another computer gets it ready.
    private sealed record Preparation(string Project, Action Cancel);

    public ProjectSyncOverview(ProjectSynchronizer synchronizer, OtherProjects others)
    {
        _synchronizer = synchronizer;
        _others = others;
        _synchronizer.Changed += OnProjectChanged;
        _others.Changed += Refresh;
        Refresh();
        _following = Task.Run(FollowAsync);
    }

    public event Action? Changed;

    // Where the pictures of the projects of the computers come from.
    public OtherProjects Others => _others;

    // The linked ones, in the order in which the settings list them.
    public IReadOnlyList<OtherComputer> Computers { get; private set; } = [];

    public OtherComputer? FindComputer(RemotePublicKey key) => Computers.FirstOrDefault(computer => computer.Key.Equals(key));

    public string GetName(RemotePublicKey key) => FindComputer(key)?.Name ?? SettingsStrings.OtherComputers_Unknown;

    // How the project of a file is, for each computer that shares it. canonicalFile is the one that it is after all links, once that is
    // known: to find out can take long, as with a network drive.
    public IReadOnlyList<SyncedStatus> GetStatuses(string? file, string? canonicalFile = null)
        => (file is null ? null : _statuses.GetValueOrDefault(file)) ?? (canonicalFile is null ? null : _canonicalStatuses.GetValueOrDefault(canonicalFile)) ?? [];

    // The project file here of a project that another computer lists, or null when the two do not share it.
    public string? FindCopy(RemotePublicKey computer, string id)
        => _statuses.FirstOrDefault(project => project.Value.Any(status => status.Computer.Equals(computer) && status.ListedId == id)).Key;

    // How much there is of each file that a project here waits for, from 0 to 1, by its path.
    public IReadOnlyDictionary<string, double> Arrivals { get; private set; } = new Dictionary<string, double>();

    // The project of a file here, or one that another computer lists, is being made ready until the result is disposed.
    public IDisposable Prepare(string project, Action cancel)
    {
        var preparation = new Preparation(project, cancel);
        _preparing.Add(preparation);
        Changed?.Invoke();
        return Disposable.Create(() =>
        {
            _preparing.Remove(preparation);
            Changed?.Invoke();
        });
    }

    public static string GetKey(RemotePublicKey computer, string id) => $"{computer.Value}/{id}";

    public bool IsPreparing(string project) => _preparing.Exists(preparation => preparation.Project == project);

    public void CancelPreparing(string project)
    {
        foreach (Preparation preparation in _preparing.Where(preparation => preparation.Project == project).ToArray()) preparation.Cancel();
    }

    // Names and whether a computer is there can have changed. On any thread.
    public void Refresh() => _news.Set();

    private void OnProjectChanged(Guid project) => Refresh();

    private async Task FollowAsync()
    {
        var canonicalFiles = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            while (true)
            {
                await _news.WaitAsync(_closing.Token).ConfigureAwait(false);
                IReadOnlyList<OtherComputer> computers = _others.GetComputers();
                IReadOnlyDictionary<string, IReadOnlyList<SyncedStatus>> statuses = _synchronizer.GetStatuses();
                IReadOnlyDictionary<string, double> arrivals = _synchronizer.GetArrivals();
                var canonicalStatuses = new Dictionary<string, IReadOnlyList<SyncedStatus>>(StringComparer.Ordinal);
                foreach ((string file, IReadOnlyList<SyncedStatus> status) in statuses)
                {
                    if (!canonicalFiles.TryGetValue(file, out string? canonicalFile)) canonicalFiles[file] = canonicalFile = ProjectSession.Canonicalize(file);
                    canonicalStatuses[canonicalFile] = status;
                }

                await Dispatcher.UIThread.InvokeAsync(() => Show(computers, statuses, canonicalStatuses, arrivals)).GetTask().WaitAsync(_closing.Token).ConfigureAwait(false);
                await Task.Delay(s_interval, _closing.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested)
        {
        }
    }

    private void Show(
        IReadOnlyList<OtherComputer> computers, IReadOnlyDictionary<string, IReadOnlyList<SyncedStatus>> statuses,
        IReadOnlyDictionary<string, IReadOnlyList<SyncedStatus>> canonicalStatuses, IReadOnlyDictionary<string, double> arrivals)
    {
        if (_closing.IsCancellationRequested) return;

        Computers = computers;
        _statuses = statuses;
        _canonicalStatuses = canonicalStatuses;
        Arrivals = arrivals;
        foreach (Action handler in Changed?.GetInvocationList() ?? [])
        {
            try
            {
                handler();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not show what has changed about the projects on other computers.");
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _synchronizer.Changed -= OnProjectChanged;
        _others.Changed -= Refresh;
        await _closing.CancelAsync().ConfigureAwait(false);
        await _following.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
}
