using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Threading;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Engine;
using Beutl.Media;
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
    // What an update of Beutl has to change for the pictures to change. The last one changes with every release.
    private static readonly Type[] s_drawingTypes = [typeof(EngineObject), typeof(Beutl.NodeGraph.GraphModel), typeof(Scene), typeof(EditViewModel)];

    // How long the editor stays open for it.
    private static readonly TimeSpan s_endTimeout = TimeSpan.FromSeconds(3);

    private readonly SceneFrames? _frames;
    private readonly DispatcherTimer _storeTimer = new(DispatcherPriority.Background) { Interval = s_storeDelay };
    private readonly ConcurrentDictionary<string, string> _openedMedia = new(StringComparer.Ordinal);
    private Task _frameStateTask = Task.CompletedTask;
    // What was said the last time.
    private (long Revision, FrameVersions Versions, string Skipped, int Generation)? _savedFrameState;
    // Until then, what the last session left would be taken for something that nothing needs.
    private bool _areStoredFramesLoaded;
    private bool _hasStoredSkippedFrames;
    // Nothing is said any more.
    private bool _hasEndedFrames;

    internal Func<FrameStampSource, string> ComputeStamp { get; set; } = static source => source.Compute();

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
        StoredFramesLoaded = LoadStoredFramesAsync(frames);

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
        // Playback needs the disk and the processor. It starts the timer again when it ends.
        if (!_disposed && !Player.IsPlaybackActive) _ = StoreFramesAsync();
    }

    internal Task StoreFramesAsync()
    {
        if (FrameCacheManager.Value.IsDisposed) return Task.CompletedTask;

        FrameCacheManager.Value.StoreKept();
        return SaveFrameStateAsync();
    }

    internal Task StoredFramesLoaded { get; private set; } = Task.CompletedTask;

    // Restored pictures may be used before the compositor has ever evaluated their nested
    // scenes. The first edit discards those pictures. A fresh render then follows live edits.
    private void WatchStoredPlacements()
    {
        Project? project = Scene.FindHierarchicalParent<Project>();
        foreach (Element element in Scene.Children)
        {
            var pending = new Stack<SceneDrawable>(element.EnumerateAllChildren<SceneDrawable>());
            if (pending.Count == 0) continue;
            var scenes = new HashSet<Scene> { Scene };
            while (pending.TryPop(out SceneDrawable? placement))
            {
                if (SceneReference.IsDynamic(placement.ReferencedScene) && project != null)
                {
                    scenes.UnionWith(project.Items.OfType<Scene>());
                    break;
                }

                if (SceneReference.Find(project, placement.ReferencedScene) is not { } inner || !scenes.Add(inner)) continue;
                foreach (SceneDrawable child in inner.EnumerateAllChildren<SceneDrawable>()) pending.Push(child);
            }

            scenes.Remove(Scene);
            if (scenes.Count == 0) continue;
            var watch = new CompositeDisposable().DisposeWith(_disposables);
            foreach (Scene inner in scenes)
            {
                inner.Edited += Changed;
                inner.Start.Edited += Changed;
                inner.FrameSize.Edited += Changed;
                Disposable.Create(() =>
                {
                    inner.Edited -= Changed;
                    inner.Start.Edited -= Changed;
                    inner.FrameSize.Edited -= Changed;
                }).DisposeWith(watch);
            }

            void Changed(object? sender, EventArgs args)
            {
                watch.Dispose();
                if (_disposed) return;
                OnNestedFrameCacheInvalidated(sender, new ElementEditedEventArgs { AffectedRange = [.. WithTransitions([element.Range])] });
            }
        }
    }

    private async Task LoadStoredFramesAsync(SceneFrames frames)
    {
        try
        {
            // The store lists what it has first, and the editor shows itself.
            await frames.Store.FlushAsync();
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
            if (_disposed || !frames.Store.IsEnabled) return;

            // An edit that comes meanwhile gives its frames new versions.
            if (!frames.IsEmpty) WatchStoredPlacements();
            FrameStampSource source = DescribeSavedScene();
            string stamp = await Task.Run(() => ComputeStamp(source));
            if (_disposed || !frames.Store.IsEnabled) return;

            // The files of a scene that is open can hold something else than the editor shows.
            if (SceneDiskChanges.HasChanged(Scene)) return;

            Rational rate = Scene.GetFrameRate();
            if (await Task.Run(() => frames.Load(stamp, rate)) is not { } skipped || frames.WasCleared
                || _disposed || Scene.GetFrameRate() != rate) return;

            _hasStoredSkippedFrames = skipped.Length > 0;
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
        (long, FrameVersions, string, int) state = (revision, versions, string.Join(' ', skipped), frames.Store.Generation);
        // Even an empty cache must supersede skipped ranges saved before the user cleared it.
        if (_savedFrameState == state || (!_hasStoredSkippedFrames && skipped.Length == 0 && frames.IsEmpty)) return;

        Rational rate = Scene.GetFrameRate();
        FrameStampSource source = DescribeSavedScene();
        _frameStateTask = SaveAsync();
        await _frameStateTask;

        async Task SaveAsync()
        {
            try
            {
                string stamp = await Task.Run(() => ComputeStamp(source));
                if (_hasEndedFrames) return;
                // An edit that was saved meanwhile can be in the files, or what something else wrote there.
                if (revision != _sceneChangeRevision || !ReferenceEquals(versions, frames.Versions) || SceneDiskChanges.HasChanged(Scene)) return;
                frames.Save(stamp, versions, rate, skipped);
                _hasStoredSkippedFrames = skipped.Length > 0;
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
        try
        {
            await EndAsync().WaitAsync(s_endTimeout);
        }
        catch (TimeoutException)
        {
            // Media in a folder on the network that is gone can take minutes. The frames are rendered again the next time.
            _logger.LogInformation("The stored frames of the scene were left as they are. ({SceneId})", SceneId);
        }
        finally
        {
            _hasEndedFrames = true;
        }

        async Task EndAsync()
        {
            await _frameStateTask;
            await StoreFramesAsync();
        }
    }

    // Everything that a picture of the saved scene depends on.
    private FrameStampSource DescribeSavedScene()
    {
        GlobalConfiguration configuration = this.GetRequiredService<GlobalConfiguration>();
        // Another scene can be shown in this one, and through that one any other.
        Scene[] scenes = Scene.EnumerateAllChildren<SceneDrawable>().Any() && Scene.FindHierarchicalParent<Project>() is { } project
            ? [.. project.Items.OfType<Scene>()] : [Scene];
        ImmutableArray<string> documents =
        [
            .. scenes.SelectMany(static scene => scene.Children.Select(static element => element.Uri).Prepend(scene.Uri))
                .Select(static uri => uri is { IsFile: true } ? uri.LocalPath : string.Empty)
        ];
        ImmutableArray<string> media =
        [
            .. scenes.Select(scene => ReferenceEquals(scene, Scene) ? _mediaReferences : new MediaReferenceIndex(scene))
                .SelectMany(static index => MissingMediaService.GetFileUris(index.GetReferences())).Select(static uri => uri.LocalPath).Distinct(StringComparer.Ordinal)
        ];
        string source = $"source {configuration.EditorConfig.PreviewSourceMode.Value} {configuration.ProxyStoreConfig.DefaultPreset.Value}";
        Type[] extensions = [.. ExtensionProvider.AllExtensions.Select(static extension => extension.GetType())];
        var fonts = this.GetRequiredService<Beutl.Media.FontManager>();
        var proxies = this.GetService<IProxyStore>();
        return new FrameStampSource(documents, media, _openedMedia, () => [source, .. DescribeEnvironment(extensions, fonts, proxies, [.. media])]);
    }

    // Runs on any thread.
    private static IEnumerable<string> DescribeEnvironment(
        Type[] extensions, Beutl.Media.FontManager fonts, IProxyStore? proxies, HashSet<string> media)
    {
        foreach (Type extension in extensions)
            yield return "extension " + extension.FullName;

        foreach (Assembly assembly in s_drawingTypes.Concat(extensions).Select(static type => type.Assembly).Distinct())
            yield return $"build {assembly.GetName().Name} {assembly.ManifestModule.ModuleVersionId:N}";

        foreach (string name in fonts.FontFamilies.Select(static family => family.Name))
            yield return "font " + name;
        foreach (string file in fonts.GetFontFiles().Values.SelectMany(static files => files).Distinct(StringComparer.Ordinal))
            yield return "font " + FrameStampSource.Describe(file);

        (FontFamily[] fallback, FontFamily? emoji) = fonts.GetFallbackFamilies();
        yield return $"font order {fonts.DefaultTypeface.FontFamily.Name} {string.Join(',', fallback.Select(static family => family.Name))} {emoji?.Name}";

        foreach (ProxyEntry entry in proxies?.Enumerate() ?? (IReadOnlyList<ProxyEntry>)[])
        {
            if (entry.State == ProxyState.Ready && media.Contains(entry.Source.AbsolutePath))
                yield return string.Create(CultureInfo.InvariantCulture, $"proxy {entry.Source.AbsolutePath} {entry.Preset} {entry.GeneratedAtUtc:O}");
        }
    }
}
