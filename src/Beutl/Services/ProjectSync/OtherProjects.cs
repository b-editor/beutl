using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Beutl.Api;
using Beutl.Logging;
using Beutl.RemoteControl;
using Beutl.Services.ComputerExports;
using Beutl.Services.OtherComputers;
using Microsoft.Extensions.Logging;

namespace Beutl.Services.ProjectSync;

// A linked computer with the projects that it lists, the last one first.
internal sealed record OtherComputer(
    RemotePublicKey Key, string Name, bool IsOnline, DateTimeOffset? LastConnectedAt, IReadOnlyList<RemoteProject> Projects);

// The projects of the linked computers. What a computer has told last stays while it is away, also for the next start.
internal sealed class OtherProjects : IAsyncDisposable
{
    // The longest side of a picture: that of a tile of the start screen on a dense display.
    private const int ThumbnailSize = 512;
    private const string ListFile = "projects.json";
    private static readonly TimeSpan s_longestPause = TimeSpan.FromMinutes(1);

    private readonly ILogger _logger = Log.CreateLogger<OtherProjects>();
    private readonly RemoteDesktopHost _host;
    private readonly RemoteDeviceStore _store;
    private readonly ComputerConnections _connections;
    private readonly Func<IReadOnlyList<RemoteComputer>> _getComputers;
    private readonly string _directory;
    private readonly object _gate = new();
    // By the computers that are linked, and guarded by _gate.
    private readonly Dictionary<RemotePublicKey, Computer> _computers = [];
    private readonly CancellationTokenSource _closing = new();

    private sealed class Computer(RemotePublicKey key, string folder, IReadOnlyList<RemoteProject> projects)
    {
        public RemotePublicKey Key => key;

        public string Folder => folder;

        public IReadOnlyList<RemoteProject> Projects { get; set; } = projects;

        // How often it has told something about them by itself.
        public int Told { get; set; }

        // The computer may have told something unheard.
        public AsyncSignal Ask { get; } = new();

        public CancellationTokenSource Stop { get; } = new();

        public Task Following { get; set; } = Task.CompletedTask;
    }

    // connections has the capability "projects", and Hear gets what they tell. getComputers knows the names of the computers, and
    // getRelayServers the servers for two of them that do not reach each other.
    public OtherProjects(
        RemoteDesktopHost host, RemoteDeviceStore store, ComputerConnections connections, Func<IReadOnlyList<RemoteComputer>> getComputers, string directory,
        Func<CancellationToken, Task<PreviewIceServer[]>>? getRelayServers = null)
    {
        CreateStream = session => new OtherProjectStream(session, getRelayServers);
        _host = host;
        _store = store;
        _connections = connections;
        _getComputers = getComputers;
        _directory = directory;
        _store.Changed += OnLinksChanged;
        FollowLinks();
    }

    // Raised on any thread. Names and whether a computer is there change with RemoteComputers.
    public event Action? Changed;

    // In the order in which the settings list the computers.
    public IReadOnlyList<OtherComputer> GetComputers()
    {
        IReadOnlyList<RemoteComputer> known = _getComputers();
        lock (_gate)
        {
            return
            [
                .. known.Where(computer => computer.IsLinked && _computers.ContainsKey(computer.Key)).Select(computer => new OtherComputer(
                    computer.Key, computer.Name, computer.State == RemoteComputerState.Online, computer.LastConnectedAt, _computers[computer.Key].Projects)),
            ];
        }
    }

    // A project of a linked computer, to be used from here.
    public OtherProjectSession CreateSession(OtherComputer computer, RemoteProject project) => new(_host, computer.Key, computer.Name, project);

    // What shows and plays it here.
    public OtherProjectPlayer CreatePlayer(OtherProjectSession session) => new(session, CreateStream(session));

    // A test sets one that needs neither a decoder nor the network.
    internal Func<OtherProjectSession, OtherProjectStream> CreateStream { get; set; }

    // Where this computer keeps what it knows of another one. It goes with the link.
    public string GetFolder(RemotePublicKey key) => Path.Combine(_directory, key.Fingerprint[..16]);

    private void OnLinksChanged(object? sender, EventArgs e) => FollowLinks();

