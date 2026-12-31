using System.Text.Json.Nodes;
using Beutl.Agents;
using Beutl.Editor.VersionControl;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.RemoteControl;
using Beutl.Serialization;
using Beutl.Services.ComputerExports;
using Beutl.Services.ProjectSync;
using SkiaSharp;

namespace Beutl.HeadlessUITests.ProjectSync;

// The drive of a computer in a test, with projects as Beutl saves them.
internal sealed class SyncedFolder : IDisposable
{
    public SyncedFolder()
    {
        Services = new TestSyncServices(this);
    }

    public string Path { get; } = Directory.CreateTempSubdirectory("beutl-project-sync-").FullName;

    public TestSyncServices Services { get; }

    public string Get(string path) => System.IO.Path.GetFullPath(System.IO.Path.Combine([Path, .. path.Split('/')]));

    public string Write(string path, string text = "")
    {
        string file = Get(path);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
        return file;
    }

    public string WriteImage(string path, SKColor color)
    {
        string file = Get(path);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
        using var bitmap = new SKBitmap(4, 4);
        bitmap.Erase(color);
        using FileStream stream = File.Create(file);
        bitmap.Encode(stream, SKEncodedImageFormat.Png, 100);
        return file;
    }

    // A project in a folder of its own, with a scene that has an element for each of the objects.
    public string CreateProject(string name, params EngineObject[] objects)
    {
        string file = Get($"projects/{name}/{name}.bep");
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
        var scene = new Scene(96, 54, "Main") { Uri = UriHelper.CreateFromPath(Get($"projects/{name}/Main/Main.scene")) };
        for (int i = 0; i < objects.Length; i++) AddElement(scene, $"{i}.belm", objects[i], i);
        var project = new Project { Uri = UriHelper.CreateFromPath(file) };
        project.Items.Add(scene);
        CoreSerializer.StoreToUri(project, project.Uri);
        return file;
    }

    public static Element AddElement(Scene scene, string file, EngineObject obj, int layer)
    {
        var element = new Element
        {
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(1) },
            ZIndex = { Value = layer },
            Uri = UriHelper.CreateFromPath(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(scene.Uri!.LocalPath)!, file)),
        };
        element.Objects.Add(obj);
        scene.Children.Add(element);
        return element;
    }

    // Loads the project, lets change do something to it, and saves it.
    public static void Edit(string file, Action<Scene> change)
    {
        Project project = CoreSerializer.RestoreFromUri<Project>(UriHelper.CreateFromPath(file));
        change((Scene)project.Items[0]);
        CoreSerializer.StoreToUri(project, project.Uri!);
    }

    public static void SetText(string file, string text) => Edit(file, scene => GetText(scene).Text.Value = text);

    public static TextBlock GetText(Scene scene) => scene.Children.OrderBy(element => element.ZIndex.Value).SelectMany(element => element.Objects).OfType<TextBlock>().First();

    public static string ReadText(string file) => GetText(ReadScene(file)).Text.Value!;

    private static Scene ReadScene(string file) => (Scene)Read(() => CoreSerializer.RestoreFromUri<Project>(UriHelper.CreateFromPath(file))).Items[0];

    public static byte[] ReadBytes(string file) => Read(() => File.ReadAllBytes(file));

    // For whoever does not know whether the file is just being written. On Windows it cannot be opened in the moment in which another one
    // takes its place.
    private static T Read<T>(Func<T> read)
    {
        for (int left = 100; ; left--)
        {
            try
            {
                return read();
            }
            catch (Exception ex) when (left > 0 && ((ex as AggregateException)?.InnerException ?? ex) is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(10);
            }
        }
    }

    public static SourceImage CreateImage(string path) => new() { Source = { Value = ImageSource.Open(path) } };

    // Has the image of an element come from somewhere else, as when a document was made on another computer.
    public static void NameImage(string element, string reference)
    {
        string before = ReadJson(element)["Objects"]![0]!["Source"]!.GetValue<string>();
        File.WriteAllText(element, File.ReadAllText(element).Replace(before, reference, StringComparison.Ordinal));
    }

    public static TextBlock CreateText(string text) => new() { Text = { Value = text } };

    // The files of the sources of the first scene, in the order of the elements.
    public static string[] ReadImages(string file)
        => [.. ReadScene(file).Children.OrderBy(element => element.ZIndex.Value)
            .SelectMany(element => element.Objects).OfType<SourceImage>().Select(image => image.Source.Value!.Uri.LocalPath)];

    public Task<ProjectReading> ReadAsync(string file, SyncedFiles? known = null) => ProjectReader.ReadAsync(file, known ?? SyncedFiles.None, Services, CancellationToken.None);

    // Every file of the project but those that belong to this computer, with its text.
    public static Dictionary<string, string> ReadAll(string file)
    {
        string folder = System.IO.Path.GetDirectoryName(file)!;
        return Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Select(path => (Path: System.IO.Path.GetRelativePath(folder, path).Replace(System.IO.Path.DirectorySeparatorChar, '/'), File: path))
            .Where(path => !path.Path.Split('/').Contains(".beutl")).ToDictionary(path => path.Path, path => File.ReadAllText(path.File));
    }

    public static JsonObject ReadJson(string file) => (JsonObject)JsonNode.Parse(File.ReadAllText(file))!;

    public void Dispose() => TestFolders.Delete(Path);
}

