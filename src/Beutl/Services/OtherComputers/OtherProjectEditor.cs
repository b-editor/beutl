using System.Security.Cryptography;
using System.Text;
using Beutl.Api.Services;
using Beutl.Editor.Components.OutputTab;
using Beutl.Editor.Models;
using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.RemoteControl;
using Beutl.Services.ComputerExports;
using Beutl.Services.PrimitiveImpls;
using Beutl.ViewModels;
using Reactive.Bindings;

namespace Beutl.Services.OtherComputers;

// Stands in for the editor of a project that is on another computer. Its scene has the elements of the one over there as they are on the
// timeline, with nothing in them, and nobody edits it here. On the UI thread.
internal sealed class OtherProjectEditor : IExportEditor, IReadOnlyEditorContext
{
    private readonly IServiceProvider _services;
    private readonly ExportRuns _runs;
    private readonly ReactivePropertySlim<string?> _picture = new();
    private readonly TimelineOptionsProviderImpl _options;
    private readonly EditorClockImpl _clock;
    private readonly PlayerClock _playerClock;
    private readonly EditorSelectionImpl _selection = new();
    private readonly NoFrames _frames = new();
    private readonly FollowedPlayer _player = new();

    // editors and services are those of the window.
    public OtherProjectEditor(EditorService editors, IServiceProvider services)
    {
        EditorService = editors;
        _services = services;
        _runs = new ExportRuns(editors);
        Scene = new Scene(1920, 1080, "");
        _options = new TimelineOptionsProviderImpl(Scene);
        _clock = new EditorClockImpl(Scene);
        _playerClock = new PlayerClock(this);
    }

    // Somebody wants the playhead there, as on the timeline or in a conversation. ShowPlayhead tells where it is then.
    public event Action<MediaTime>? Sought;

    public Scene Scene { get; }

    public EditorService EditorService { get; }

    public SceneElsewhere? Elsewhere { get; private set; }

    public bool HasAllElements { get; private set; } = true;

    public CoreObject Object => Scene;

    public EditorExtension Extension => SceneEditorExtension.Instance;

    public IReactiveProperty<bool> IsEnabled { get; } = new ReactivePropertySlim<bool>(true);

    public object? GetService(Type serviceType)
    {
        if (serviceType == typeof(Scene)) return Scene;
        if (serviceType == typeof(ITimelineOptionsProvider)) return _options;
        if (serviceType == typeof(IEditorClock)) return _playerClock;
        if (serviceType == typeof(IPreviewPlayer)) return _player;
        if (serviceType == typeof(IEditorSelection)) return _selection;
        if (serviceType == typeof(IBufferStatus)) return _frames;
        if (serviceType == typeof(ExtensionProvider)) return EditorService.ExtensionProvider;
        if (serviceType == typeof(IOutputRunHost)) return _runs;
        if (serviceType == typeof(IOutputPresetStore)) return OutputPresetService.Instance;
        return serviceType == typeof(IEditorContext) ? this : _services.GetService(serviceType);
    }

    public T? FindToolTab<T>(Func<T, bool> condition) where T : IToolContext => default;

    public T? FindToolTab<T>() where T : IToolContext => default;

    public bool OpenToolTab(IToolContext item) => false;

    public void CloseToolTab(IToolContext item)
    {
    }

    // project is the one of the scene, on a computer that folder has what is kept of here.
    public void Show(ExportComputer computer, RemoteProjectOpened project, RemoteSceneInfo scene, string folder)
    {
        Show(scene);
        if (Elsewhere?.Path == scene.Path) return;

        // The queue of its exports finds it by this again.
        Scene.Id.Value = new Guid(Hash($"{computer.Key.Value}\n{project.Project.Id}\n{scene.Path}").AsSpan(0, 16));
        // As the panel names the exports of a scene here. The other system can allow names that this one does not.
        string name = project.Scenes.Count == 1 ? project.Project.Name : Path.GetFileNameWithoutExtension(scene.Path[(scene.Path.LastIndexOfAny(['/', '\\']) + 1)..]);
        Elsewhere = new SceneElsewhere(
            computer, project.Project.Id, scene.Path, RemoteFilePaths.RemoveInvalidCharacters(name, "export"),
            Path.Combine(folder, $"{Convert.ToHexStringLower(Hash(project.Project.Id))[..16]}.exports.json"), _picture);
    }

    private static byte[] Hash(string text) => SHA256.HashData(Encoding.UTF8.GetBytes(text));

    public void ShowPlayhead(MediaTime time) => _clock.Seek(time);

    // The timeline follows the playhead then.
    public void ShowPlaying(bool isPlaying) => _player.IsPlaying.Value = isPlaying;

    // The file with a frame of the scene.
    public void ShowPicture(string file) => _picture.Value = file;

    private void Show(RemoteSceneInfo scene)
    {
        Scene.Name.Value = scene.Name;
        Scene.FrameSize.Value = new PixelSize(Math.Max(1, scene.Width), Math.Max(1, scene.Height));
        Scene.FrameRate.Value = ReadRate(scene.FrameRate);
        Scene.Duration.Value = MediaTime.FromSeconds(scene.Duration);
    }

