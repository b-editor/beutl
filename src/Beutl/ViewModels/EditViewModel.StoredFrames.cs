using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Threading;
using Beutl.Configuration;
using Beutl.Media.Proxy;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.ViewModels;

// Keeps the frames that were rendered to be played later beyond what the preview does with its cache: on the disk, so that they are
// there when the scene is opened again, and through undo and redo.
public partial class EditViewModel
{
    // Frames that an edit replaces within moments are never written.
    private static readonly TimeSpan s_storeDelay = TimeSpan.FromSeconds(10);

    private readonly SceneFrames? _frames;
    private readonly DispatcherTimer _storeTimer = new(DispatcherPriority.Background) { Interval = s_storeDelay };
    private Task _frameStateTask = Task.CompletedTask;
    // What was said the last time.
    private (long Revision, FrameVersions Versions, int Skipped)? _savedFrameState;
    // Until then, what the last session left would be taken for something that nothing needs.
    private bool _areStoredFramesLoaded;

    private SceneFrames? CreateSceneFrames(Scene scene)
    {
        if (scene.Uri is not { IsFile: true } uri || EditorService.FrameStoreFactory?.Invoke() is not { } store) return null;

        // A copy of a project has scenes with the same Ids.
        string folder = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{scene.Id.Value:N}\n{uri.LocalPath}")).AsSpan(0, 16));
        return new SceneFrames(store, folder);
    }

