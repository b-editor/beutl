using System.Numerics;
using Beutl.ProjectSystem;
using Reactive.Bindings;

namespace Beutl.ViewModels;

internal sealed class TimelineOptionsProviderImpl : ITimelineOptionsProvider, IDisposable
{
    public TimelineOptionsProviderImpl(Scene scene)
    {
        Scene = scene;
        Options = new ReactiveProperty<TimelineOptions>(
            new TimelineOptions { BpmGrid = WithSceneBeatGrid(new BpmGridOptions()) }
        );
        Scale = Options.Select(o => o.Scale).DistinctUntilChanged();
        Offset = Options.Select(o => o.Offset).DistinctUntilChanged();
        scene.Bpm.ValueChanged += OnBpmChanged;
        scene.BeatSubdivisions.ValueChanged += OnBeatSubdivisionsChanged;
        scene.BeatOffset.ValueChanged += OnBeatOffsetChanged;
    }

    public Scene Scene { get; }

    public ReactiveProperty<TimelineOptions> Options { get; }

    public IObservable<float> Scale { get; }

    public IObservable<Vector2> Offset { get; }

    IReactiveProperty<TimelineOptions> ITimelineOptionsProvider.Options => Options;

    // The grid's tempo, subdivisions and offset belong to the scene; whether the grid shows stays with this editor.
    internal BpmGridOptions WithSceneBeatGrid(BpmGridOptions grid) =>
        grid with
        {
            Bpm = Scene.Bpm.Value,
            Subdivisions = Scene.BeatSubdivisions.Value,
            Offset = Scene.BeatOffset.Value,
        };

    private void OnBpmChanged(object? sender, PropertyValueChangedEventArgs<double> e) => FollowScene();

    private void OnBeatSubdivisionsChanged(object? sender, PropertyValueChangedEventArgs<int> e) => FollowScene();

    private void OnBeatOffsetChanged(object? sender, PropertyValueChangedEventArgs<MediaTime> e) => FollowScene();

    // An agent's edit, an undo or a load can change the scene's grid; the options the timeline draws follow it there.
    private void FollowScene()
    {
        if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(FollowScene);
            return;
        }

        TimelineOptions options = Options.Value;
        BpmGridOptions grid = WithSceneBeatGrid(options.BpmGrid);
        if (grid != options.BpmGrid)
        {
            Options.Value = options with { BpmGrid = grid };
        }
    }

    public void Dispose()
    {
        Scene.Bpm.ValueChanged -= OnBpmChanged;
        Scene.BeatSubdivisions.ValueChanged -= OnBeatSubdivisionsChanged;
        Scene.BeatOffset.ValueChanged -= OnBeatOffsetChanged;
        Options.Dispose();
    }
}
