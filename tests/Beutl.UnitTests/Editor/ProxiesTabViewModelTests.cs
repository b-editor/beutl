using System.Globalization;
using Beutl;
using Beutl.Animation;
using Beutl.Configuration;
using Beutl.Editor.Components.ProxiesTab.ViewModels;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Proxy;
using Beutl.Media.Source;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor;

[TestFixture]
public sealed class ProxiesTabViewModelTests
{
    [SetUp]
    public void InitializeConfiguration() => _testConfiguration = new();

    private GlobalConfiguration _testConfiguration = new();

    private readonly List<string> _roots = [];

    [TearDown]
    public void DeleteRoots()
    {
        foreach (string root in _roots)
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }

        _roots.Clear();
    }

    [Test]
    public void Refresh_ShowsFailureReasonOnlyForTheCurrentFailedFingerprint()
    {
        string root = CreateRoot();
        string path = CreateSourceFile(root, "clip.mov", 1024);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        ProxyFingerprint current = ProxyFingerprint.FromFile(path);
        DateTime now = DateTime.UtcNow;
        var entry = new ProxyEntry(
            current with
            {
                FileSizeBytes = 2048,
            },
            ProxyPreset.Quarter,
            ProxyState.Failed,
            "hash/quarter.mp4",
            0,
            new PixelSize(1920, 1080),
            new PixelSize(480, 270),
            now,
            now,
            "Previous transcode failed"
        );
        RegisterProxyEntry(store, entry);
        using var model = CreateViewModel(CreateContext(root, store, path));
        ProxyClipViewModel clip = model.Clips.Single();
        Assert.That(clip.IsStale.Value, Is.True);
        Assert.That(clip.FailureReason.Value, Is.Null);
        clip.UpdateEntry(entry with { Source = current });
        Assert.That(clip.IsFailed.Value, Is.True);
        Assert.That(clip.FailureReason.Value, Is.EqualTo(entry.FailureReason));
        clip.UpdateEntry(entry with { Source = current, State = ProxyState.Ready });
        Assert.That(clip.FailureReason.Value, Is.Null);
        clip.UpdateEntry(null);
        Assert.That(clip.FailureReason.Value, Is.Null);
    }

    [Test]
    public async Task RowsAndJobsSeparateDifferentDeinterlacingSettingsForOneFile()
    {
        string root = CreateRoot();
        string source = CreateSourceFile(root, "clip.mov", 1024);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        Scene scene = CreateScene(root, "test.scene");
        AddSourceVideo(scene, root, source);
        Element filtered = AddSourceVideo(scene, root, source);
        var video = (SourceVideo)filtered.Objects.Single();
        video.DeinterlaceMode.Value = DeinterlaceMode.On;
        video.DeinterlaceFrameRateMode.Value = DeinterlaceFrameRateMode.Field;
        var queue = new TestProxyJobQueue();
        using var model = CreateViewModel(CreateContext(scene, store, queue));

        var off = model.Clips.Single(clip => clip.Deinterlace.Mode == DeinterlaceMode.Off);
        var fields = model.Clips.Single(clip => clip.Deinterlace == video.GetDeinterlaceOptions());
        Assert.That(off.Source, Is.EqualTo(fields.Source));
        Assert.That(fields.DisplayName, Does.Contain("BWDIF 2×"));
        await model.GenerateAsync(off);
        await model.GenerateAsync(fields);
        Assert.That(
            queue.Pending().Select(job => job.Deinterlace),
            Is.EqualTo(new[] { off.Deinterlace, fields.Deinterlace })
        );
    }

    [Test]
    public void AnOfflineClipWithDifferentDeinterlacingSettingsStillHasAProxyRow()
    {
        string root = CreateRoot();
        string source = CreateSourceFile(root, "offline.mov", 1024);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        var fingerprint = ProxyFingerprint.FromFile(source);
        DateTime now = DateTime.UtcNow;
        RegisterProxyEntry(
            store,
            new ProxyEntry(
                fingerprint,
                ProxyPreset.Quarter,
                ProxyState.Ready,
                "hash/quarter.mp4",
                8,
                new PixelSize(1920, 1080),
                new PixelSize(480, 270),
                now,
                now,
                null
            )
        );
        Scene scene = CreateScene(root, "test.scene");
        Element element = AddSourceVideo(scene, root, source);
        ((SourceVideo)element.Objects.Single()).DeinterlaceMode.Value = DeinterlaceMode.On;
        File.Delete(source);

        using var model = CreateViewModel(CreateContext(scene, store));
        var clip = model.Clips.Single();
        Assert.That(clip.Source, Is.EqualTo(fingerprint));
        Assert.That(clip.IsMissing.Value, Is.True);
    }

    [TestCase("clip")]
    [TestCase("all")]
    [TestCase("selected")]
    [TestCase("regenerate")]
    public async Task Generation_without_a_queue_notifies_the_user(string action)
    {
        string root = CreateRoot();
        string path = CreateSourceFile(root, "clip.mov", 1024);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        var notifications = new List<Notification>();
        using var model = CreateViewModel(CreateContext(root, store, path), notify: notifications.Add);
        switch (action)
        {
            case "clip":
                await model.GenerateAsync(model.Clips.Single());
                break;
            case "all":
                await model.GenerateAllCommand.ExecuteAsync();
                break;
            case "selected":
                await model.GenerateSelectedCommand.ExecuteAsync();
                break;
            case "regenerate":
                await model.RegenerateSelectedCommand.ExecuteAsync();
                break;
        }
        Assert.That(notifications, Has.Count.EqualTo(1));
        Assert.That(notifications[0].Message, Is.EqualTo(Strings.ProxyQueueUnavailable));
        Assert.That(notifications[0].Type, Is.EqualTo(NotificationType.Warning));
    }

    [Test]
    public void Refresh_BuildsReadySummaryAndClipDisplay()
    {
        string root = CreateRoot();
        string sourcePath = CreateSourceFile(root, "clip.mov", 2048);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        ProxyFingerprint fingerprint = ProxyFingerprint.FromFile(sourcePath);
        RegisterProxyEntry(store, ReadyEntry(fingerprint, bytes: 1536));

        using var viewModel = CreateViewModel(CreateContext(root, store, sourcePath));

        ProxyClipViewModel clip = viewModel.Clips.Single();
        Assert.Multiple(() =>
        {
            Assert.That(
                viewModel.ClipSummary.Value,
                Is.EqualTo(string.Format(CultureInfo.CurrentCulture, Strings.ProxyClipSummaryFormat, 1, 1, 0, 0, 0))
            );
            Assert.That(viewModel.ProjectUsageText.Value, Is.EqualTo("1.5 KB"));
            Assert.That(viewModel.StoreUsageText.Value, Is.EqualTo("1.5 KB"));
            Assert.That(clip.Preset.Value, Is.EqualTo(ProxyPreset.Quarter));
            Assert.That(clip.State.Value, Is.EqualTo(Strings.ProxyReady));
            Assert.That(clip.IsReady.Value, Is.True);
            Assert.That(
                clip.ProxyInfoText.Value,
                Is.EqualTo(
                    string.Format(CultureInfo.CurrentCulture, Strings.ProxyInfoFormat, "1920x1080", "480x270", "1.5 KB")
                )
            );
            Assert.That(
                clip.SourceInfoText,
                Does.StartWith(
                    string.Format(CultureInfo.CurrentCulture, Strings.ProxySourceInfoFormat, "2 KB", string.Empty)
                )
            );
        });

        clip.IsSelected.Value = true;

        Assert.That(viewModel.SelectionSummary.Value, Is.EqualTo(Strings.ProxySelectedSingular));
    }

    [Test]
    public void Refresh_UsesRunningEvictionCapForStoreCapDisplay()
    {
        string root = CreateRoot();
        string sourcePath = CreateSourceFile(root, "clip.mov", 2048);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        var context = CreateContext(root, store, sourcePath);
        context.AddService<IProxyStoreCapInfo>(new TestProxyStoreCapInfo(12L * 1024 * 1024 * 1024));

        using var viewModel = CreateViewModel(context);

        Assert.That(viewModel.StoreCapText.Value, Is.EqualTo("12 GB"));
    }

    // Changing only the store cap in Settings while the tab is open must refresh StoreCapText; no other
    // signal on the open tab reflects a cap-only change until an unrelated store / job / scene refresh.
    [Test]
    public void ProxyConfigCapChange_RefreshesStoreCapText()
    {
        string root = CreateRoot();
        string sourcePath = CreateSourceFile(root, "clip.mov", 2048);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        ProxyStoreConfig config = _testConfiguration.ProxyStoreConfig;
        long originalCap = config.MaxTotalBytes.Value;
        try
        {
            config.MaxTotalBytes.Value = 10L * 1024 * 1024 * 1024;
            using var viewModel = CreateViewModel(CreateContext(root, store, sourcePath));
            Assert.That(
                viewModel.StoreCapText.Value,
                Is.EqualTo("10 GB"),
                "sanity: the tab shows the cap it was built with"
            );

            config.MaxTotalBytes.Value = 20L * 1024 * 1024 * 1024;

            Assert.That(viewModel.StoreCapText.Value, Is.EqualTo("20 GB"));
        }
        finally
        {
            config.MaxTotalBytes.Value = originalCap;
        }
    }

    [Test]
    public void Refresh_SeparatesStaleAndMissingClips()
    {
        string root = CreateRoot();
        string staleSourcePath = CreateSourceFile(root, "stale.mov", 1024);
        string missingSourcePath = CreateSourceFile(root, "missing.mov", 512);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        ProxyFingerprint oldFingerprint = ProxyFingerprint.FromFile(staleSourcePath);
        RegisterProxyEntry(
            store,
            new ProxyEntry(
                oldFingerprint,
                ProxyPreset.Quarter,
                ProxyState.Ready,
                "hash/quarter.mp4",
                768,
                new PixelSize(1280, 720),
                new PixelSize(320, 180),
                DateTime.UtcNow,
                DateTime.UtcNow,
                null
            )
        );
        File.AppendAllBytes(staleSourcePath, [1]);
        File.SetLastWriteTimeUtc(staleSourcePath, DateTime.UtcNow.AddMinutes(1));

        using var viewModel = CreateViewModel(CreateContext(root, store, staleSourcePath, missingSourcePath));

        Assert.Multiple(() =>
        {
            Assert.That(
                viewModel.ClipSummary.Value,
                Is.EqualTo(string.Format(CultureInfo.CurrentCulture, Strings.ProxyClipSummaryFormat, 2, 0, 1, 0, 1))
            );
            Assert.That(
                viewModel.Clips.Single(c => c.FileName == "stale.mov").State.Value,
                Is.EqualTo(Strings.ProxyStale)
            );
            Assert.That(
                viewModel.Clips.Single(c => c.FileName == "missing.mov").State.Value,
                Is.EqualTo(Strings.ProxyMissing)
            );
        });
    }

    [Test]
    public void Refresh_SelectsGeneratedPresetWhenConfiguredDefaultIsMissing()
    {
        string root = CreateRoot();
        string sourcePath = CreateSourceFile(root, "clip.mov", 2048);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        ProxyFingerprint fingerprint = ProxyFingerprint.FromFile(sourcePath);
        RegisterProxyEntry(store, ReadyEntry(fingerprint, ProxyPreset.Half, 1536));

        using var viewModel = CreateViewModel(CreateContext(root, store, sourcePath));

        ProxyClipViewModel clip = viewModel.Clips.Single();
        Assert.Multiple(() =>
        {
            Assert.That(clip.Preset.Value, Is.EqualTo(ProxyPreset.Half));
            Assert.That(clip.State.Value, Is.EqualTo(Strings.ProxyReady));
            Assert.That(clip.IsReady.Value, Is.True);
            Assert.That(
                clip.ProxyInfoText.Value,
                Is.EqualTo(
                    string.Format(CultureInfo.CurrentCulture, Strings.ProxyInfoFormat, "1920x1080", "960x540", "1.5 KB")
                )
            );
            Assert.That(
                viewModel.ClipSummary.Value,
                Is.EqualTo(string.Format(CultureInfo.CurrentCulture, Strings.ProxyClipSummaryFormat, 1, 1, 0, 0, 0))
            );
        });

        clip.Preset.Value = ProxyPreset.Eighth;

        Assert.Multiple(() =>
        {
            Assert.That(clip.State.Value, Is.EqualTo(Strings.ProxyMissing));
            Assert.That(clip.IsMissing.Value, Is.True);
            Assert.That(
                viewModel.ClipSummary.Value,
                Is.EqualTo(string.Format(CultureInfo.CurrentCulture, Strings.ProxyClipSummaryFormat, 1, 0, 0, 0, 1))
            );
        });
    }

    [Test]
    public void Refresh_IncludesVideoSourceNodeSources()
    {
        string root = CreateRoot();
        string sourcePath = CreateSourceFile(root, "graph.mov", 1024);
        var store = new ProxyStore(Path.Combine(root, "proxies"));

        using var viewModel = CreateViewModel(CreateGraphContext(root, store, sourcePath));

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.Clips, Has.Count.EqualTo(1));
            Assert.That(viewModel.Clips.Single().FileName, Is.EqualTo("graph.mov"));
        });
    }

    [Test]
    public void Refresh_IncludesNestedSceneVideoSources()
    {
        string root = CreateRoot();
        string sourcePath = CreateSourceFile(root, "nested.mov", 1024);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        Scene childScene = CreateScene(root, "child.scene");
        AddSourceVideo(childScene, root, sourcePath);
        Scene parentScene = CreateScene(root, "parent.scene");
        var sceneDrawable = new SceneDrawable();
        sceneDrawable.ReferencedScene.Expression = SceneReferenceTestHelper.Create(parentScene, childScene);
        AddObject(parentScene, root, sceneDrawable);

        using var viewModel = CreateViewModel(CreateContext(parentScene, store));

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.Clips, Has.Count.EqualTo(1));
            Assert.That(viewModel.Clips.Single().FileName, Is.EqualTo("nested.mov"));
        });
    }

    [Test]
    public void Refresh_IncludesOfflineSourceWhenStoreHasExistingEntry()
    {
        string root = CreateRoot();
        string sourcePath = CreateSourceFile(root, "offline.mov", 1024);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        ProxyFingerprint fingerprint = ProxyFingerprint.FromFile(sourcePath);
        ProxyEntry entry = ReadyEntry(fingerprint);
        RegisterProxyEntry(store, entry);
        File.Delete(sourcePath);

        using var viewModel = CreateViewModel(CreateContext(root, store, sourcePath));

        ProxyClipViewModel clip = viewModel.Clips.Single();
        Assert.Multiple(() =>
        {
            Assert.That(clip.FileName, Is.EqualTo("offline.mov"));
            Assert.That(clip.Source, Is.EqualTo(fingerprint));
            Assert.That(clip.IsReady.Value, Is.True);
            Assert.That(viewModel.ProjectUsageText.Value, Is.EqualTo("512 B"));
        });
    }

    // With the original offline and several same-path entries, the row must bind to the Ready proxy
    // (ranked like the resolver) rather than an earlier-enumerated Failed/Stale entry, so its state and
    // per-row delete/regenerate target the usable proxy.
    [Test]
    public void Refresh_OfflineSourceWithMultipleEntries_BindsRowToReadyEntry()
    {
        string root = CreateRoot();
        string sourcePath = CreateSourceFile(root, "offline.mov", 1024);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        ProxyFingerprint readyFp = ProxyFingerprint.FromFile(sourcePath);
        // Same path, older size/mtime: a distinct fingerprint keyed on the same AbsolutePath.
        ProxyFingerprint failedFp = readyFp with
        {
            FileSizeBytes = readyFp.FileSizeBytes + 4096,
            MtimeUtc = readyFp.MtimeUtc.AddMinutes(-10),
        };
        DateTime now = DateTime.UtcNow;
        // Register the Failed entry first so a naive FirstOrDefault would bind the row to it.
        RegisterProxyEntry(
            store,
            new ProxyEntry(
                failedFp,
                ProxyPreset.Quarter,
                ProxyState.Failed,
                "hash/failed.mp4",
                256,
                new PixelSize(1920, 1080),
                new PixelSize(480, 270),
                now,
                now,
                "boom"
            )
        );
        RegisterProxyEntry(
            store,
            new ProxyEntry(
                readyFp,
                ProxyPreset.Quarter,
                ProxyState.Ready,
                "hash/ready.mp4",
                512,
                new PixelSize(1920, 1080),
                new PixelSize(480, 270),
                now,
                now,
                null
            )
        );
        File.Delete(sourcePath);

        using var viewModel = CreateViewModel(CreateContext(root, store, sourcePath));

        ProxyClipViewModel clip = viewModel.Clips.Single();
        Assert.Multiple(() =>
        {
            Assert.That(
                clip.Source,
                Is.EqualTo(readyFp),
                "the offline row must bind to the Ready entry, not the earlier Failed one"
            );
            Assert.That(clip.IsReady.Value, Is.True);
        });
    }

    // With Ready entries from different source versions for the same offline path, the row must bind to
    // the newest version (mirroring ProxyResolver.ResolveByPath), even when an older version's proxy is
    // denser — otherwise delete/regenerate would target a stale proxy the preview no longer decodes.
    [Test]
    public void Refresh_OfflineSourceWithReadyEntriesFromDifferentVersions_BindsNewest()
    {
        string root = CreateRoot();
        string sourcePath = CreateSourceFile(root, "offline.mov", 1024);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        ProxyFingerprint newFp = ProxyFingerprint.FromFile(sourcePath);
        // Older source version (distinct size/mtime), a denser Half proxy generated earlier.
        ProxyFingerprint oldFp = newFp with
        {
            FileSizeBytes = newFp.FileSizeBytes + 4096,
            MtimeUtc = newFp.MtimeUtc.AddMinutes(-10),
        };
        var oldTime = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var newTime = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        RegisterProxyEntry(
            store,
            new ProxyEntry(
                oldFp,
                ProxyPreset.Half,
                ProxyState.Ready,
                "hash/old-half.mp4",
                768,
                new PixelSize(1920, 1080),
                new PixelSize(960, 540),
                oldTime,
                oldTime,
                null
            )
        );
        RegisterProxyEntry(
            store,
            new ProxyEntry(
                newFp,
                ProxyPreset.Quarter,
                ProxyState.Ready,
                "hash/new-quarter.mp4",
                512,
                new PixelSize(1920, 1080),
                new PixelSize(480, 270),
                newTime,
                newTime,
                null
            )
        );
        File.Delete(sourcePath);

        ProxyStoreConfig config = _testConfiguration.ProxyStoreConfig;
        int originalDefault = config.DefaultPreset.Value;
        try
        {
            // Default preset Half: the denser old Half is under the cap, so density-only ranking would
            // bind the old version; the newest-version filter must beat that and bind the new Quarter.
            config.DefaultPreset.Value = (int)ProxyPreset.Half;
            using var viewModel = CreateViewModel(CreateContext(root, store, sourcePath));

            ProxyClipViewModel clip = viewModel.Clips.Single();
            Assert.That(
                clip.Source,
                Is.EqualTo(newFp),
                "the row must bind to the newest source version, not a denser older proxy"
            );
        }
        finally
        {
            config.DefaultPreset.Value = originalDefault;
        }
    }

    // If the newest same-path source has only a Failed entry (regeneration failed) while an older Ready
    // proxy lingers, the row must bind to the newest source's state, not the stale older Ready — matching
    // the preview, which serves no proxy for the current source.
    [Test]
    public void Refresh_OfflineSourceWithNewerFailedVersion_BindsNewestNotOldReady()
    {
        string root = CreateRoot();
        string sourcePath = CreateSourceFile(root, "offline.mov", 1024);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        ProxyFingerprint newFp = ProxyFingerprint.FromFile(sourcePath);
        ProxyFingerprint oldFp = newFp with
        {
            FileSizeBytes = newFp.FileSizeBytes + 4096,
            MtimeUtc = newFp.MtimeUtc.AddMinutes(-10),
        };
        var oldTime = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var newTime = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        // Older source: a Ready proxy generated earlier. Newer source: only a Failed entry, generated later.
        RegisterProxyEntry(
            store,
            new ProxyEntry(
                oldFp,
                ProxyPreset.Quarter,
                ProxyState.Ready,
                "hash/old-ready.mp4",
                512,
                new PixelSize(1920, 1080),
                new PixelSize(480, 270),
                oldTime,
                oldTime,
                null
            )
        );
        RegisterProxyEntry(
            store,
            new ProxyEntry(
                newFp,
                ProxyPreset.Quarter,
                ProxyState.Failed,
                "hash/new-failed.mp4",
                0,
                new PixelSize(1920, 1080),
                new PixelSize(480, 270),
                newTime,
                newTime,
                "boom"
            )
        );
        File.Delete(sourcePath);

        using var viewModel = CreateViewModel(CreateContext(root, store, sourcePath));

        ProxyClipViewModel clip = viewModel.Clips.Single();
        Assert.Multiple(() =>
        {
            Assert.That(
                clip.Source,
                Is.EqualTo(newFp),
                "the row must bind to the newest source, not the stale older Ready"
            );
            Assert.That(clip.IsReady.Value, Is.False);
        });
    }

    // With multiple Ready entries for an offline path, the row must bind to the fingerprint preview
    // decoding picks: the densest within the default-preset density cap (mirroring ProxyResolver), not
    // simply the densest overall.
    [Test]
    public void Refresh_OfflineSourceWithMultipleReadyEntries_BindsWithinDefaultPresetDensityCap()
    {
        string root = CreateRoot();
        string sourcePath = CreateSourceFile(root, "offline.mov", 1024);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        ProxyFingerprint sourceFp = ProxyFingerprint.FromFile(sourcePath);
        // One source version, two Ready presets keyed on the same fingerprint: Quarter density 0.25
        // (480/1920), Half density 0.5 (960/1920). Register the denser Half first.
        RegisterProxyEntry(store, ReadyEntry(sourceFp, ProxyPreset.Half, 768));
        RegisterProxyEntry(store, ReadyEntry(sourceFp));
        File.Delete(sourcePath);

        ProxyStoreConfig config = _testConfiguration.ProxyStoreConfig;
        int originalDefault = config.DefaultPreset.Value;
        try
        {
            // Cap at Quarter (density 0.25): the capped pick is the Quarter proxy, not the denser Half.
            config.DefaultPreset.Value = (int)ProxyPreset.Quarter;
            using var viewModel = CreateViewModel(CreateContext(root, store, sourcePath));

            Assert.That(
                viewModel.Clips.Single().Preset.Value,
                Is.EqualTo(ProxyPreset.Quarter),
                "the row must bind to the density-capped Quarter proxy preview would decode, not the densest Half"
            );
        }
        finally
        {
            config.DefaultPreset.Value = originalDefault;
        }
    }

    [Test]
    public void Refresh_IncludesAnimatedSourceVideoValues()
    {
        string root = CreateRoot();
        string firstPath = CreateSourceFile(root, "first.mov", 1024);
        string secondPath = CreateSourceFile(root, "second.mov", 1024);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        Scene scene = CreateScene(root, "animated.scene");
        var drawable = new SourceVideo();
        drawable.Source.Value = CreateVideoSource(firstPath);
        var animation = new KeyFrameAnimation<VideoSource?>();
        animation.KeyFrames.Add(
            new KeyFrame<VideoSource?>
            {
                KeyTime = { Value = MediaTime.FromSeconds(1) },
                Value = { Value = CreateVideoSource(secondPath) },
            }
        );
        drawable.Source.SetKeyFrameAnimation(animation);
        AddObject(scene, root, drawable);

        using var viewModel = CreateViewModel(CreateContext(scene, store));

        Assert.That(
            viewModel.Clips.Select(static clip => clip.FileName),
            Is.EquivalentTo(new[] { "first.mov", "second.mov" })
        );
    }

    [Test]
    public async Task RegenerateAsync_KeepsExistingProxyUntilReplacementSucceeds()
    {
        string root = CreateRoot();
        string sourcePath = CreateSourceFile(root, "clip.mov", 2048);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        ProxyFingerprint fingerprint = ProxyFingerprint.FromFile(sourcePath);
        ProxyEntry entry = ReadyEntry(fingerprint, bytes: 1536);
        RegisterProxyEntry(store, entry);
        var queue = new TestProxyJobQueue();

        using var viewModel = CreateViewModel(CreateContext(root, store, queue, sourcePath));

        await viewModel.GenerateAsync(viewModel.Clips.Single());

        Assert.Multiple(() =>
        {
            Assert.That(store.TryGet(entry.Source, entry.Preset), Is.EqualTo(entry));
            Assert.That(queue.Pending().Single().Source, Is.EqualTo(fingerprint));
        });
    }

    [Test]
    public void Refresh_AttachesPendingQueueJobToMatchingClip()
    {
        string root = CreateRoot();
        string sourcePath = CreateSourceFile(root, "queued.mov", 4096);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        ProxyFingerprint fingerprint = ProxyFingerprint.FromFile(sourcePath);
        var job = new ProxyJob(fingerprint, ProxyPreset.Quarter)
        {
            Status = ProxyJobStatus.Running,
            LatestProgress = new ProxyJobProgress(0.42, null),
        };
        var queue = new TestProxyJobQueue(job);

        using var viewModel = CreateViewModel(CreateContext(root, store, queue, sourcePath));

        ProxyClipViewModel clip = viewModel.Clips.Single();
        Assert.Multiple(() =>
        {
            Assert.That(clip.HasJob.Value, Is.True);
            Assert.That(clip.JobStatus.Value, Is.EqualTo(Strings.ProxyJobStatusRunning));
            Assert.That(clip.JobProgressValue.Value, Is.EqualTo(0.42).Within(0.001));
            Assert.That(clip.JobProgressText.Value, Is.EqualTo(0.42.ToString("P0", CultureInfo.CurrentCulture)));
        });

        clip.CancelJobCommand.Execute();

        Assert.That(queue.CanceledJobIds, Is.EqualTo(new[] { job.JobId }));
    }

    [Test]
    public void Refresh_IncludesSourcesFromAllProjectScenes()
    {
        string root = CreateRoot();
        string path1 = CreateSourceFile(root, "scene1.mov", 1024);
        string path2 = CreateSourceFile(root, "scene2.mov", 1024);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        Scene scene1 = CreateScene(root, "scene1.scene");
        AddSourceVideo(scene1, root, path1);
        Scene scene2 = CreateScene(root, "scene2.scene");
        AddSourceVideo(scene2, root, path2);
        var project = new Project();
        project.Items.Add(scene1);
        project.Items.Add(scene2);

        using var viewModel = CreateViewModel(CreateContext(scene1, store));

        Assert.That(
            viewModel.Clips.Select(static clip => clip.FileName),
            Is.EquivalentTo(new[] { "scene1.mov", "scene2.mov" })
        );
    }

    [Test]
    public void Refresh_SymlinkedSourceWithMovedTarget_DoesNotMatchStoredTargetEntry()
    {
        string root = CreateRoot();
        string target = CreateSourceFile(root, "target.mov", 1024);
        string link = Path.Combine(root, "link.mov");
        SymbolicLinks.CreateOrIgnore(link, target);

        var store = new ProxyStore(Path.Combine(root, "proxies"));
        ProxyFingerprint resolved = ProxyFingerprint.FromFile(link);
        RegisterProxyEntry(store, ReadyEntry(resolved));

        // Moving the target makes fingerprinting fail; offline matching uses the link path.
        File.Move(target, Path.Combine(root, "moved.mov"));

        var scene = CreateScene(root, "symlink.scene");
        AddSourceVideo(scene, root, link);

        using var viewModel = CreateViewModel(CreateContext(scene, store));

        Assert.That(viewModel.Clips, Is.Empty);
    }

    // Project-wide actions scan every scene, so an edit in a scene other than the tab's own must
    // still refresh the clip list.
    [Test]
    public void SceneEdited_InAnotherProjectScene_RefreshesClipList()
    {
        string root = CreateRoot();
        string path1 = CreateSourceFile(root, "scene1.mov", 1024);
        string path2 = CreateSourceFile(root, "scene2.mov", 1024);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        Scene scene1 = CreateScene(root, "scene1.scene");
        AddSourceVideo(scene1, root, path1);
        Scene scene2 = CreateScene(root, "scene2.scene");
        var project = new Project();
        project.Items.Add(scene1);
        project.Items.Add(scene2);

        using var viewModel = CreateViewModel(CreateContext(scene1, store), synchronousRefresh: true);
        Assert.That(viewModel.Clips, Has.Count.EqualTo(1));

        AddSourceVideo(scene2, root, path2);

        Assert.That(
            viewModel.Clips.Select(static clip => clip.FileName),
            Is.EquivalentTo(new[] { "scene1.mov", "scene2.mov" })
        );
    }

    [Test]
    public void OnStoreChanged_TouchEvent_PreservesClipSelection()
    {
        string root = CreateRoot();
        string sourcePath = CreateSourceFile(root, "clip.mov", 1024);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        ProxyFingerprint fingerprint = ProxyFingerprint.FromFile(sourcePath);
        RegisterProxyEntry(store, ReadyEntry(fingerprint));

        // Run the coalesced rebuild synchronously: with the real (never-pumped) test dispatcher
        // a scheduled rebuild would silently not run and the assertion below would be vacuous.
        using var viewModel = CreateViewModel(CreateContext(root, store, sourcePath), synchronousRefresh: true);
        ProxyClipViewModel clip = viewModel.Clips.Single();
        clip.ToggleSelection();

        // A Touch event (preview resolving a proxy) must not rebuild the clip list and drop selection.
        store.Touch(fingerprint, ProxyPreset.Quarter, DateTime.UtcNow);
        // Write the touch now, or its deferred flush recreates the root after TearDown deletes it.
        store.FlushAsync(CancellationToken.None).GetAwaiter().GetResult();

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.Clips.Single(), Is.SameAs(clip));
            Assert.That(clip.IsSelected.Value, Is.True);
        });
    }

    [Test]
    public void OnStoreChanged_RegisteredEvent_PreservesClipSelection()
    {
        string root = CreateRoot();
        string sourcePath = CreateSourceFile(root, "clip.mov", 1024);
        var store = new ProxyStore(Path.Combine(root, "proxies"));

        using var viewModel = CreateViewModel(CreateContext(root, store, sourcePath), synchronousRefresh: true);
        ProxyClipViewModel clip = viewModel.Clips.Single();
        clip.ToggleSelection();
        string selectedPath = clip.Path;

        // A background proxy finishing raises Registered, which rebuilds the clip list; the user's
        // selection must survive the rebuild, not just the selected preset.
        ProxyFingerprint fingerprint = ProxyFingerprint.FromFile(sourcePath);
        RegisterProxyEntry(store, ReadyEntry(fingerprint));

        Assert.That(viewModel.Clips.Single(c => c.Path == selectedPath).IsSelected.Value, Is.True);
    }

    [Test]
    public async Task Delete_CancelsMatchingQueuedGeneration()
    {
        string root = CreateRoot();
        string sourcePath = CreateSourceFile(root, "clip.mov", 1024);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        var queue = new TestProxyJobQueue();

        using var viewModel = CreateViewModel(CreateContext(root, store, queue, sourcePath));
        ProxyClipViewModel clip = viewModel.Clips.Single();
        ProxyJob job = await queue.EnqueueAsync(clip.Source, clip.Preset.Value);

        viewModel.Delete(clip);

        // Otherwise the in-flight generation would re-register the proxy on success and undo the delete.
        Assert.That(queue.CanceledJobIds, Does.Contain(job.JobId));
    }

    [Test]
    public void DefaultPresetChanged_UpdatesRowsOnPreviousDefault_KeepsExplicitChoices()
    {
        string root = CreateRoot();
        string firstPath = CreateSourceFile(root, "first.mov", 1024);
        string secondPath = CreateSourceFile(root, "second.mov", 1024);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        ProxyStoreConfig config = _testConfiguration.ProxyStoreConfig;
        int originalDefault = config.DefaultPreset.Value;
        try
        {
            config.DefaultPreset.Value = (int)ProxyPreset.Quarter;
            using var viewModel = CreateViewModel(CreateContext(root, store, firstPath, secondPath));
            ProxyClipViewModel following = viewModel.Clips[0];
            ProxyClipViewModel explicitChoice = viewModel.Clips[1];
            explicitChoice.Preset.Value = ProxyPreset.Eighth;

            config.DefaultPreset.Value = (int)ProxyPreset.Half;

            Assert.Multiple(() =>
            {
                Assert.That(following.Preset.Value, Is.EqualTo(ProxyPreset.Half));
                Assert.That(explicitChoice.Preset.Value, Is.EqualTo(ProxyPreset.Eighth));
            });
        }
        finally
        {
            config.DefaultPreset.Value = originalDefault;
        }
    }

    // A row the user explicitly set to a preset that happens to equal the current default must keep
    // that choice when the default later changes — the old value-equality sweep overwrote it because it
    // could not tell an explicit pick from a row merely showing the default.
    [Test]
    public void DefaultPresetChanged_KeepsExplicitChoiceEqualToOldDefault()
    {
        string root = CreateRoot();
        string firstPath = CreateSourceFile(root, "first.mov", 1024);
        string secondPath = CreateSourceFile(root, "second.mov", 1024);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        ProxyStoreConfig config = _testConfiguration.ProxyStoreConfig;
        int originalDefault = config.DefaultPreset.Value;
        try
        {
            config.DefaultPreset.Value = (int)ProxyPreset.Quarter;
            using var viewModel = CreateViewModel(CreateContext(root, store, firstPath, secondPath));
            ProxyClipViewModel following = viewModel.Clips[0];
            ProxyClipViewModel explicitEqual = viewModel.Clips[1];
            // Change away and back so the row explicitly lands on Quarter (the current default) via a real
            // dropdown change: the row now shows the default value but is no longer following it.
            explicitEqual.Preset.Value = ProxyPreset.Half;
            explicitEqual.Preset.Value = ProxyPreset.Quarter;

            config.DefaultPreset.Value = (int)ProxyPreset.Eighth;

            Assert.Multiple(() =>
            {
                Assert.That(
                    following.Preset.Value,
                    Is.EqualTo(ProxyPreset.Eighth),
                    "the following row tracks the new default"
                );
                Assert.That(
                    explicitEqual.Preset.Value,
                    Is.EqualTo(ProxyPreset.Quarter),
                    "the explicit choice equal to the old default must not be swept to the new default"
                );
            });
        }
        finally
        {
            config.DefaultPreset.Value = originalDefault;
        }
    }

    // A row pinned to an existing proxy is IsFollowingDefault=false; once that proxy is deleted and the
    // list rebuilds, the now proxy-less row must revert to following the default (it re-derives its state)
    // rather than staying stuck on the old preset when the default later changes.
    [Test]
    public void DefaultPresetChanged_ProxyPinnedRowRevertsToFollowingAfterProxyDeleted()
    {
        string root = CreateRoot();
        string sourcePath = CreateSourceFile(root, "clip.mov", 1024);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        ProxyStoreConfig config = _testConfiguration.ProxyStoreConfig;
        int originalDefault = config.DefaultPreset.Value;
        try
        {
            config.DefaultPreset.Value = (int)ProxyPreset.Quarter;
            ProxyFingerprint fingerprint = ProxyFingerprint.FromFile(sourcePath);
            RegisterProxyEntry(store, ReadyEntry(fingerprint));

            using var viewModel = CreateViewModel(CreateContext(root, store, sourcePath), synchronousRefresh: true);
            Assume.That(
                viewModel.Clips.Single().IsFollowingDefault,
                Is.False,
                "the row is pinned to the existing Ready proxy, so it does not follow the default"
            );

            // Deleting the proxy raises a store Changed event that rebuilds the list; the rebuilt row is
            // proxy-less and must re-derive follow state to true.
            store.Delete(fingerprint, ProxyPreset.Quarter);
            Assume.That(
                viewModel.Clips.Single().IsFollowingDefault,
                Is.True,
                "the rebuilt proxy-less row reverts to following the default"
            );

            config.DefaultPreset.Value = (int)ProxyPreset.Half;

            Assert.That(
                viewModel.Clips.Single().Preset.Value,
                Is.EqualTo(ProxyPreset.Half),
                "the reverted row tracks the new default instead of staying on the stale preset"
            );
        }
        finally
        {
            config.DefaultPreset.Value = originalDefault;
        }
    }

    // Refresh re-associates prior row state by the canonical Source.AbsolutePath, not the raw LocalPath.
    // A symlink and its target resolve to the same AbsolutePath but different LocalPaths; after an explicit
    // preset pick on the merged row, dropping the symlink element (leaving the target) must keep the choice.
    [Test]
    public void Refresh_ExplicitChoiceSurvivesPathSpellingChange_KeyedByAbsolutePath()
    {
        string root = CreateRoot();
        string target = CreateSourceFile(root, "target.mov", 1024);
        string link = Path.Combine(root, "link.mov");
        SymbolicLinks.CreateOrIgnore(link, target);

        var store = new ProxyStore(Path.Combine(root, "proxies"));
        Scene scene = CreateScene(root, "test.scene");
        // Both elements resolve to the same AbsolutePath, so enumeration dedupes them into one row whose
        // Path is the first-seen (link) spelling.
        Element linkElement = AddSourceVideo(scene, root, link);
        AddSourceVideo(scene, root, target);

        using var viewModel = CreateViewModel(CreateContext(scene, store), synchronousRefresh: true);
        ProxyClipViewModel clip = viewModel.Clips.Single();
        Assume.That(clip.Path, Is.EqualTo(link), "the merged row takes the first-seen (link) spelling");
        clip.Preset.Value = ProxyPreset.Half;

        // Drop the link element; the target element still yields the same AbsolutePath, so the explicit
        // Half choice must re-associate even though the row's Path spelling is now the target's.
        scene.Children.Remove(linkElement);

        ProxyClipViewModel rebuilt = viewModel.Clips.Single();
        Assert.Multiple(() =>
        {
            Assert.That(rebuilt.Path, Is.EqualTo(target), "the row now uses the target spelling");
            Assert.That(
                rebuilt.Preset.Value,
                Is.EqualTo(ProxyPreset.Half),
                "the explicit choice re-associates by AbsolutePath despite the changed Path spelling"
            );
        });
    }

    // Generate All / Delete act on Clips, so the list must track project edits made while the tab
    // is open — not just proxy store/queue events.
    [Test]
    public void SceneEdited_AddingAndRemovingVideoElements_RebuildsClipList()
    {
        string root = CreateRoot();
        string firstPath = CreateSourceFile(root, "first.mov", 1024);
        string secondPath = CreateSourceFile(root, "second.mov", 1024);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        Scene scene = CreateScene(root, "test.scene");
        AddSourceVideo(scene, root, firstPath);

        using var viewModel = CreateViewModel(CreateContext(scene, store), synchronousRefresh: true);
        Assert.That(viewModel.Clips, Has.Count.EqualTo(1));

        Element added = AddSourceVideo(scene, root, secondPath);
        Assert.That(viewModel.Clips, Has.Count.EqualTo(2));

        scene.Children.Remove(added);
        Assert.That(viewModel.Clips, Has.Count.EqualTo(1));
    }

    [Test]
    public void Delete_WhenProxyFileCannotBeDeleted_SurfacesFailureInStatusMessage()
    {
        string root = CreateRoot();
        string sourcePath = CreateSourceFile(root, "clip.mov", 1024);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        ProxyFingerprint fingerprint = ProxyFingerprint.FromFile(sourcePath);
        RegisterProxyEntry(store, ReadyEntry(fingerprint));

        var notifications = new List<Notification>();
        using var viewModel = CreateViewModel(
            CreateContext(root, new UndeletableStore(store), sourcePath),
            notify: notifications.Add
        );
        ProxyClipViewModel clip = viewModel.Clips.Single();

        viewModel.Delete(clip);

        Assert.That(notifications.Single().Message, Is.EqualTo(Strings.ProxyDeleteFailedSingular));
        Assert.That(notifications.Single().Type, Is.EqualTo(NotificationType.Error));
    }

    // The store removes the index entry before reclaiming the file. A preview reader pins the proxy, so
    // the store retires it and unlinks it when the last reader unpins it; that deferred cleanup must not
    // be reported as an in-use failure. Otherwise the entry is already gone when the user reads the error,
    // and a second click "succeeds" only because there is nothing left to delete.
    [Test]
    public void Delete_PinnedProxy_ReportsSuccessAndDefersFileCleanup()
    {
        string root = CreateRoot();
        string sourcePath = CreateSourceFile(root, "clip.mov", 1024);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        ProxyFingerprint fingerprint = ProxyFingerprint.FromFile(sourcePath);
        ProxyEntry entry = ReadyEntry(fingerprint);
        RegisterProxyEntry(store, entry);
        string proxyPath = Path.Combine(
            store.StoreRootPath,
            entry.ProxyFileRelative.Replace('/', Path.DirectorySeparatorChar)
        );

        var resolver = new ProxyResolver(store);
        var resolution = new ProxyResolution(
            proxyPath,
            entry.Source,
            entry.Preset,
            entry.OriginalLogicalFrameSize,
            entry.ProxyDecodedFrameSize
        );
        using IDisposable pin = resolver.Pin(resolution);
        using var reader = new FileStream(proxyPath, FileMode.Open, FileAccess.Read, FileShare.Read);

        var notifications = new List<Notification>();
        using var viewModel = CreateViewModel(CreateContext(root, store, sourcePath), notify: notifications.Add);
        ProxyClipViewModel clip = viewModel.Clips.Single();

        viewModel.Delete(clip);

        Assert.Multiple(() =>
        {
            Assert.That(notifications, Is.Empty);
            Assert.That(store.TryGet(fingerprint, ProxyPreset.Quarter), Is.Null);
            Assert.That(File.Exists(proxyPath), Is.True, "the pinned file is retired, not deleted synchronously");
        });
    }

    // A file that survives a successful Delete for any other reason (for example an external sharing
    // violation) is also pending reclaim, not a failure of the index removal.
    [Test]
    public void Delete_WhenProxyFileSurvivesDelete_DoesNotReportFailure()
    {
        string root = CreateRoot();
        string sourcePath = CreateSourceFile(root, "clip.mov", 1024);
        var inner = new ProxyStore(Path.Combine(root, "proxies"));
        ProxyFingerprint fingerprint = ProxyFingerprint.FromFile(sourcePath);
        RegisterProxyEntry(inner, ReadyEntry(fingerprint));

        var notifications = new List<Notification>();
        using var viewModel = CreateViewModel(
            CreateContext(root, new RestoreFileOnDeleteStore(inner), sourcePath),
            notify: notifications.Add
        );
        ProxyClipViewModel clip = viewModel.Clips.Single();

        viewModel.Delete(clip);

        Assert.Multiple(() =>
        {
            Assert.That(notifications, Is.Empty);
            Assert.That(inner.TryGet(fingerprint, ProxyPreset.Quarter), Is.Null);
        });
    }

    [Test]
    public void Delete_WhenEntryAlreadyGone_DoesNotReportFailure()
    {
        string root = CreateRoot();
        string sourcePath = CreateSourceFile(root, "clip.mov", 1024);
        var store = new ProxyStore(Path.Combine(root, "proxies"));

        var notifications = new List<Notification>();
        using var viewModel = CreateViewModel(CreateContext(root, store, sourcePath), notify: notifications.Add);
        ProxyClipViewModel clip = viewModel.Clips.Single();

        // No entry is registered, so Delete returns false for "not found" — a benign race,
        // not an in-use failure the user must be told about.
        viewModel.Delete(clip);

        Assert.That(notifications, Is.Empty);
    }

    [Test]
    public void Delete_CancelsJobKeyedOnStaleEntrySource()
    {
        string root = CreateRoot();
        string sourcePath = CreateSourceFile(root, "clip.mov", 1024);
        var store = new ProxyStore(Path.Combine(root, "proxies"));

        // A store entry left over from a prior version of the file: same path, older size/mtime, so it
        // matches the current clip by AbsolutePath but is a distinct fingerprint (the clip's EntrySource).
        ProxyFingerprint current = ProxyFingerprint.FromFile(sourcePath);
        ProxyFingerprint stale = current with
        {
            FileSizeBytes = current.FileSizeBytes + 4096,
            MtimeUtc = current.MtimeUtc.AddMinutes(-5),
        };
        RegisterProxyEntry(store, ReadyEntry(stale));

        var job = new ProxyJob(stale, ProxyPreset.Quarter);
        var queue = new TestProxyJobQueue(job);
        using var viewModel = CreateViewModel(CreateContext(root, store, queue, sourcePath));
        ProxyClipViewModel clip = viewModel.Clips.Single();
        Assume.That(clip.EntrySource, Is.EqualTo(stale));
        Assume.That(clip.Source, Is.Not.EqualTo(stale));

        viewModel.Delete(clip);

        // A job keyed on the stale EntrySource (not the current Source) must still be cancelled, or it
        // would re-register the deleted proxy on success.
        Assert.That(queue.CanceledJobIds, Does.Contain(job.JobId));
    }

    [Test]
    public void ToggleSelection_InvertsClipSelection()
    {
        string root = CreateRoot();
        string sourcePath = CreateSourceFile(root, "clip.mov", 1024);
        var store = new ProxyStore(Path.Combine(root, "proxies"));

        using var viewModel = CreateViewModel(CreateContext(root, store, sourcePath));

        ProxyClipViewModel clip = viewModel.Clips.Single();
        clip.ToggleSelection();

        Assert.Multiple(() =>
        {
            Assert.That(clip.IsSelected.Value, Is.True);
            Assert.That(viewModel.SelectionSummary.Value, Is.EqualTo(Strings.ProxySelectedSingular));
        });

        clip.ToggleSelection();

        Assert.Multiple(() =>
        {
            Assert.That(clip.IsSelected.Value, Is.False);
            Assert.That(
                viewModel.SelectionSummary.Value,
                Is.EqualTo(string.Format(CultureInfo.CurrentCulture, Strings.ProxySelectedPlural, 0))
            );
        });
    }

    [Test]
    public async Task DeleteAllForProject_DeletesSharedCacheEntriesWhenConfirmed()
    {
        string root = CreateRoot();
        string sourcePath = CreateSourceFile(root, "clip.mov", 2048);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        ProxyFingerprint fingerprint = ProxyFingerprint.FromFile(sourcePath);
        ProxyEntry entry = ReadyEntry(fingerprint, bytes: 1536);
        RegisterProxyEntry(store, entry);

        using var viewModel = CreateViewModel(CreateContext(root, store, sourcePath));
        int? confirmedCount = null;
        viewModel.ConfirmDeleteAllForProjectAsync = count =>
        {
            confirmedCount = count;
            return Task.FromResult(true);
        };

        await viewModel.DeleteAllForProjectCommand.ExecuteAsync();

        Assert.Multiple(() =>
        {
            Assert.That(confirmedCount, Is.EqualTo(1));
            Assert.That(store.TryGet(entry.Source, entry.Preset), Is.Null);
        });
    }

    [Test]
    public async Task DeleteAllForProject_DeletesProxyRegisteredDuringConfirmation()
    {
        string root = CreateRoot();
        string sourcePath = CreateSourceFile(root, "clip.mov", 2048);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        ProxyFingerprint fingerprint = ProxyFingerprint.FromFile(sourcePath);
        ProxyEntry quarter = ReadyEntry(fingerprint, bytes: 1536);
        RegisterProxyEntry(store, quarter);

        using var viewModel = CreateViewModel(CreateContext(root, store, sourcePath));

        ProxyEntry half = ReadyEntry(fingerprint, ProxyPreset.Half, 3072);
        viewModel.ConfirmDeleteAllForProjectAsync = _ =>
        {
            // A project job finishes while the confirmation dialog is open and registers a new proxy.
            RegisterProxyEntry(store, half);
            return Task.FromResult(true);
        };

        await viewModel.DeleteAllForProjectCommand.ExecuteAsync();

        Assert.Multiple(() =>
        {
            Assert.That(store.TryGet(quarter.Source, quarter.Preset), Is.Null);
            Assert.That(
                store.TryGet(half.Source, half.Preset),
                Is.Null,
                "a proxy registered during confirmation must be re-snapshotted and deleted"
            );
        });
    }

    [Test]
    public async Task DeleteAllForProject_CancelsJobsForCurrentProjectFingerprints()
    {
        string root = CreateRoot();
        string sourcePath = CreateSourceFile(root, "clip.mov", 2048);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        ProxyFingerprint current = ProxyFingerprint.FromFile(sourcePath);
        ProxyFingerprint stale = current with
        {
            FileSizeBytes = current.FileSizeBytes + 4096,
            MtimeUtc = current.MtimeUtc.AddMinutes(-5),
        };
        ProxyEntry entry = ReadyEntry(stale, bytes: 1536);
        RegisterProxyEntry(store, entry);
        var currentJob = new ProxyJob(current, ProxyPreset.Quarter);
        var queue = new TestProxyJobQueue(currentJob);

        using var viewModel = CreateViewModel(CreateContext(root, store, queue, sourcePath));
        viewModel.ConfirmDeleteAllForProjectAsync = _ => Task.FromResult(true);

        await viewModel.DeleteAllForProjectCommand.ExecuteAsync();

        Assert.Multiple(() =>
        {
            Assert.That(queue.CanceledJobIds, Does.Contain(currentJob.JobId));
            Assert.That(store.TryGet(entry.Source, entry.Preset), Is.Null);
        });
    }

    [Test]
    public async Task DeleteAllForProject_KeepsEntriesWhenConfirmationDeclined()
    {
        string root = CreateRoot();
        string sourcePath = CreateSourceFile(root, "clip.mov", 2048);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        ProxyFingerprint fingerprint = ProxyFingerprint.FromFile(sourcePath);
        ProxyEntry entry = ReadyEntry(fingerprint, bytes: 1536);
        RegisterProxyEntry(store, entry);

        using var viewModel = CreateViewModel(CreateContext(root, store, sourcePath));
        bool confirmationRequested = false;
        viewModel.ConfirmDeleteAllForProjectAsync = _ =>
        {
            confirmationRequested = true;
            return Task.FromResult(false);
        };

        await viewModel.DeleteAllForProjectCommand.ExecuteAsync();

        Assert.Multiple(() =>
        {
            Assert.That(confirmationRequested, Is.True);
            Assert.That(store.TryGet(entry.Source, entry.Preset), Is.EqualTo(entry));
        });
    }

    [Test]
    public async Task PresetChange_CancelsInFlightJobForPreviousPreset()
    {
        string root = CreateRoot();
        string sourcePath = CreateSourceFile(root, "clip.mov", 2048);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        ProxyFingerprint fingerprint = ProxyFingerprint.FromFile(sourcePath);
        var queue = new TestProxyJobQueue();

        using var viewModel = CreateViewModel(CreateContext(root, store, queue, sourcePath));
        ProxyClipViewModel clip = viewModel.Clips.Single();

        clip.Preset.Value = ProxyPreset.Quarter;
        ProxyJob job = await queue.EnqueueAsync(fingerprint, ProxyPreset.Quarter);
        Assert.That(clip.HasJob.Value, Is.True);

        clip.Preset.Value = ProxyPreset.Half;

        Assert.That(queue.CanceledJobIds, Does.Contain(job.JobId));
    }

    // After an in-place replace, the store holds a stale small-dimension entry for the old
    // fingerprint. It must not drive bulk eligibility for the current (heavy) source — the
    // file-size fallback should make the replaced 4K-but-small-metadata clip eligible.
    // A benign mtime-only change (touch/re-copy, same path + size) must keep using the stored
    // dimensions for bulk eligibility rather than falling back to the coarse file-size floor.
    [Test]
    public async Task GenerateAll_MtimeOnlyChange_StillUsesStoredDimensions()
    {
        string root = CreateRoot();
        string path = CreateSourceFile(root, "touched.mov", 4096);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        ProxyFingerprint current = ProxyFingerprint.FromFile(path);
        // Same path + size, older mtime: an mtime-only difference from the current fingerprint.
        ProxyFingerprint touched = current with { MtimeUtc = current.MtimeUtc.AddMinutes(-5) };
        DateTime now = DateTime.UtcNow;
        RegisterProxyEntry(
            store,
            new ProxyEntry(
                touched,
                ProxyPreset.Quarter,
                ProxyState.Ready,
                "hash/touched.mp4",
                1024,
                new PixelSize(3840, 2160),
                new PixelSize(960, 540),
                now,
                now,
                null
            )
        );
        var queue = new TestProxyJobQueue();

        using var viewModel = CreateViewModel(CreateContext(root, store, queue, path));

        await viewModel.GenerateAllCommand.ExecuteAsync();

        // 3840x2160 clears the pixel floor even though the 4 KB file is far below the size floor.
        Assert.That(queue.Pending().Select(static job => job.Source), Does.Contain(current));
    }

    [Test]
    public async Task GenerateAll_StaleSamePathDimensions_DoNotSuppressHeavyClip()
    {
        string root = CreateRoot();
        string path = Path.Combine(root, "replaced.mov");
        using (FileStream fs = File.Create(path))
            fs.SetLength(33L * 1024 * 1024); // >= MinBulkSourceFileBytes, sparse (no real 33 MB write)
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        ProxyFingerprint current = ProxyFingerprint.FromFile(path);
        ProxyFingerprint outdated = current with { FileSizeBytes = 1000, MtimeUtc = current.MtimeUtc.AddMinutes(-5) };
        DateTime now = DateTime.UtcNow;
        RegisterProxyEntry(
            store,
            new ProxyEntry(
                outdated,
                ProxyPreset.Quarter,
                ProxyState.Ready,
                "hash/old.mp4",
                1024,
                new PixelSize(640, 480),
                new PixelSize(160, 120),
                now,
                now,
                null
            )
        );
        var queue = new TestProxyJobQueue();

        using var viewModel = CreateViewModel(CreateContext(root, store, queue, path));
        viewModel.ProbeSourceFrameSizeAsync = _ => Task.FromResult<PixelSize?>(null);

        await viewModel.GenerateAllCommand.ExecuteAsync();

        Assert.That(queue.Pending().Select(static job => job.Source), Does.Contain(current));
    }

    [Test]
    public async Task GenerateAll_SkipsSubFloorClipsButSingleGenerateStillEnqueues()
    {
        string root = CreateRoot();
        string heavyPath = CreateSourceFile(root, "heavy.mov", 4096);
        string lightPath = CreateSourceFile(root, "light.mov", 4096);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        ProxyFingerprint heavyFingerprint = ProxyFingerprint.FromFile(heavyPath);
        ProxyFingerprint lightFingerprint = ProxyFingerprint.FromFile(lightPath);
        DateTime now = DateTime.UtcNow;
        RegisterProxyEntry(
            store,
            new ProxyEntry(
                heavyFingerprint,
                ProxyPreset.Quarter,
                ProxyState.Ready,
                "hash/heavy.mp4",
                1024,
                new PixelSize(3840, 2160),
                new PixelSize(960, 540),
                now,
                now,
                null
            )
        );
        RegisterProxyEntry(
            store,
            new ProxyEntry(
                lightFingerprint,
                ProxyPreset.Quarter,
                ProxyState.Ready,
                "hash/light.mp4",
                1024,
                new PixelSize(640, 480),
                new PixelSize(160, 120),
                now,
                now,
                null
            )
        );
        var queue = new TestProxyJobQueue();

        using var viewModel = CreateViewModel(CreateContext(root, store, queue, heavyPath, lightPath));

        await viewModel.GenerateAllCommand.ExecuteAsync();

        Assert.That(queue.Pending().Select(static job => job.Source), Is.EquivalentTo(new[] { heavyFingerprint }));

        ProxyClipViewModel lightClip = viewModel.Clips.Single(static c => c.FileName == "light.mov");
        await viewModel.GenerateAsync(lightClip);

        Assert.That(
            queue.Pending().Select(static job => job.Source),
            Is.EquivalentTo(new[] { heavyFingerprint, lightFingerprint })
        );
    }

    [Test]
    public async Task GenerateAsync_UserInitiatedJumpsAheadOfEarlierBulkEnqueue()
    {
        string root = CreateRoot();
        string heavyPath = CreateSourceFile(root, "heavy.mov", 4096);
        string foregroundPath = CreateSourceFile(root, "foreground.mov", 4096);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        ProxyFingerprint heavyFingerprint = ProxyFingerprint.FromFile(heavyPath);
        DateTime now = DateTime.UtcNow;
        RegisterProxyEntry(
            store,
            new ProxyEntry(
                heavyFingerprint,
                ProxyPreset.Quarter,
                ProxyState.Ready,
                "hash/heavy.mp4",
                1024,
                new PixelSize(3840, 2160),
                new PixelSize(960, 540),
                now,
                now,
                null
            )
        );
        ProxyFingerprint foregroundFingerprint = ProxyFingerprint.FromFile(foregroundPath);
        var queue = new TestProxyJobQueue();

        using var viewModel = CreateViewModel(CreateContext(root, store, queue, heavyPath, foregroundPath));
        viewModel.ProbeSourceFrameSizeAsync = _ => Task.FromResult<PixelSize?>(null);

        await viewModel.GenerateAllCommand.ExecuteAsync();
        ProxyClipViewModel foregroundClip = viewModel.Clips.Single(static c => c.FileName == "foreground.mov");
        await viewModel.GenerateAsync(foregroundClip);

        ProxyJob bulkJob = queue.Pending().Single(job => job.Source.AbsolutePath == heavyFingerprint.AbsolutePath);
        ProxyJob foregroundJob = queue
            .Pending()
            .Single(job => job.Source.AbsolutePath == foregroundFingerprint.AbsolutePath);
        Assert.That(
            foregroundJob.Priority,
            Is.GreaterThan(bulkJob.Priority),
            "the user-initiated clip must enqueue ahead of the earlier bulk sweep"
        );
    }

    [Test]
    public async Task GenerateAll_AllLightProject_ReportsNoEligibleClipsAndEnqueuesNothing()
    {
        string root = CreateRoot();
        string firstPath = CreateSourceFile(root, "light-a.mov", 4096);
        string secondPath = CreateSourceFile(root, "light-b.mov", 4096);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        var queue = new TestProxyJobQueue();

        var notifications = new List<Notification>();
        using var viewModel = CreateViewModel(
            CreateContext(root, store, queue, firstPath, secondPath),
            notify: notifications.Add
        );
        viewModel.ProbeSourceFrameSizeAsync = _ => Task.FromResult<PixelSize?>(null);

        await viewModel.GenerateAllCommand.ExecuteAsync();

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.Clips, Has.Count.EqualTo(2));
            Assert.That(queue.Pending(), Is.Empty);
            Assert.That(notifications.Single().Message, Is.EqualTo(Strings.ProxyBulkNoEligibleClips));
            Assert.That(notifications.Single().Type, Is.EqualTo(NotificationType.Information));
        });
    }

    // A never-proxied clip has no store entry to record its dimensions, so the size floor alone would
    // classify a short 4K clip (well under 32 MB) as light and skip it.
    [Test]
    public async Task GenerateAll_ProbesHeavySourceWhenNoProxyEntryExists()
    {
        string root = CreateRoot();
        string path = CreateSourceFile(root, "short-4k.mov", 4096);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        var queue = new TestProxyJobQueue();
        var notifications = new List<Notification>();
        using var viewModel = CreateViewModel(CreateContext(root, store, queue, path), notify: notifications.Add);
        ProxyFingerprint fingerprint = ProxyFingerprint.FromFile(path);
        string? probedPath = null;
        viewModel.ProbeSourceFrameSizeAsync = sourcePath =>
        {
            probedPath = sourcePath;
            return Task.FromResult<PixelSize?>(new PixelSize(3840, 2160));
        };

        await viewModel.GenerateAllCommand.ExecuteAsync();

        Assert.Multiple(() =>
        {
            Assert.That(probedPath, Is.EqualTo(fingerprint.SourcePath));
            Assert.That(queue.Pending().Select(static job => job.Source), Does.Contain(fingerprint));
            Assert.That(notifications, Is.Empty);
        });
    }

    [Test]
    public async Task GenerateAll_ProbedSubHdSource_RemainsIneligible()
    {
        string root = CreateRoot();
        string path = CreateSourceFile(root, "short-720p.mov", 4096);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        var queue = new TestProxyJobQueue();
        var notifications = new List<Notification>();
        using var viewModel = CreateViewModel(CreateContext(root, store, queue, path), notify: notifications.Add);
        viewModel.ProbeSourceFrameSizeAsync = _ => Task.FromResult<PixelSize?>(new PixelSize(1280, 720));

        await viewModel.GenerateAllCommand.ExecuteAsync();

        Assert.Multiple(() =>
        {
            Assert.That(queue.Pending(), Is.Empty);
            Assert.That(notifications.Single().Message, Is.EqualTo(Strings.ProxyBulkNoEligibleClips));
        });
    }

    // Resolution wins over the size floor: a long 720p source is cheap to decode even when its file
    // is well above 32 MB, so the probe must run before the fallback.
    [Test]
    public async Task GenerateAll_ProbedSubHdLargeFile_RemainsIneligible()
    {
        string root = CreateRoot();
        string path = Path.Combine(root, "long-720p.mov");
        using (FileStream fs = File.Create(path))
            fs.SetLength(33L * 1024 * 1024); // >= MinBulkSourceFileBytes, sparse (no real 33 MB write)
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        var queue = new TestProxyJobQueue();
        var notifications = new List<Notification>();
        using var viewModel = CreateViewModel(CreateContext(root, store, queue, path), notify: notifications.Add);
        viewModel.ProbeSourceFrameSizeAsync = _ => Task.FromResult<PixelSize?>(new PixelSize(1280, 720));

        await viewModel.GenerateAllCommand.ExecuteAsync();

        Assert.Multiple(() =>
        {
            Assert.That(queue.Pending(), Is.Empty);
            Assert.That(notifications.Single().Message, Is.EqualTo(Strings.ProxyBulkNoEligibleClips));
        });
    }

    // Probing is asynchronous, so a scene/store edit can rebuild Clips while it runs. The action must
    // queue the rows that exist afterward, with their current presets, not the pre-await snapshot.
    [Test]
    public async Task GenerateAll_ReconcilesCurrentRowsAfterProbing()
    {
        string root = CreateRoot();
        string keptPath = CreateSourceFile(root, "kept.mov", 4096);
        string removedPath = CreateSourceFile(root, "removed.mov", 4096);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        var queue = new TestProxyJobQueue();
        Scene scene = CreateScene(root, "test.scene");
        AddSourceVideo(scene, root, keptPath);
        Element removed = AddSourceVideo(scene, root, removedPath);

        using var viewModel = CreateViewModel(CreateContext(scene, store, queue), synchronousRefresh: true);
        var probeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probeResult = new TaskCompletionSource<PixelSize?>(TaskCreationOptions.RunContinuationsAsynchronously);
        viewModel.ProbeSourceFrameSizeAsync = _ =>
        {
            probeStarted.TrySetResult();
            return probeResult.Task;
        };

        Task generation = viewModel.GenerateAllCommand.ExecuteAsync();
        await probeStarted.Task;

        // Both probes are pending: one source disappears, and the surviving row switches preset.
        scene.Children.Remove(removed);
        ProxyClipViewModel kept = viewModel.Clips.Single();
        kept.Preset.Value = ProxyPreset.Half;

        probeResult.SetResult(new PixelSize(3840, 2160));
        await generation;

        Assert.That(
            queue.Pending().Select(static job => (job.Source, job.Preset)),
            Is.EquivalentTo(new[] { (ProxyFingerprint.FromFile(keptPath), ProxyPreset.Half) })
        );
    }

    // Unit tests run without a pumping Avalonia dispatcher. Even when Dispatcher.UIThread was pinned
    // to a different thread earlier in the test host (so CheckAccess() returns false here), the test
    // inline UI runner must still populate and update Clips.
    [Test]
    public void Refresh_PopulatesClipsWhenDispatcherUiThreadBelongsToAnotherThread()
    {
        string root = CreateRoot();
        string sourcePath = CreateSourceFile(root, "clip.mov", 1024);
        var store = new ProxyStore(Path.Combine(root, "proxies"));
        ProxyFingerprint fingerprint = ProxyFingerprint.FromFile(sourcePath);
        RegisterProxyEntry(store, ReadyEntry(fingerprint));

        // Ensure Dispatcher.UIThread is initialized before spawning a fresh thread, which is
        // guaranteed not to be Dispatcher.UIThread's loop thread.
        _ = Avalonia.Threading.Dispatcher.UIThread;

        Exception? threadFailure = null;
        var worker = new Thread(() =>
        {
            try
            {
                Assert.That(Avalonia.Threading.Dispatcher.UIThread.CheckAccess(), Is.False);
                using ProxiesTabViewModel viewModel = CreateViewModel(
                    CreateContext(root, store, sourcePath),
                    synchronousRefresh: true
                );
                Assert.That(viewModel.Clips.Single().Source, Is.EqualTo(fingerprint));

                store.Delete(fingerprint, ProxyPreset.Quarter);
                _testConfiguration.ProxyStoreConfig.DefaultPreset.Value = (int)ProxyPreset.Half;
                Assert.That(viewModel.Clips.Single().Preset.Value, Is.EqualTo(ProxyPreset.Half));
            }
            catch (Exception ex)
            {
                threadFailure = ex;
            }
        });
        worker.Start();
        worker.Join();

        if (threadFailure != null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(threadFailure).Throw();
    }

    private static ProxiesTabViewModel CreateViewModel(
        TestEditorContext context,
        bool synchronousRefresh = false,
        Action<Notification>? notify = null
    )
    {
        var viewModel = new ProxiesTabViewModel(context, runOnUI: static action => action())
        {
            RefreshScheduler = synchronousRefresh ? static action => action() : static _ => { },
        };
        if (notify != null)
            viewModel.Notify = notify;
        return viewModel;
    }

    private TestEditorContext CreateContext(string root, IProxyStore store, params string[] sourcePaths) =>
        CreateContext(root, store, queue: null, sourcePaths);

    private TestEditorContext CreateContext(
        string root,
        IProxyStore store,
        IProxyJobQueue? queue,
        params string[] sourcePaths
    )
    {
        Scene scene = CreateScene(root, "test.scene");
        foreach (string sourcePath in sourcePaths)
        {
            AddSourceVideo(scene, root, sourcePath);
        }

        return CreateContext(scene, store, queue);
    }

    private TestEditorContext CreateGraphContext(string root, ProxyStore store, string sourcePath)
    {
        Scene scene = CreateScene(root, "test.scene");
        var node = new VideoSourceNode();
        node.Source.Property!.SetValue(CreateVideoSource(sourcePath));
        var drawable = new NodeGraphDrawable();
        drawable.Model.Value!.Nodes.Add(node);
        AddObject(scene, root, drawable);
        return CreateContext(scene, store);
    }

    private TestEditorContext CreateContext(Scene scene, IProxyStore store, IProxyJobQueue? queue = null)
    {
        var context = new TestEditorContext(scene, _testConfiguration);
        context.AddService(scene);
        context.AddService<IProxyStore>(store);
        if (queue != null)
        {
            context.AddService(queue);
        }

        return context;
    }

    private static Scene CreateScene(string root, string fileName)
    {
        return new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(root, fileName)) };
    }

    private static Element AddSourceVideo(Scene scene, string root, string sourcePath)
    {
        var drawable = new SourceVideo();
        drawable.Source.Value = CreateVideoSource(sourcePath);
        return AddObject(scene, root, drawable);
    }

    private static Element AddObject(Scene scene, string root, EngineObject obj)
    {
        var element = new Element
        {
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(1) },
            Uri = new Uri(Path.Combine(root, $"{Guid.NewGuid():N}.layer")),
        };
        element.AddObject(obj);
        scene.Children.Add(element);
        return element;
    }

    private static VideoSource CreateVideoSource(string sourcePath)
    {
        var source = new VideoSource();
        source.ReadFrom(new Uri(sourcePath));
        return source;
    }

    // A ready proxy of a 1920x1080 source at the preset's size.
    private static ProxyEntry ReadyEntry(
        ProxyFingerprint source,
        ProxyPreset preset = ProxyPreset.Quarter,
        long bytes = 512
    )
    {
        (string file, PixelSize size) = preset switch
        {
            ProxyPreset.Half => ("hash/half.mp4", new PixelSize(960, 540)),
            ProxyPreset.Quarter => ("hash/quarter.mp4", new PixelSize(480, 270)),
            _ => throw new ArgumentOutOfRangeException(nameof(preset)),
        };
        DateTime now = DateTime.UtcNow;
        return new ProxyEntry(
            source,
            preset,
            ProxyState.Ready,
            file,
            bytes,
            new PixelSize(1920, 1080),
            size,
            now,
            now,
            null
        );
    }

    private string CreateRoot()
    {
        string root = Path.Combine(TestContext.CurrentContext.WorkDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        _roots.Add(root);
        return root;
    }

    private static string CreateSourceFile(string root, string fileName, int bytes)
    {
        string path = Path.Combine(root, fileName);
        File.WriteAllBytes(path, Enumerable.Repeat((byte)7, bytes).ToArray());
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        return path;
    }

    // Simulates a Windows sharing violation: the entry stays registered because its file could not
    // be deleted, which is exactly the shape the ViewModel must report to the user.
    private sealed class UndeletableStore(IProxyStore inner) : DelegatingProxyStore(inner)
    {
        public override bool Delete(
            ProxyFingerprint source,
            ProxyPreset preset,
            VideoDeinterlaceOptions deinterlace = default
        ) => false;
    }

    private static void RegisterProxyEntry(ProxyStore store, ProxyEntry entry)
    {
        string proxyPath = Path.Combine(
            store.StoreRootPath,
            entry.ProxyFileRelative.Replace('/', Path.DirectorySeparatorChar)
        );
        Directory.CreateDirectory(Path.GetDirectoryName(proxyPath)!);
        File.WriteAllBytes(proxyPath, Enumerable.Repeat((byte)1, checked((int)entry.ProxyFileSizeBytes)).ToArray());
        store.Register(entry);
    }

    private sealed class TestProxyJobQueue(params ProxyJob[] pendingJobs) : IProxyJobQueue
    {
        private readonly List<ProxyJob> _pendingJobs = [.. pendingJobs];

        public int MaxConcurrency => 1;

        public List<Guid> CanceledJobIds { get; } = [];

        public event EventHandler<ProxyJobChangedEventArgs>? JobChanged;

        public ValueTask<ProxyJob> EnqueueAsync(
            ProxyFingerprint source,
            ProxyPreset preset,
            int priority = 0,
            CancellationToken cancellationToken = default,
            VideoDeinterlaceOptions deinterlace = default
        )
        {
            var job = new ProxyJob(source, preset, priority: priority, deinterlace: deinterlace);
            _pendingJobs.Add(job);
            JobChanged?.Invoke(this, new ProxyJobChangedEventArgs { Job = job, Kind = ProxyJobChangeKind.Enqueued });
            return ValueTask.FromResult(job);
        }

        public IReadOnlyList<ProxyJob> Pending() => _pendingJobs;

        public void Cancel(Guid jobId)
        {
            CanceledJobIds.Add(jobId);
        }

        public void CancelAll()
        {
            CanceledJobIds.AddRange(_pendingJobs.Select(static job => job.JobId));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TestProxyStoreCapInfo(long maxTotalBytes) : IProxyStoreCapInfo
    {
        public long MaxTotalBytes { get; } = maxTotalBytes;
    }
}