// A computer whose windows are only names of files.
internal sealed class TestSyncServices(SyncedFolder folder) : ProjectSyncServices(TestShell.FontManager, new ContentHashes(null))
{
    private readonly object _gate = new();
    private readonly List<string> _projects = [];

    public Dictionary<string, string> SharedFolders { get; } = [];

    // What happens before a version is written for which everything has a place.
    public Action? Preparing { get; set; }

    public override SharedMediaFolders SharedMediaFolders
    {
        get
        {
            Preparing?.Invoke();
            return new SharedMediaFolders(SharedFolders, folder.Get("shared"));
        }
    }

    public override string ComputerName => Name;

    public string Name { get; set; } = "Test PC";

    // The projects that a window has loaded.
    public HashSet<string> Loaded { get; } = [];

    // Those that a window has closed and opened again.
    public List<string> Reopened { get; } = [];

    public List<string> Arrived { get; } = [];

    // What happens whenever a project is read, after its documents and before the rest.
    public Action? Reading { get; set; }

    public override IReadOnlyCollection<string> ProtectedFolders
    {
        get
        {
            Reading?.Invoke();
            return base.ProtectedFolders;
        }
    }

    public bool HasHistory { get; set; }

    // What the windows are busy with before a project can be changed.
    public Func<Task>? Busy { get; set; }

    // In every folder, or only in one.
    public long? FreeSpace { get; set; }

    public string? FullFolder { get; set; }

    // What happens whenever the free space is looked up, as right before files are asked for.
    public Action? CheckingSpace { get; set; }

    public override long? GetFreeSpace(string folder)
    {
        CheckingSpace?.Invoke();
        return FullFolder is null || FullFolder == folder ? FreeSpace ?? base.GetFreeSpace(folder) : base.GetFreeSpace(folder);
    }

    public IReadOnlyList<string> Projects { get { lock (_gate) return [.. _projects]; } }

    public override Task<string> GetProjectsFolderAsync() => Task.FromResult(folder.Get("projects"));

    public override Task<IReadOnlyList<string>> GetProjectsAsync() => Task.FromResult(Projects);

    public override Task AddProjectAsync(string file)
    {
        lock (_gate) _projects.Add(file);
        return Task.CompletedTask;
    }

    public override Task RemoveProjectAsync(string file)
    {
        lock (_gate) _projects.Remove(file);
        return Task.CompletedTask;
    }

    public override Task RenameProjectAsync(string file, string renamed)
    {
        lock (_gate) _projects[_projects.IndexOf(file)] = renamed;
        return Task.CompletedTask;
    }

    public override Task LookAtWindowsAsync(string file, Action<bool> tell)
    {
        lock (_gate) tell(Loaded.Contains(file));
        return Task.CompletedTask;
    }

    public override async Task<bool> TryChangeAsync(string file, Func<Task> change)
    {
        if (Busy is { } busy) await busy();
        lock (_gate)
        {
            if (Loaded.Contains(file)) return false;
        }

        await change();
        return true;
    }

    public override async Task<bool> ReplaceAsync(string file, Func<Task<string>> change)
    {
        string changed = await change();
        lock (_gate)
        {
            if (Loaded.Remove(file))
            {
                Loaded.Add(changed);
                Reopened.Add(changed);
            }
        }

        return true;
    }

    public override void OnFilesArrived(string file, IReadOnlyList<string> files)
    {
        lock (_gate) Arrived.AddRange(files);
    }

    public override async Task<bool> IsInHistoryAsync(string file, CancellationToken cancellationToken)
    {
        if (HasHistory || !HasGit || !ProjectHistory.IsThere(file)) return HasHistory;

        using ProjectHistory history = (await OpenHistoryAsync(file, cancellationToken))!;
        string root = Path.GetDirectoryName(file)!;
        return await history.Git.HasCommittedAsync([.. ProjectReader.FindDocuments(file, this).Select(document => Path.GetRelativePath(root, document))], cancellationToken);
    }

    private AgentThreadStore _threads = new(folder.Get("beutl"));

    // The conversations of the computer.
    public override AgentThreadStore Threads => _threads;

    // As in a new process, which finds the conversations of a project by its file, and does not remember where they were.
    public void ForgetThreads() => _threads = new(folder.Get("beutl"));

    // Git is installed on the computer.
    public bool HasGit { get; set; }

    public bool HasGitLfs { get; set; }

    public override Task<(bool HasGit, bool HasLfs)> FindGitAsync(CancellationToken cancellationToken) => Task.FromResult((HasGit, HasGitLfs));

    public override Task<ProjectHistory?> OpenHistoryAsync(string file, CancellationToken cancellationToken)
        => HasGit ? ProjectHistory.OpenAsync(file, TestGit.CreateLocator(HasGitLfs), CreateRunner, cancellationToken) : Task.FromResult<ProjectHistory?>(null);

    public Func<string, IGitCliRunner> CreateRunner { get; set; } = TestGit.CreateRunner;
}
