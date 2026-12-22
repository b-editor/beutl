using System.Text.Json.Nodes;
using Beutl.Editor.Components.OutputTab;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

internal sealed class QueueFakeOutputContext(string name, List<string>? started = null) : IOutputContext
{
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationToken _cancellationToken;

    public OutputExtension Extension => SceneOutputExtension.Instance;

    public CoreObject Object { get; } = new TestCoreObject();

    public IReactiveProperty<string> Name { get; } = new ReactivePropertySlim<string>(name);

    public int RunCount { get; private set; }

    public Task Started => _started.Task;

    public bool CancellationRequested => _cancellationToken.IsCancellationRequested;

    public bool CompletesAtOnce { get; init; }

    public Exception? AsynchronousFailure { get; init; }

    public void Finish() => _finish.TrySetResult();

    public Task RunAsync(CancellationToken cancellationToken)
    {
        RunCount++;
        _cancellationToken = cancellationToken;
        started?.Add(name);
        _started.TrySetResult();
        if (CompletesAtOnce)
            return Task.CompletedTask;

        if (AsynchronousFailure is not null)
            return Task.FromException(AsynchronousFailure);

        return _finish.Task.WaitAsync(cancellationToken);
    }

    public void Dispose()
    {
    }

    public void WriteToJson(JsonObject json)
    {
    }

    public void ReadFromJson(JsonObject json)
    {
    }

    private sealed class TestCoreObject : CoreObject
    {
        public TestCoreObject()
        {
            Uri = new Uri(Path.Combine(BeutlHomeIsolation.CurrentHome!, $"{Guid.NewGuid():N}.scene"));
        }
    }
}

internal static class OutputQueueTestHelpers
{
    public static async Task<(Scene Scene, EditViewModel Editor)> AddSceneEditorAsync(
        Project project, EditViewModel firstEditor, string name)
    {
        string path = Path.Combine(TestShell.ProjectRoot(firstEditor), $"{name}.scene");
        var scene = new Scene(320, 180, name) { Uri = UriHelper.CreateFromPath(path) };
        CoreSerializer.StoreToUri(scene, scene.Uri);
        project.Items.Add(scene);
        TestShell.Editor.ActivateTabItem(scene);
        HeadlessTestHelpers.Settle();
        return (scene, (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value);
    }

    public static OutputProfileItem AddProfile(
        OutputService service, EditViewModel editor, QueueFakeOutputContext context, bool isChecked)
    {
        var item = new OutputProfileItem(context, editor, TestShell.Editor.ActiveWorkspace.Value);
        item.IsChecked.Value = isChecked;
        service.Items.Add(item);
        return item;
    }
}