    private void FollowLinks()
    {
        var ended = new List<Computer>();
        lock (_gate)
        {
            if (_closing.IsCancellationRequested) return;

            foreach (RemoteTrustedDevice device in _store.Computers)
            {
                if (!RemotePublicKey.TryParse(device.Key, out RemotePublicKey? key) || _computers.ContainsKey(key)) continue;

                string folder = GetFolder(key);
                var computer = new Computer(key, folder, Read(folder));
                _computers[key] = computer;
                computer.Ask.Set();
                computer.Following = Task.Run(() => FollowAsync(computer));
            }

            foreach (Computer computer in _computers.Values.Where(computer => !_store.IsLinked(computer.Key)).ToArray())
            {
                _computers.Remove(computer.Key);
                ended.Add(computer);
            }
        }

        foreach (Computer computer in ended)
        {
            computer.Stop.Cancel();
            _ = DeleteAsync(computer);
        }

        Changed?.Invoke();
    }

    private async Task DeleteAsync(Computer computer)
    {
        await computer.Following.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        try
        {
            if (Directory.Exists(computer.Folder)) Directory.Delete(computer.Folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not delete what is known of the projects of a computer that is not linked any more.");
        }
    }

    private static IReadOnlyList<RemoteProject> Read(string folder)
    {
        try
        {
            string file = Path.Combine(folder, ListFile);
            return File.Exists(file) ? JsonSerializer.Deserialize<RemoteProjectList>(File.ReadAllBytes(file), RemoteJson.Options)?.Projects ?? [] : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // The computer tells it again.
            return [];
        }
    }

    // Asks a computer for its list whenever it gets online, and stays connected to hear of changes.
    private async Task FollowAsync(Computer computer)
    {
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(computer.Stop.Token, _closing.Token);
        EventHandler ask = (_, _) => computer.Ask.Set();
        _host.PeersChanged += ask;
        try
        {
            for (int failures = 0; ;)
            {
                await computer.Ask.WaitAsync(ending.Token).ConfigureAwait(false);
                if (_host.OnlinePeers.All(peer => peer.Key != computer.Key.Value)) continue;

                try
                {
                    using ComputerConnections.Lease lease = await _connections.OpenAsync(computer.Key, ending.Token).ConfigureAwait(false);
                    lease.Connection.Lost += ask;
                    lease.Connection.Renewed += ask;
                    try
                    {
                        while (lease.Connection.LostReason is null)
                        {
                            int told;
                            lock (_gate) told = computer.Told;
                            RemoteProjectList list = await lease.Connection.RequestAsync<object?, RemoteProjectList>(
                                RemoteProjectMethods.Capability, RemoteProjectMethods.List, null, ending.Token).ConfigureAwait(false);
                            failures = 0;
                            Change(computer, before =>
                            {
                                if (computer.Told == told) return [.. list.Projects.OfType<RemoteProject>().DistinctBy(project => project.Id)];

                                // What it has told since then may be newer than its answer.
                                computer.Ask.Set();
                                return before;
                            });
                            await computer.Ask.WaitAsync(ending.Token).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        lease.Connection.Lost -= ask;
                        lease.Connection.Renewed -= ask;
                    }
                }
                catch (Exception ex) when (ex is RemoteComputerException or RemoteRpcException)
                {
                    _logger.LogInformation(ex, "Another computer could not be asked for its projects.");
                    TimeSpan pause = TimeSpan.FromSeconds(Math.Pow(2, Math.Min(++failures, 10)) / 2);
                    await Task.Delay(pause < s_longestPause ? pause : s_longestPause, ending.Token).ConfigureAwait(false);
                }

                computer.Ask.Set();
            }
        }
        catch (OperationCanceledException) when (ending.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (_closing.IsCancellationRequested)
        {
        }
        finally
        {
            _host.PeersChanged -= ask;
        }
    }

    // What a connection tells by itself, on any thread.
    public void Hear(RemotePublicKey key, string method, JsonElement? parameters)
    {
        if (method != RemoteProjectMethods.Changed || RemoteJson.FromElement<RemoteProjectsChanged>(parameters) is not { } news) return;

        Computer? computer;
        lock (_gate) computer = _computers.GetValueOrDefault(key);
        if (computer is null) return;

        Change(computer, before =>
        {
            computer.Told++;
            var projects = before.ToDictionary(project => project.Id);
            foreach (string removed in news.Removed) projects.Remove(removed);
            foreach (RemoteProject changed in news.Changed.OfType<RemoteProject>()) projects[changed.Id] = changed;
            return [.. news.Order.OfType<string>().Distinct().Where(projects.ContainsKey).Select(id => projects[id])];
        });
    }

    private void Change(Computer computer, Func<IReadOnlyList<RemoteProject>, IReadOnlyList<RemoteProject>> change)
    {
        IReadOnlyList<RemoteProject> projects;
        lock (_gate)
        {
            projects = change(computer.Projects);
            if (projects.SequenceEqual(computer.Projects)) return;

            computer.Projects = projects;
            try
            {
                Directory.CreateDirectory(computer.Folder);
                JsonHelper.WriteAtomically(
                    Path.Combine(computer.Folder, ListFile), writer => JsonSerializer.Serialize(writer, new RemoteProjectList(projects), RemoteJson.Options), journal: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not keep the projects of another computer.");
            }
        }

        Changed?.Invoke();
    }

    // The picture of a project as a JPEG file, or null when there is none and the computer cannot be asked for it.
    public async Task<string?> GetThumbnailAsync(RemotePublicKey key, RemoteProject project, CancellationToken cancellationToken)
    {
        Computer? computer;
        lock (_gate) computer = _computers.GetValueOrDefault(key);
        if (computer is null || project.ThumbnailVersion is not { } version) return null;

        // The names come from the other computer.
        string start = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(project.Id)))[..16];
        string file = Path.Combine(computer.Folder, $"{start}.{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(version)))[..16]}.jpg");
        if (File.Exists(file)) return file;
        if (_host.OnlinePeers.All(peer => peer.Key != key.Value)) return FindEarlier();

        try
        {
            using ComputerConnections.Lease lease = await _connections.OpenAsync(key, cancellationToken).ConfigureAwait(false);
            RemoteThumbnail picture = await lease.Connection.RequestAsync<RemoteThumbnailParams, RemoteThumbnail>(
                RemoteProjectMethods.Capability, RemoteProjectMethods.Thumbnail, new RemoteThumbnailParams(project.Id, ThumbnailSize), cancellationToken).ConfigureAwait(false);
            if (picture.Jpeg is not { } jpeg) return null;

            // Somebody else can have asked for a newer one meanwhile, and that one stays.
            bool isLinked, isLast;
            lock (_gate)
            {
                isLinked = _computers.GetValueOrDefault(key) == computer;
                isLast = computer.Projects.Any(known => known.Id == project.Id && known.ThumbnailVersion == version);
            }

            if (!isLinked) return null;
            if (!isLast && FindEarlier() is { } newer) return newer;

            Directory.CreateDirectory(computer.Folder);
            string temporary = $"{file}.{Guid.NewGuid():N}.tmp";
            await File.WriteAllBytesAsync(temporary, Convert.FromBase64String(jpeg), cancellationToken).ConfigureAwait(false);
            File.Move(temporary, file, overwrite: true);
            foreach (string earlier in Directory.GetFiles(computer.Folder, $"{start}.*.jpg").Where(earlier => earlier != file)) File.Delete(earlier);
            return file;
        }
        catch (Exception ex) when (ex is RemoteComputerException or RemoteRpcException or IOException or UnauthorizedAccessException or FormatException)
        {
            _logger.LogInformation(ex, "Could not get the picture of a project of another computer.");
            return FindEarlier();
        }

        string? FindEarlier() => Directory.Exists(computer.Folder) ? Directory.GetFiles(computer.Folder, $"{start}.*.jpg").FirstOrDefault() : null;
    }

    public async ValueTask DisposeAsync()
    {
        _store.Changed -= OnLinksChanged;
        Task[] following;
        lock (_gate)
        {
            _closing.Cancel();
            following = [.. _computers.Values.Select(computer => computer.Following)];
        }

        await Task.WhenAll(following).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
}