    // After the operations of a step have dropped what they change.
    private void InitializeStoredFrames()
    {
        if (_frames is not { } frames) return;

        FrameCacheBudget budget = EditorService.FrameCacheBudget;
        budget.Register(frames);
        frames.Store.Changed += OnStoreChanged;
        HistoryManager.StateChanged.Subscribe(_ => ReturnToFramesOfStep()).DisposeWith(_disposables);
        // What an HTML composition changes by itself is no step.
        _htmlCompositionsRead.Subscribe(_ => frames.ForgetStates()).DisposeWith(_disposables);
        _storeTimer.Tick += OnStoreTimer;
        Disposable.Create(() =>
        {
            budget.Unregister(frames);
            frames.Store.Changed -= OnStoreChanged;
            _storeTimer.Stop();
        }).DisposeWith(_disposables);
        _ = LoadStoredFramesAsync(frames);

        void OnStoreChanged() => Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed && !FrameCacheManager.Value.IsDisposed) FrameCacheManager.Value.UpdateBlocks();
        });
    }

    // The frames that were rendered just now show the scene as it is at the current step.
    internal void RememberFrames()
    {
        if (_frames is null || HistoryManager.HasPendingOperations) return;

        _frames.Remember(HistoryManager.Entries[HistoryManager.CurrentIndex]);
        StoreFramesLater();
    }

    private void ReturnToFramesOfStep()
    {
        if (_disposed || _frames is null || HistoryManager.HasPendingOperations
            || !_frames.TryReturnTo(HistoryManager.Entries[HistoryManager.CurrentIndex]))
        {
            return;
        }

        FrameCacheManager.Value.UpdateBlocks();
    }

    // Whatever happens in the editor puts it off again.
    internal void StoreFramesLater()
    {
        if (_frames is null || _disposed) return;

        _storeTimer.Stop();
        _storeTimer.Start();
    }

    private void OnStoreTimer(object? sender, EventArgs e)
    {
        _storeTimer.Stop();
        if (_disposed || FrameCacheManager.Value.IsDisposed) return;

        // Playback needs the disk and the processor. It starts the timer again when it ends.
        if (Player.IsPlaybackActive) return;

        FrameCacheManager.Value.StoreKept();
        _ = SaveFrameStateAsync();
    }

    private async Task LoadStoredFramesAsync(SceneFrames frames)
    {
        try
        {
            // The scene as it was opened: an edit that comes meanwhile gives its frames new versions.
            FrameStampSource source = DescribeSavedScene();
            // The store lists what it has first.
            await frames.Store.FlushAsync();
            string stamp = await Task.Run(source.Compute);
            if (_disposed || !frames.Store.IsEnabled) return;

            // The files of a scene that is open can hold something else than the editor shows.
            if (SceneDiskChanges.HasChanged(Scene)) return;

            Rational rate = Scene.GetFrameRate();
            if (await Task.Run(() => frames.Load(stamp, rate)) is not { } skipped || _disposed || Scene.GetFrameRate() != rate) return;

            Player.SkippedFrames.Restore(rate, skipped);
            FrameCacheManager.Value.UpdateBlocks();
            Player.Rest();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not find the stored frames of the scene. ({SceneId})", SceneId);
        }
        finally
        {
            _areStoredFramesLoaded = true;
        }
    }

    // Says which frames belong to the scene as it is saved. Nothing is said while some of the scene is not saved: what was said the
    // last time still belongs to the files then.
    private async Task SaveFrameStateAsync()
    {
        if (_frames is not { Store.IsEnabled: true } frames || !_areStoredFramesLoaded || HasUnsavedSceneChanges || Workspace.HasUnsavedChanges
            || Workspace.Activity.CountOf(SessionActivityKind.AutoSave) > 0 || !_frameStateTask.IsCompleted)
        {
            return;
        }

        long revision = _sceneChangeRevision;
        FrameVersions versions = frames.Versions;
        (int Start, int End)[] skipped = Player.SkippedFrames.GetRanges();
        (long, FrameVersions, int) state = (revision, versions, skipped.Sum(static range => range.End - range.Start));
        if (_savedFrameState == state || (skipped.Length == 0 && frames.IsEmpty)) return;

        Rational rate = Scene.GetFrameRate();
        FrameStampSource source = DescribeSavedScene();
        _frameStateTask = SaveAsync();
        await _frameStateTask;

        async Task SaveAsync()
        {
            try
            {
                string stamp = await Task.Run(source.Compute);
                // An edit that was saved meanwhile can be in the files, or what something else wrote there.
                if (revision != _sceneChangeRevision || !ReferenceEquals(versions, frames.Versions) || SceneDiskChanges.HasChanged(Scene)) return;
                frames.Save(stamp, versions, rate, skipped);
                _savedFrameState = state;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not tell which stored frames belong to the scene. ({SceneId})", SceneId);
            }
        }
    }

    // While the scene is still there.
    private async ValueTask EndStoredFramesAsync()
    {
        _storeTimer.Stop();
        if (!FrameCacheManager.Value.IsDisposed) FrameCacheManager.Value.StoreKept();
        await _frameStateTask;
        await SaveFrameStateAsync();
    }

    // Everything that a picture of the saved scene depends on.
    private FrameStampSource DescribeSavedScene()
    {
        GlobalConfiguration configuration = this.GetRequiredService<GlobalConfiguration>();
        // Another scene can be shown in this one, and through that one any other.
        IEnumerable<Scene> scenes = Scene.EnumerateAllChildren<SceneDrawable>().Any() && Scene.FindHierarchicalParent<Project>() is { } project
            ? project.Items.OfType<Scene>() : [Scene];
        ImmutableArray<string> documents =
        [
            .. scenes.SelectMany(static scene => scene.Children.Select(static element => element.Uri).Prepend(scene.Uri))
                .Select(static uri => uri is { IsFile: true } ? uri.LocalPath : string.Empty)
        ];
        ImmutableArray<string> media = [.. CollectMediaUris().Select(static uri => new Uri(uri).LocalPath)];
        HashSet<string> paths = [.. media];
        string[] extensions = [.. ExtensionProvider.Extensions.Select(static extension => extension.TypeName)];
        var environment = new List<string>
        {
            $"source {configuration.EditorConfig.PreviewSourceMode.Value} {configuration.ProxyStoreConfig.DefaultPreset.Value}",
        };
        environment.AddRange(extensions.Select(static name => "extension " + name));
        environment.AddRange(AppDomain.CurrentDomain.GetAssemblies()
            .Where(assembly => !assembly.IsDynamic && assembly.GetName().Name is { } name
                && (name.StartsWith("Beutl", StringComparison.Ordinal) || extensions.Any(type => type.StartsWith(name + ".", StringComparison.Ordinal))))
            .Select(static assembly => $"build {assembly.GetName().Name} {assembly.ManifestModule.ModuleVersionId:N}"));
        environment.AddRange(this.GetRequiredService<Beutl.Media.FontManager>().FontFamilies.Select(static family => "font " + family.Name));
        if (this.GetService<IProxyStore>() is { } proxies)
        {
            environment.AddRange(proxies.Enumerate()
                .Where(entry => entry.State == ProxyState.Ready && paths.Contains(entry.Source.AbsolutePath))
                .Select(static entry => string.Create(CultureInfo.InvariantCulture, $"proxy {entry.Source.AbsolutePath} {entry.Preset} {entry.GeneratedAtUtc:O}")));
        }

        environment.Sort(StringComparer.Ordinal);
        return new FrameStampSource(documents, media, [.. environment]);
    }
}