    public void Show(RemoteTimelineOverview timeline)
    {
        Scene.FrameRate.Value = ReadRate(timeline.FrameRate);
        Scene.Duration.Value = MediaTime.FromSeconds(timeline.Duration);
        if (timeline.Format is { } format)
        {
            Scene.FrameSize.Value = new PixelSize(Math.Max(1, format.Width), Math.Max(1, format.Height));
            Scene.SampleRate.Value = format.SampleRate;
            if (Enum.TryParse(format.Speakers, out SpeakerLayout speakers)) Scene.ChannelLayout.Value = speakers;
        }

        HasAllElements = !timeline.IsTruncated;
        var before = Scene.Children.ToDictionary(element => element.Id.Value);
        foreach (RemoteTimelineTrack track in timeline.Tracks)
        {
            foreach (RemoteTimelineElement told in track.Elements)
            {
                if (!Guid.TryParse(told.Id, out Guid id)) continue;

                bool isNew = !before.Remove(id, out Element? element);
                if (isNew)
                {
                    element = new Element();
                    element.Id.Value = id;
                }

                element!.Name.Value = told.Name;
                element.Start.Value = MediaTime.FromSeconds(told.Start);
                element.Length.Value = MediaTime.FromSeconds(told.Length);
                element.ZIndex.Value = track.Index;
                element.AccentColor.Value = Color.TryParse(told.Color, out Color color) ? color : Colors.Teal;
                element.IsEnabled.Value = told.IsEnabled;
                if (isNew) Scene.Children.Add(element);
            }
        }

        foreach (Element removed in before.Values) Scene.Children.Remove(removed);

        ShowNames(timeline.Tracks.Where(track => track.Name.Length > 0).ToDictionary(track => track.Index, track => track.Name));
    }

    private void ShowNames(Dictionary<int, string> names)
    {
        foreach (TimelineLayer layer in Scene.Layers.ToArray())
        {
            if (names.Remove(layer.ZIndex.Value, out string? name)) layer.Name.Value = name;
            else Scene.Layers.Remove(layer);
        }

        foreach ((int index, string name) in names)
        {
            var layer = new TimelineLayer();
            layer.ZIndex.Value = index;
            layer.Name.Value = name;
            Scene.Layers.Add(layer);
        }
    }

    private static Rational ReadRate(string rate)
        => Rational.TryParse(rate, CultureInfo.InvariantCulture, out Rational parsed) && parsed > Rational.Zero ? parsed : IFrameRateSource.DefaultFrameRate;

    public ValueTask DisposeAsync()
    {
        _clock.Dispose();
        _selection.Dispose();
        _options.Dispose();
        return ValueTask.CompletedTask;
    }

    // The exports of the queue need nothing of what is open here.
    private sealed class ExportRuns(EditorService editors) : IOutputRunHost
    {
        public IDisposable TryBeginOutputOperation() => Disposable.Empty;

        // The other computer makes it, and SentExports lists it.
        public IDisposable TrackRunningOutput(OutputProfileItem item) => Disposable.Empty;

        public IRunningOutput? FindRunningOutputWriting(string destination) => EditorWorkspace.FindRunningOutputWriting(editors, destination);
    }

    // The playhead is kept on the other computer.
    private sealed class PlayerClock(OtherProjectEditor editor) : IEditorClock
    {
        public IReadOnlyReactiveProperty<MediaTime> CurrentTime => editor._clock.CurrentTime;

        public IReadOnlyReactiveProperty<MediaTime> MaximumTime => editor._clock.MaximumTime;

        public void Seek(MediaTime time) => editor.Sought?.Invoke(time);
    }

    private sealed class FollowedPlayer : IPreviewPlayer
    {
        public ReactivePropertySlim<bool> IsPlaying { get; } = new();

        IReadOnlyReactiveProperty<bool> IPreviewPlayer.IsPlaying => IsPlaying;

        public IReadOnlyReactiveProperty<Ref<Bitmap>?> PreviewImage { get; } = new ReactivePropertySlim<Ref<Bitmap>?>();

        public IObservable<Unit> AfterRendered => Observable.Empty<Unit>();
    }

    // No frame is rendered here.
    private sealed class NoFrames : IBufferStatus
    {
        public IReadOnlyReactiveProperty<double> Start { get; } = new ReactivePropertySlim<double>();

        public IReadOnlyReactiveProperty<double> End { get; } = new ReactivePropertySlim<double>();

        public IReadOnlyReactiveProperty<CacheBlock[]> CacheBlocks { get; } = new ReactivePropertySlim<CacheBlock[]>([]);

        public void UpdateBlocks()
        {
        }

        public void ClearCache()
        {
        }

        public void LockCache(int startFrame, int endFrame)
        {
        }

        public void UnlockCache(int startFrame, int endFrame)
        {
        }

        public void DeleteCache(int startFrame, int endFrame)
        {
        }

        public long CalculateCacheByteCount(int startFrame, int endFrame) => 0;
    }
}
