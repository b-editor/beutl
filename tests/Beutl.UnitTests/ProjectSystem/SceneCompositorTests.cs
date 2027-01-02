using Beutl.Audio;
using Beutl.Audio.Composing;
using Beutl.Audio.Graph;
using Beutl.Composition;
using Beutl.Configuration;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Proxy;
using Beutl.ProjectSystem;
using Beutl.UnitTests.Engine.Audio;
using Beutl.UnitTests.TestInfrastructure;
using SkiaSharp;

namespace Beutl.UnitTests.ProjectSystem;

[TestFixture]
public class SceneCompositorTests
{
    private GlobalConfiguration _testConfiguration = new();

    private SceneRenderServices RenderServices
        => new(TestFonts.Manager, EditorConfig: _testConfiguration.EditorConfig, ProxyConfig: _testConfiguration.ProxyStoreConfig);

    [TestCase(2)]
    [TestCase(200)]
    [TestCase(20000)]
    public void TwentyThousandElements_QueryOnlyTheCurrentFrameAndReuseAudioEligibility(int layers)
    {
        var scene = new Scene();
        var sounds = new EligibilityCountingObject[20000];
        for (int i = 0; i < sounds.Length; i++)
        {
            var element = new Element
            {
                Start = { Value = MediaTime.FromSeconds(i / layers * 2) },
                Length = { Value = MediaTime.FromSeconds(1) },
                ZIndex = { Value = i % layers },
            };
            element.Objects.Add(new TestGraphicsObject());
            element.Objects.Add(sounds[i] = new EligibilityCountingObject());
            scene.Children.Add(element);
        }
        using var compositor = new SceneCompositor(scene, RenderServices);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        compositor.EvaluateGraphics(MediaTime.Zero);
        CompositionFrame initial = compositor.EvaluateAudio(TimeRange.FromSeconds(0, 0.01));
        double cold = watch.Elapsed.TotalMilliseconds;
        int initialCalls = sounds[^1].TargetQueries;
        var graphicsTimes = new List<double>();
        var audioTimes = new List<double>();
        for (int i = 0; i < 12; i++)
        {
            MediaTime time = MediaTime.FromSeconds((i * 137 % (20000 / layers)) * 2 + 0.5);
            watch.Restart();
            CompositionFrame graphics = compositor.EvaluateGraphics(time);
            graphicsTimes.Add(watch.Elapsed.TotalMilliseconds);
            watch.Restart();
            CompositionFrame audio = compositor.EvaluateAudio(new TimeRange(time, MediaTime.FromSeconds(0.01)));
            audioTimes.Add(watch.Elapsed.TotalMilliseconds);
            Assert.That(graphics.Objects, Has.Length.EqualTo(layers));
            Assert.That(audio.Objects, Has.Length.EqualTo(layers));
            Assert.That(audio.Eligibility!.Value.Count, Is.EqualTo(20000));
        }
        if (layers < 20000)
            Assert.That(sounds[^1].TargetQueries, Is.EqualTo(initialCalls), "Inactive objects must not be visited every audio block.");
        Assert.That(initial.Eligibility!.Value.Count, Is.EqualTo(20000));
        TestContext.Out.WriteLine($"{layers} layers: first graphics+audio {cold:F1} ms; "
            + $"graphics median {graphicsTimes.Order().ElementAt(6):F2} ms, audio median {audioTimes.Order().ElementAt(6):F2} ms");
    }

    [Test]
    public void CachedAudioEligibilityTracksEditsLayerFlagsAndDetachmentWithoutMutatingPriorFrames()
    {
        var scene = new Scene();
        var layer = CreateLayer(0);
        scene.Layers.Add(layer);
        var sound = new TestAudioObject();
        var element = new Element { Length = { Value = MediaTime.FromSeconds(1) } };
        element.Objects.Add(sound);
        scene.Children.Add(element);
        using var compositor = new SceneCompositor(scene, RenderServices);
        var range = TimeRange.FromSeconds(5, 1);
        CompositionEligibility first = compositor.EvaluateAudio(range).Eligibility!.Value;
        bool Eligible() => compositor.EvaluateAudio(range).Eligibility!.Value.Contains(sound);
        Assert.That(first.Contains(sound), Is.True);
        sound.IsEnabled.Value = false;
        Assert.That(Eligible(), Is.False);
        sound.IsEnabled.Value = true;
        Assert.That(Eligible(), Is.True);
        layer.IsAudioMuted.Value = true;
        Assert.That(Eligible(), Is.False);
        layer.IsAudioMuted.Value = false;
        Assert.That(Eligible(), Is.True);
        var solo = CreateLayer(2, solo: true);
        scene.Layers.Add(solo);
        Assert.That(Eligible(), Is.False);
        element.ZIndex.Value = 2;
        Assert.That(Eligible(), Is.True);
        element.IsEnabled.Value = false;
        Assert.That(Eligible(), Is.False);
        element.IsEnabled.Value = true;
        Assert.That(Eligible(), Is.True);
        element.Objects.Remove(sound);
        Assert.That(Eligible(), Is.False);
        element.Objects.Add(sound);
        Assert.That(Eligible(), Is.True);
        scene.Children.Clear();
        Assert.That(Eligible(), Is.False);
        Assert.That(first.Contains(sound), Is.True, "Previously returned frames are immutable snapshots.");
    }

    [Beutl.Engine.SuppressResourceClassGeneration]
    private sealed class EligibilityCountingObject : EngineObject
    {
        public int TargetQueries { get; private set; }
        public override CompositionTarget GetCompositionTarget()
        {
            TargetQueries++;
            return CompositionTarget.Audio;
        }
    }

    private string _basePath = null!;

    [SetUp]
    public void SetUp()
    {
        _testConfiguration = new();
        _basePath = Path.Combine(Path.GetTempPath(), $"beutl_scene_compositor_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_basePath);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_basePath)) Directory.Delete(_basePath, recursive: true);
    }

    private static Scene CreateScene(string basePath)
    {
        var scene = new Scene(100, 100, string.Empty)
        {
            Uri = new Uri(Path.Combine(basePath, "test.scene"))
        };
        return scene;
    }

    private static Element CreateElement(string basePath, bool isEnabled, EngineObject obj)
    {
        var element = new Element
        {
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(1) },
            IsEnabled = { Value = isEnabled },
            Uri = new Uri(Path.Combine(basePath, $"{Guid.NewGuid():N}.layer"))
        };
        element.AddObject(obj);
        return element;
    }

    private static TimelineLayer CreateLayer(int zIndex, bool solo = false, bool audioMuted = false, bool videoMuted = false)
    {
        return new TimelineLayer
        {
            ZIndex = { Value = zIndex },
            IsSolo = { Value = solo },
            IsAudioMuted = { Value = audioMuted },
            IsVideoMuted = { Value = videoMuted },
        };
    }

    [TestCase(true, false, ExpectedResult = false)]
    [TestCase(false, true, ExpectedResult = false)]
    [TestCase(true, true, ExpectedResult = true)]
    public bool ALayerSkipsAnObjectOfNeitherTargetOnlyWhenBothAreMuted(bool videoMuted, bool audioMuted)
    {
        Scene scene = CreateScene(_basePath);
        scene.Layers.Add(CreateLayer(0, videoMuted: videoMuted, audioMuted: audioMuted));

        return SceneLayerSnapshot.Build(scene).ShouldSkip(0, CompositionTarget.Unknown);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void DetachedGraphicsResource_KeepsItsPathAliveUntilTheNextEvaluation(bool reattach)
    {
        Scene scene = CreateScene(_basePath);
        var application = new BeutlApplication { Projects = { new Project() } };
        application.Projects[0].Items.Add(scene);
        var shape = new RectShape();
        Element element = CreateElement(_basePath, isEnabled: true, shape);
        scene.Children.Add(element);
        using var compositor = new SceneCompositor(scene, RenderServices);
        CompositionFrame frame = compositor.EvaluateGraphics(MediaTime.Zero);
        var resource = (RectShape.Resource)frame.Objects.Single();
        var geometry = resource.GetGeometry()!;
        SKPath path = geometry.GetCachedPath();

        // The UI can remove this object after the render thread obtains its native path.
        element.Objects.Clear();
        Assert.That(path.Handle, Is.Not.EqualTo(IntPtr.Zero),
            "Detaching must not release a path that the current frame is about to draw.");
        Assert.That(resource.IsDisposed, Is.False);
        using (var bitmap = new SKBitmap(100, 100))
        using (var canvas = new SKCanvas(bitmap))
        using (var paint = new SKPaint { Color = SKColors.Red })
        {
            canvas.Clear(SKColors.Transparent);
            canvas.DrawPath(path, paint);
            Assert.That(bitmap.GetPixel(50, 50), Is.EqualTo(SKColors.Red));
        }

        if (reattach)
            element.Objects.Add(shape);

        CompositionFrame next = compositor.EvaluateGraphics(MediaTime.Zero);
        Assert.That(resource.IsDisposed, Is.True);
        Assert.That(geometry.IsDisposed, Is.True);
        Assert.That(path.Handle, Is.EqualTo(IntPtr.Zero));
        if (reattach)
        {
            Assert.That(next.Objects.Single(), Is.Not.SameAs(resource));
            Assert.That(next.Objects.Single().IsDisposed, Is.False);
        }
        else
        {
            Assert.That(next.Objects, Is.Empty);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void DetachedAudioResource_IsReleasedByTheNextEvaluationOrDisposal(bool disposeCompositor)
    {
        Scene scene = CreateScene(_basePath);
        var application = new BeutlApplication { Projects = { new Project() } };
        application.Projects[0].Items.Add(scene);
        Element element = CreateElement(_basePath, isEnabled: true, new TestAudioObject());
        scene.Children.Add(element);
        using var compositor = new SceneCompositor(scene, RenderServices);
        var range = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1));
        EngineObject.Resource resource = compositor.EvaluateAudio(range).Objects.Single();

        scene.Children.Remove(element);
        Assert.That(resource.IsDisposed, Is.False);

        if (disposeCompositor)
            compositor.Dispose();
        else
            Assert.That(compositor.EvaluateAudio(range).Objects, Is.Empty);

        Assert.That(resource.IsDisposed, Is.True);
    }

    [Test]
    public async Task DetachingDuringDisposal_ReleasesEveryCapturedResource()
    {
        for (int iteration = 0; iteration < 128; iteration++)
        {
            Scene scene = CreateScene(_basePath);
            var application = new BeutlApplication { Projects = { new Project() } };
            application.Projects[0].Items.Add(scene);
            Element element = CreateElement(_basePath, isEnabled: true, new TestGraphicsObject());
            for (int index = 0; index < 127; index++)
                element.Objects.Add(new TestGraphicsObject());
            scene.Children.Add(element);
            using var compositor = new SceneCompositor(scene, RenderServices);
            CompositionFrame frame = compositor.EvaluateGraphics(MediaTime.Zero);
            using var start = new Barrier(2);
            Task detach = Task.Run(() =>
            {
                if (!start.SignalAndWait(TestLimits.Hang))
                    throw new TimeoutException("Disposal did not start.");
                element.Objects.Clear();
            });

            Assert.That(start.SignalAndWait(TestLimits.Hang), Is.True);
            compositor.Dispose();
            await detach.WaitAsync(TestLimits.Hang);

            Assert.That(frame.Objects.All(resource => resource.IsDisposed), Is.True,
                $"Detachment left an undisposed resource at iteration {iteration}.");
        }
    }

    [Test]
    public void DisposalCallbacks_CanDetachObjectsOnAnotherThread()
    {
        Scene scene = CreateScene(_basePath);
        var application = new BeutlApplication { Projects = { new Project() } };
        application.Projects[0].Items.Add(scene);
        Element element = CreateElement(_basePath, isEnabled: true, new TestGraphicsObject());
        element.Objects.Add(new DisposalCallbackObject(() =>
            Task.Run(() => element.Objects.Clear()).WaitAsync(TestLimits.Hang).GetAwaiter().GetResult()));
        scene.Children.Add(element);
        using var compositor = new SceneCompositor(scene, RenderServices);
        CompositionFrame frame = compositor.EvaluateGraphics(MediaTime.Zero);

        compositor.Dispose();

        Assert.That(frame.Objects.All(resource => resource.IsDisposed), Is.True);
        Assert.That(element.Objects, Is.Empty);
    }

    [Test]
    public async Task ConcurrentEvaluateGraphicsAndDispose_KeepsInUseResourceAliveUntilEvaluationCompletes()
    {
        Scene scene = CreateScene(_basePath);
        var application = new BeutlApplication { Projects = { new Project() } };
        application.Projects[0].Items.Add(scene);
        using var reconcileEntered = new ManualResetEventSlim();
        using var allowReconcileContinue = new ManualResetEventSlim();
        var blocking = new BlockingReconcileObject(CompositionTarget.Graphics, reconcileEntered, allowReconcileContinue);
        var second = new TestGraphicsObject();
        Element element = CreateElement(_basePath, isEnabled: true, blocking);
        scene.Children.Add(element);
        using var compositor = new SceneCompositor(scene, RenderServices);

        CompositionFrame initial = compositor.EvaluateGraphics(MediaTime.Zero);
        EngineObject.Resource cached = initial.Objects.Single();
        element.Objects.Add(second);
        blocking.BlockNextReconcile = true;

        Task<CompositionFrame> evalTask = Task.Run(() => compositor.EvaluateGraphics(MediaTime.Zero));
        Assert.That(reconcileEntered.Wait(TestLimits.Hang), Is.True);

        Task disposeTask = Task.Run(compositor.Dispose);
        Assert.That(await TestLimits.UntilAsync(() => compositor.IsDisposing), Is.True);

        try
        {
            Assert.Multiple(() =>
            {
                Assert.That(cached.IsDisposed, Is.False,
                    "Dispose must wait for an active evaluation instead of disposing an in-use resource mid-Reconcile.");
                Assert.That(disposeTask.IsCompleted, Is.False);
                Assert.That(() => compositor.EvaluateGraphics(MediaTime.Zero), Throws.TypeOf<ObjectDisposedException>());
            });
        }
        finally
        {
            allowReconcileContinue.Set();
        }

        CompositionFrame completed = await evalTask.WaitAsync(TestLimits.Hang);
        await disposeTask.WaitAsync(TestLimits.Hang);

        Assert.Multiple(() =>
        {
            Assert.That(completed.Objects, Has.Length.EqualTo(2));
            Assert.That(completed.Objects[0], Is.SameAs(cached));
            Assert.That(completed.Objects.All(resource => resource.IsDisposed), Is.True,
                "All cached and mid-disposal resources must be disposed once evaluation finishes.");
            Assert.That(compositor.HasCachedResourceEntry(blocking), Is.False);
            Assert.That(compositor.HasCachedResourceEntry(second), Is.False);
        });
    }

    [Test]
    public async Task ConcurrentEvaluateAudioAndDispose_KeepsInUseResourceAliveUntilEvaluationCompletes()
    {
        Scene scene = CreateScene(_basePath);
        var application = new BeutlApplication { Projects = { new Project() } };
        application.Projects[0].Items.Add(scene);
        using var reconcileEntered = new ManualResetEventSlim();
        using var allowReconcileContinue = new ManualResetEventSlim();
        var blocking = new BlockingReconcileObject(CompositionTarget.Audio, reconcileEntered, allowReconcileContinue);
        var second = new TestAudioObject();
        Element element = CreateElement(_basePath, isEnabled: true, blocking);
        scene.Children.Add(element);
        using var compositor = new SceneCompositor(scene, RenderServices);
        var range = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1));

        CompositionFrame initial = compositor.EvaluateAudio(range);
        EngineObject.Resource cached = initial.Objects.Single();
        element.Objects.Add(second);
        blocking.BlockNextReconcile = true;

        Task<CompositionFrame> evalTask = Task.Run(() => compositor.EvaluateAudio(range));
        Assert.That(reconcileEntered.Wait(TestLimits.Hang), Is.True);

        Task disposeTask = Task.Run(compositor.Dispose);
        Assert.That(await TestLimits.UntilAsync(() => compositor.IsDisposing), Is.True);

        try
        {
            Assert.Multiple(() =>
            {
                Assert.That(cached.IsDisposed, Is.False);
                Assert.That(disposeTask.IsCompleted, Is.False);
                Assert.That(() => compositor.EvaluateAudio(range), Throws.TypeOf<ObjectDisposedException>());
            });
        }
        finally
        {
            allowReconcileContinue.Set();
        }

        CompositionFrame completed = await evalTask.WaitAsync(TestLimits.Hang);
        await disposeTask.WaitAsync(TestLimits.Hang);

        Assert.Multiple(() =>
        {
            Assert.That(completed.Objects, Has.Length.EqualTo(2));
            Assert.That(completed.Objects[0], Is.SameAs(cached));
            Assert.That(completed.Objects.All(resource => resource.IsDisposed), Is.True);
            Assert.That(compositor.HasCachedResourceEntry(blocking), Is.False);
            Assert.That(compositor.HasCachedResourceEntry(second), Is.False);
        });
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task ObjectDetachedDuringToResource_DoesNotRetainCachedEntry(bool removeElement, bool reattachDuringToResource)
    {
        Scene scene = CreateScene(_basePath);
        var application = new BeutlApplication { Projects = { new Project() } };
        application.Projects[0].Items.Add(scene);
        using var toResourceEntered = new ManualResetEventSlim();
        using var allowToResourceContinue = new ManualResetEventSlim();
        var obj = new BlockingToResourceObject(toResourceEntered, allowToResourceContinue);
        Element element = CreateElement(_basePath, isEnabled: true, obj);
        scene.Children.Add(element);
        using var compositor = new SceneCompositor(scene, RenderServices);

        Task<CompositionFrame> evalTask = Task.Run(() => compositor.EvaluateGraphics(MediaTime.Zero));
        Assert.That(toResourceEntered.Wait(TestLimits.Hang), Is.True);

        try
        {
            if (removeElement)
                scene.Children.Remove(element);
            else
                element.Objects.Remove(obj);

            if (reattachDuringToResource)
            {
                if (removeElement)
                    scene.Children.Add(element);
                else
                    element.Objects.Add(obj);
            }
        }
        finally
        {
            allowToResourceContinue.Set();
        }

        CompositionFrame frame = await evalTask.WaitAsync(TestLimits.Hang);
        EngineObject.Resource created = frame.Objects.Single();

        Assert.Multiple(() =>
        {
            Assert.That(created.IsDisposed, Is.False,
                "The resource remains alive for the frame that created it.");
            Assert.That(compositor.HasCachedResourceEntry(obj), Is.False,
                "An object that detached during ToResource must not retain a cached entry.");
        });

        CompositionFrame next = compositor.EvaluateGraphics(MediaTime.Zero);
        Assert.That(created.IsDisposed, Is.True,
            "The uncached resource created during a concurrent detach must be disposed on the next evaluation.");
        if (reattachDuringToResource)
        {
            EngineObject.Resource recreated = next.Objects.Single();
            Assert.That(recreated, Is.Not.SameAs(created));
            Assert.That(recreated.IsDisposed, Is.False);
            Assert.That(compositor.HasCachedResourceEntry(obj), Is.True);
        }
        else
        {
            Assert.That(next.Objects, Is.Empty);
            Assert.That(compositor.HasCachedResourceEntry(obj), Is.False);
        }

        GC.KeepAlive(obj);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task EvaluationSession_FlowInputDetachedDuringToResource_RemainsAliveUntilNextUpdateOrDispose(bool disposeSession)
    {
        Scene scene = CreateScene(_basePath);
        var application = new BeutlApplication { Projects = { new Project() } };
        application.Projects[0].Items.Add(scene);
        using var toResourceEntered = new ManualResetEventSlim();
        using var allowToResourceContinue = new ManualResetEventSlim();
        var flowInput = new BlockingToResourceObject(toResourceEntered, allowToResourceContinue);
        var flowConsumer = new CapturingFlowConsumerDrawable();
        Element element = CreateElement(_basePath, isEnabled: true, flowInput);
        element.Objects.Add(flowConsumer);
        scene.Children.Add(element);

        CompositionContext? capturedContext = null;
        var contextCapture = new EvaluationCaptureDrawable { OnEvaluate = context => capturedContext = context };
        scene.Children.Add(CreateElement(_basePath, isEnabled: true, contextCapture));

        using var compositor = new SceneCompositor(scene, RenderServices);
        allowToResourceContinue.Set();
        compositor.EvaluateGraphics(MediaTime.Zero);
        Assert.That(capturedContext, Is.Not.Null);

        allowToResourceContinue.Reset();
        toResourceEntered.Reset();
        flowInput.ResetBlock();

        using CompositionEvaluationSession session = capturedContext!.CreateEvaluationSession();
        session.Update(capturedContext, MediaTime.Zero);

        Drawable.Resource? sampledResource = null;
        bool changed = false;
        var flowNode = new FlowNode(flowConsumer, [], flowConsumer);
        Task reconcileTask = Task.Run(() => session.Reconcile(flowNode, ref sampledResource, ref changed));

        Assert.That(toResourceEntered.Wait(TestLimits.Hang), Is.True);
        try
        {
            element.Objects.Remove(flowInput);
        }
        finally
        {
            allowToResourceContinue.Set();
        }

        await reconcileTask.WaitAsync(TestLimits.Hang);
        session.CompleteEvaluation();

        try
        {
            Assert.That(sampledResource, Is.Not.Null);
            EngineObject.Resource? borrowedInput = ((CapturingFlowConsumerDrawable.ConsumerResource)sampledResource!).CapturedInput;
            Assert.That(borrowedInput, Is.Not.Null);
            Assert.That(borrowedInput!.IsDisposed, Is.False,
                "CompleteEvaluation must keep retained flow inputs alive for the current sample even if detached during ToResource.");

            if (disposeSession)
            {
                sampledResource.Dispose();
                sampledResource = null;
                session.Dispose();
            }
            else
            {
                session.Update(capturedContext, MediaTime.FromSeconds(0.1));
            }

            Assert.That(borrowedInput.IsDisposed, Is.True,
                "The detached flow input must still be released on the next session Update or session Dispose.");
        }
        finally
        {
            sampledResource?.Dispose();
        }
    }

    [Test]
    public void EvaluateGraphics_DisabledElement_IsExcluded()
    {
        Scene scene = CreateScene(_basePath);
        Element enabled = CreateElement(_basePath, isEnabled: true, new TestGraphicsObject());
        Element disabled = CreateElement(_basePath, isEnabled: false, new TestGraphicsObject());
        scene.Children.Add(enabled);
        scene.Children.Add(disabled);
        using var compositor = new SceneCompositor(scene, RenderServices);

        CompositionFrame frame = compositor.EvaluateGraphics(MediaTime.FromSeconds(0.5));

        Assert.That(frame.Objects.Length, Is.EqualTo(1));
        Assert.That(frame.Objects[0].GetOriginal(), Is.SameAs(enabled.Objects[0]));
    }

    [Test]
    public void EvaluateAudio_DisabledElement_IsExcluded()
    {
        Scene scene = CreateScene(_basePath);
        Element enabled = CreateElement(_basePath, isEnabled: true, new TestAudioObject());
        Element disabled = CreateElement(_basePath, isEnabled: false, new TestAudioObject());
        scene.Children.Add(enabled);
        scene.Children.Add(disabled);
        using var compositor = new SceneCompositor(scene, RenderServices);

        CompositionFrame frame = compositor.EvaluateAudio(
            new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)));
        CompositionEligibility eligibility = frame.Eligibility
            ?? throw new AssertionException("Audio evaluation must capture eligibility.");

        Assert.That(frame.Objects.Length, Is.EqualTo(1));
        Assert.That(frame.Objects[0].GetOriginal(), Is.SameAs(enabled.Objects[0]));
        Assert.That(eligibility.Contains(enabled.Objects[0]), Is.True);
        Assert.That(eligibility.Contains(disabled.Objects[0]), Is.False);
    }

    [Test]
    public void EvaluateAudio_OutOfRangeElement_RemainsEligible()
    {
        Scene scene = CreateScene(_basePath);
        Element element = CreateElement(_basePath, isEnabled: true, new TestAudioObject());
        scene.Children.Add(element);
        using var compositor = new SceneCompositor(scene, RenderServices);

        CompositionFrame frame = compositor.EvaluateAudio(
            new TimeRange(MediaTime.FromSeconds(2), MediaTime.FromSeconds(1)));
        CompositionEligibility eligibility = frame.Eligibility
            ?? throw new AssertionException("Audio evaluation must capture eligibility.");

        Assert.That(frame.Objects, Is.Empty);
        Assert.That(eligibility.Contains(element.Objects[0]), Is.True,
            "Eligibility ignores time intersection so Composer can identify a natural clip end.");
    }

    [Test]
    public void EvaluateAudio_FlowConsumedSound_IsNotEligible()
    {
        Scene scene = CreateScene(_basePath);
        var group = new SoundGroup();
        Element groupElement = CreateElement(_basePath, isEnabled: true, group);
        groupElement.ZIndex.Value = 0;
        groupElement.Length.Value = MediaTime.FromSeconds(1);
        ((PortalObject)groupElement.Objects[0]).Count.Value = 1;

        var child = new LimiterTailSound();
        Element childElement = CreateElement(_basePath, isEnabled: true, child);
        childElement.ZIndex.Value = 1;
        childElement.Length.Value = MediaTime.FromSeconds(1);

        scene.Children.Add(groupElement);
        scene.Children.Add(childElement);
        using var compositor = new SceneCompositor(scene, RenderServices);

        CompositionFrame frame = compositor.EvaluateAudio(
            new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)));
        CompositionEligibility eligibility = frame.Eligibility
            ?? throw new AssertionException("Audio evaluation must capture eligibility.");

        Assert.That(eligibility.Contains(group), Is.True);
        Assert.That(eligibility.Contains(child), Is.False,
            "A Sound consumed by SoundGroup flow must not remain eligible as a standalone tail entry.");
    }

    [Test]
    public void EvaluateAudio_FlowConsumedValueEqualSound_IsNotEligible()
    {
        Scene scene = CreateScene(_basePath);
        var group = new SoundGroup();
        var groupElement = new ValueEqualElement
        {
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(1) },
            ZIndex = { Value = 0 },
            Uri = new Uri(Path.Combine(_basePath, $"{Guid.NewGuid():N}.group.layer")),
        };
        groupElement.AddObject(group);
        ((PortalObject)groupElement.Objects[0]).Count.Value = 1;

        var child = new LimiterTailSound();
        var childElement = new ValueEqualElement
        {
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(1) },
            ZIndex = { Value = 1 },
            Uri = new Uri(Path.Combine(_basePath, $"{Guid.NewGuid():N}.child.layer")),
        };
        childElement.AddObject(child);

        scene.Children.Add(groupElement);
        scene.Children.Add(childElement);
        using var compositor = new SceneCompositor(scene, RenderServices);

        CompositionFrame frame = compositor.EvaluateAudio(
            new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)));
        CompositionEligibility eligibility = frame.Eligibility
            ?? throw new AssertionException("Audio evaluation must capture eligibility.");

        Assert.That(eligibility.Contains(child), Is.False,
            "Reference-equal flow removal must still consume a value-equal standalone sound.");
    }

    [Test]
    public void EvaluateAudio_StandaloneClearPortal_ExcludesClearedSoundFromEligibility()
    {
        Scene scene = CreateScene(_basePath);
        var sound = new LimiterTailSound();
        Element element = CreateElement(_basePath, isEnabled: true, sound);
        var portal = new PortalObject();
        portal.Clear.Value = true;
        portal.Count.Value = 0;
        element.Objects.Add(portal);
        scene.Children.Add(element);
        using var compositor = new SceneCompositor(scene, RenderServices);

        CompositionFrame frame = compositor.EvaluateAudio(
            new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)));
        CompositionEligibility eligibility = frame.Eligibility
            ?? throw new AssertionException("Audio evaluation must capture eligibility.");

        Assert.Multiple(() =>
        {
            Assert.That(frame.Objects.Select(resource => resource.GetOriginal()),
                Does.Not.Contain(sound),
                "A standalone clear portal removes the preceding sound from the evaluated flow.");
            Assert.That(eligibility.Contains(sound), Is.False,
                "Eligibility must mirror the portal's flow mutation so a cleared sound cannot flush a stale tail.");
        });
    }

    [Test]
    public void EvaluateAudio_InactiveFlowOperator_DoesNotConsumeEndedSound()
    {
        Scene scene = CreateScene(_basePath);
        var group = new SoundGroup();
        Element groupElement = CreateElement(_basePath, isEnabled: true, group);
        groupElement.Start.Value = MediaTime.FromSeconds(2);
        groupElement.ZIndex.Value = 0;
        groupElement.Length.Value = MediaTime.FromSeconds(1);
        ((PortalObject)groupElement.Objects[0]).Count.Value = 1;

        var child = new LimiterTailSound();
        Element childElement = CreateElement(_basePath, isEnabled: true, child);
        childElement.ZIndex.Value = 1;
        childElement.Length.Value = MediaTime.FromSeconds(1);

        scene.Children.Add(groupElement);
        scene.Children.Add(childElement);
        using var compositor = new SceneCompositor(scene, RenderServices);

        CompositionFrame frame = compositor.EvaluateAudio(
            new TimeRange(MediaTime.FromSeconds(1), MediaTime.FromSeconds(1)));
        CompositionEligibility eligibility = frame.Eligibility
            ?? throw new AssertionException("Audio evaluation must capture eligibility.");

        Assert.That(eligibility.Contains(child), Is.True,
            "An inactive flow operator must not consume an ended standalone Sound during eligibility evaluation.");
    }

    [Test]
    public void EvaluateAudio_ActiveFlowOperator_DoesNotConsumeEndedSoundOutsideRange()
    {
        const int sampleRate = 48000;
        const int clipSamples = 4096;
        const int lookaheadSamples = 240;
        var duration = AudioProcessContext.GetDurationForSampleCount(clipSamples, sampleRate);
        var lookahead = AudioProcessContext.GetDurationForSampleCount(lookaheadSamples, sampleRate);
        Scene scene = CreateScene(_basePath);
        var group = new SoundGroup();
        Element groupElement = CreateElement(_basePath, isEnabled: true, group);
        groupElement.Start.Value = duration;
        groupElement.Length.Value = MediaTime.FromSeconds(1);
        groupElement.ZIndex.Value = 0;
        ((PortalObject)groupElement.Objects[0]).Count.Value = 1;

        var child = new LimiterTailSound { LookaheadMs = 5f };
        Element childElement = CreateElement(_basePath, isEnabled: true, child);
        childElement.Length.Value = duration;
        childElement.ZIndex.Value = 1;

        scene.Children.Add(groupElement);
        scene.Children.Add(childElement);
        using var compositor = new SceneCompositor(scene, RenderServices);
        using var composer = new Composer { SampleRate = sampleRate };

        var firstRange = new TimeRange(MediaTime.Zero, duration);
        using AudioBuffer? first = composer.Compose(firstRange, compositor.EvaluateAudio(firstRange));

        var tailRange = new TimeRange(duration, lookahead);
        CompositionFrame tailFrame = compositor.EvaluateAudio(tailRange);
        CompositionEligibility eligibility = tailFrame.Eligibility
            ?? throw new AssertionException("Audio evaluation must capture eligibility.");
        using AudioBuffer? tail = composer.Compose(tailRange, tailFrame);

        Assert.Multiple(() =>
        {
            Assert.That(eligibility.Contains(child), Is.True,
                "An active portal must not consume an ended sound that is outside the evaluated range.");
            Assert.That(tail, Is.Not.Null);
            Assert.That(tail!.GetChannelData(0)[..lookaheadSamples].ToArray(), Has.Some.Not.EqualTo(0f),
                "Keeping the ended sound eligible must preserve its retained tail for the following range.");
        });
    }

    [Test]
    public void EvaluateAudio_DoesNotMaterializeOutOfRangeAudioObjectsForEligibility()
    {
        Scene scene = CreateScene(_basePath);
        var inactive = new CountingAudioObject();
        Element element = CreateElement(_basePath, isEnabled: true, inactive);
        element.Start.Value = MediaTime.FromSeconds(2);
        element.Length.Value = MediaTime.FromSeconds(1);
        scene.Children.Add(element);
        using var compositor = new SceneCompositor(scene, RenderServices);

        _ = compositor.EvaluateAudio(new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)));

        Assert.That(inactive.UpdateCount, Is.EqualTo(0),
            "Eligibility collection must not materialize an out-of-range audio resource.");
    }

    [Test]
    public void EvaluateAudio_ActiveFlowResourceIsUpdatedOnce()
    {
        Scene scene = CreateScene(_basePath);
        var counting = new CountingAudioObject();
        scene.Children.Add(CreateElement(_basePath, isEnabled: true, counting));
        using var compositor = new SceneCompositor(scene, RenderServices);

        CompositionFrame frame = compositor.EvaluateAudio(
            new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)));

        Assert.That(frame.Objects.Select(resource => resource.GetOriginal()), Has.Member(counting));
        Assert.That(counting.UpdateCount, Is.EqualTo(1),
            "An active flow object must be updated once while producing both the frame and its eligibility.");
    }

    [Test]
    public void EvaluateGraphics_TogglingIsEnabled_UpdatesFrameContents()
    {
        Scene scene = CreateScene(_basePath);
        Element element = CreateElement(_basePath, isEnabled: true, new TestGraphicsObject());
        scene.Children.Add(element);
        using var compositor = new SceneCompositor(scene, RenderServices);
        var time = MediaTime.FromSeconds(0.5);

        Assert.That(compositor.EvaluateGraphics(time).Objects.Length, Is.EqualTo(1));

        element.IsEnabled.Value = false;
        Assert.That(compositor.EvaluateGraphics(time).Objects.Length, Is.EqualTo(0));

        element.IsEnabled.Value = true;
        Assert.That(compositor.EvaluateGraphics(time).Objects.Length, Is.EqualTo(1));
    }

    [Test]
    public void EvaluateAudio_TogglingIsEnabled_UpdatesFrameContents()
    {
        // Graphics と Audio の両方が同じ SortLayers を経由するため、
        // 有効/無効切り替え時に音声側も一貫してフィルタされることを確認する。
        Scene scene = CreateScene(_basePath);
        Element element = CreateElement(_basePath, isEnabled: true, new TestAudioObject());
        scene.Children.Add(element);
        using var compositor = new SceneCompositor(scene, RenderServices);
        var range = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1));

        Assert.That(compositor.EvaluateAudio(range).Objects.Length, Is.EqualTo(1));

        element.IsEnabled.Value = false;
        Assert.That(compositor.EvaluateAudio(range).Objects.Length, Is.EqualTo(0));
    }

    [Test]
    public void EvaluateGraphics_SoloedLayer_OnlySoloedContributes()
    {
        Scene scene = CreateScene(_basePath);
        Element layer0 = CreateElement(_basePath, isEnabled: true, new TestGraphicsObject());
        layer0.ZIndex.Value = 0;
        Element layer1 = CreateElement(_basePath, isEnabled: true, new TestGraphicsObject());
        layer1.ZIndex.Value = 1;
        scene.Children.Add(layer0);
        scene.Children.Add(layer1);
        scene.Layers.Add(CreateLayer(0));
        scene.Layers.Add(CreateLayer(1, solo: true));
        using var compositor = new SceneCompositor(scene, RenderServices);

        CompositionFrame frame = compositor.EvaluateGraphics(MediaTime.FromSeconds(0.5));

        Assert.That(frame.Objects.Length, Is.EqualTo(1));
        Assert.That(frame.Objects[0].GetOriginal(), Is.SameAs(layer1.Objects[0]));
    }

    [Test]
    public void EvaluateAudio_MultipleSolos_AreNonExclusive()
    {
        Scene scene = CreateScene(_basePath);
        Element z0 = CreateElement(_basePath, isEnabled: true, new TestAudioObject());
        z0.ZIndex.Value = 0;
        Element z1 = CreateElement(_basePath, isEnabled: true, new TestAudioObject());
        z1.ZIndex.Value = 1;
        Element z2 = CreateElement(_basePath, isEnabled: true, new TestAudioObject());
        z2.ZIndex.Value = 2;
        scene.Children.Add(z0);
        scene.Children.Add(z1);
        scene.Children.Add(z2);
        scene.Layers.Add(CreateLayer(0, solo: true));
        scene.Layers.Add(CreateLayer(1));
        scene.Layers.Add(CreateLayer(2, solo: true));
        using var compositor = new SceneCompositor(scene, RenderServices);

        CompositionFrame frame = compositor.EvaluateAudio(
            new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)));

        Assert.That(frame.Objects.Length, Is.EqualTo(2));
        Assert.That(frame.Objects.Select(o => o.GetOriginal()),
            Is.EquivalentTo(new[] { z0.Objects[0], z2.Objects[0] }));
    }

    [Test]
    public void EvaluateGraphics_Solo_LayerWithoutModelIsExcluded()
    {
        Scene scene = CreateScene(_basePath);
        Element soloed = CreateElement(_basePath, isEnabled: true, new TestGraphicsObject());
        soloed.ZIndex.Value = 0;
        Element modelless = CreateElement(_basePath, isEnabled: true, new TestGraphicsObject());
        modelless.ZIndex.Value = 5;
        scene.Children.Add(soloed);
        scene.Children.Add(modelless);
        scene.Layers.Add(CreateLayer(0, solo: true));
        using var compositor = new SceneCompositor(scene, RenderServices);

        CompositionFrame frame = compositor.EvaluateGraphics(MediaTime.FromSeconds(0.5));

        Assert.That(frame.Objects.Length, Is.EqualTo(1));
        Assert.That(frame.Objects[0].GetOriginal(), Is.SameAs(soloed.Objects[0]));
    }

    [Test]
    public void EvaluateGraphics_VideoMutedLayer_ExcludedFromGraphics()
    {
        Scene scene = CreateScene(_basePath);
        Element z0 = CreateElement(_basePath, isEnabled: true, new TestGraphicsObject());
        z0.ZIndex.Value = 0;
        Element z1 = CreateElement(_basePath, isEnabled: true, new TestGraphicsObject());
        z1.ZIndex.Value = 1;
        scene.Children.Add(z0);
        scene.Children.Add(z1);
        scene.Layers.Add(CreateLayer(0, videoMuted: true));
        scene.Layers.Add(CreateLayer(1));
        using var compositor = new SceneCompositor(scene, RenderServices);

        CompositionFrame frame = compositor.EvaluateGraphics(MediaTime.FromSeconds(0.5));

        Assert.That(frame.Objects.Length, Is.EqualTo(1));
        Assert.That(frame.Objects[0].GetOriginal(), Is.SameAs(z1.Objects[0]));
    }

    [Test]
    public void EvaluateAudio_VideoMutedLayer_StillComposesAudio()
    {
        Scene scene = CreateScene(_basePath);
        Element z0 = CreateElement(_basePath, isEnabled: true, new TestAudioObject());
        z0.ZIndex.Value = 0;
        scene.Children.Add(z0);
        scene.Layers.Add(CreateLayer(0, videoMuted: true));
        using var compositor = new SceneCompositor(scene, RenderServices);

        CompositionFrame frame = compositor.EvaluateAudio(
            new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)));

        Assert.That(frame.Objects.Length, Is.EqualTo(1));
        Assert.That(frame.Objects[0].GetOriginal(), Is.SameAs(z0.Objects[0]));
    }

    [Test]
    public void EvaluateAudio_AudioMutedLayer_ExcludedFromAudio()
    {
        Scene scene = CreateScene(_basePath);
        Element z0 = CreateElement(_basePath, isEnabled: true, new TestAudioObject());
        z0.ZIndex.Value = 0;
        Element z1 = CreateElement(_basePath, isEnabled: true, new TestAudioObject());
        z1.ZIndex.Value = 1;
        scene.Children.Add(z0);
        scene.Children.Add(z1);
        scene.Layers.Add(CreateLayer(0, audioMuted: true));
        scene.Layers.Add(CreateLayer(1));
        using var compositor = new SceneCompositor(scene, RenderServices);

        CompositionFrame frame = compositor.EvaluateAudio(
            new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)));
        CompositionEligibility eligibility = frame.Eligibility
            ?? throw new AssertionException("Audio evaluation must capture eligibility.");

        Assert.That(frame.Objects.Length, Is.EqualTo(1));
        Assert.That(frame.Objects[0].GetOriginal(), Is.SameAs(z1.Objects[0]));
        Assert.That(eligibility.Contains(z0.Objects[0]), Is.False);
        Assert.That(eligibility.Contains(z1.Objects[0]), Is.True);
    }

    [Test]
    public void CompositionEligibility_UsesReferenceIdentity()
    {
        var first = new ValueEqualEligibilityObject();
        var second = new ValueEqualEligibilityObject();
        var eligibility = new CompositionEligibility([first]);

        Assert.That(eligibility.Contains(first), Is.True);
        Assert.That(eligibility.Contains(second), Is.False);
    }

    [Test]
    public void EvaluateGraphics_AudioMutedLayer_StillComposesGraphics()
    {
        Scene scene = CreateScene(_basePath);
        Element z0 = CreateElement(_basePath, isEnabled: true, new TestGraphicsObject());
        z0.ZIndex.Value = 0;
        scene.Children.Add(z0);
        scene.Layers.Add(CreateLayer(0, audioMuted: true));
        using var compositor = new SceneCompositor(scene, RenderServices);

        CompositionFrame frame = compositor.EvaluateGraphics(MediaTime.FromSeconds(0.5));

        Assert.That(frame.Objects.Length, Is.EqualTo(1));
        Assert.That(frame.Objects[0].GetOriginal(), Is.SameAs(z0.Objects[0]));
        Assert.That(frame.Eligibility, Is.Null,
            "Graphics frames do not consume eligibility and must not allocate a scene-wide snapshot.");
    }

    [Test]
    public void EvaluateGraphics_LockedElement_StillEvaluated()
    {
        Scene scene = CreateScene(_basePath);
        Element element = CreateElement(_basePath, isEnabled: true, new TestGraphicsObject());
        element.IsLocked.Value = true;
        scene.Children.Add(element);
        using var compositor = new SceneCompositor(scene, RenderServices);

        CompositionFrame frame = compositor.EvaluateGraphics(MediaTime.FromSeconds(0.5));

        Assert.That(frame.Objects.Length, Is.EqualTo(1));
        Assert.That(frame.Objects[0].GetOriginal(), Is.SameAs(element.Objects[0]));
    }

    [Test]
    public void EvaluateGraphics_SoloToggledBetweenEvaluations_IsReflected()
    {
        Scene scene = CreateScene(_basePath);
        Element z0 = CreateElement(_basePath, isEnabled: true, new TestGraphicsObject());
        z0.ZIndex.Value = 0;
        Element z1 = CreateElement(_basePath, isEnabled: true, new TestGraphicsObject());
        z1.ZIndex.Value = 1;
        scene.Children.Add(z0);
        scene.Children.Add(z1);
        TimelineLayer layer1 = CreateLayer(1);
        scene.Layers.Add(CreateLayer(0));
        scene.Layers.Add(layer1);
        using var compositor = new SceneCompositor(scene, RenderServices);

        Assert.That(compositor.EvaluateGraphics(MediaTime.FromSeconds(0.5)).Objects.Length, Is.EqualTo(2));

        layer1.IsSolo.Value = true;
        CompositionFrame frame = compositor.EvaluateGraphics(MediaTime.FromSeconds(0.5));

        Assert.That(frame.Objects.Length, Is.EqualTo(1));
        Assert.That(frame.Objects[0].GetOriginal(), Is.SameAs(z1.Objects[0]));
    }

    [Test]
    public void EvaluateGraphics_MuteToggledBetweenEvaluations_IsReflected()
    {
        Scene scene = CreateScene(_basePath);
        Element element = CreateElement(_basePath, isEnabled: true, new TestGraphicsObject());
        scene.Children.Add(element);
        TimelineLayer layer = CreateLayer(0);
        scene.Layers.Add(layer);
        using var compositor = new SceneCompositor(scene, RenderServices);

        Assert.That(compositor.EvaluateGraphics(MediaTime.FromSeconds(0.5)).Objects.Length, Is.EqualTo(1));

        layer.IsVideoMuted.Value = true;

        Assert.That(compositor.EvaluateGraphics(MediaTime.FromSeconds(0.5)).Objects, Is.Empty);
    }

    [Test]
    public void EvaluateGraphics_LayerAddedBetweenEvaluations_IsReflected()
    {
        Scene scene = CreateScene(_basePath);
        Element element = CreateElement(_basePath, isEnabled: true, new TestGraphicsObject());
        scene.Children.Add(element);
        using var compositor = new SceneCompositor(scene, RenderServices);

        Assert.That(compositor.EvaluateGraphics(MediaTime.FromSeconds(0.5)).Objects.Length, Is.EqualTo(1));

        scene.Layers.Add(CreateLayer(0, videoMuted: true));

        Assert.That(compositor.EvaluateGraphics(MediaTime.FromSeconds(0.5)).Objects, Is.Empty);
    }

    [Test]
    public void EvaluateGraphics_LayerZIndexChangedBetweenEvaluations_IsReflected()
    {
        Scene scene = CreateScene(_basePath);
        Element element = CreateElement(_basePath, isEnabled: true, new TestGraphicsObject());
        element.ZIndex.Value = 1;
        scene.Children.Add(element);
        TimelineLayer layer = CreateLayer(0, videoMuted: true);
        scene.Layers.Add(layer);
        using var compositor = new SceneCompositor(scene, RenderServices);

        Assert.That(compositor.EvaluateGraphics(MediaTime.FromSeconds(0.5)).Objects.Length, Is.EqualTo(1));

        layer.ZIndex.Value = 1;

        Assert.That(compositor.EvaluateGraphics(MediaTime.FromSeconds(0.5)).Objects, Is.Empty);
    }

    [Test]
    public void EvaluateGraphics_CompositorForceOriginalTrue_SeedsPreferProxyFalse()
    {
        Scene scene = CreateScene(_basePath);
        var capture = new SceneCompositorContextCaptureDrawable();
        scene.Children.Add(CreateElement(_basePath, isEnabled: true, capture));
        using var compositor = new SceneCompositor(scene, RenderServices) { ForceOriginalSource = true };

        compositor.EvaluateGraphics(MediaTime.FromSeconds(0.5));

        Assert.Multiple(() =>
        {
            Assert.That(capture.CapturedPreferProxy, Has.Count.EqualTo(1));
            Assert.That(capture.CapturedPreferProxy[0], Is.False);
        });
    }

    [TestCase(PreviewSourceMode.PreferProxy, true)]
    [TestCase(PreviewSourceMode.ForceOriginal, false)]
    public void EvaluateGraphics_CompositorForceOriginalFalse_SeedsPreferProxyFromGlobalConfig(
        PreviewSourceMode mode, bool expectedPreferProxy)
    {
        PreviewSourceMode original = _testConfiguration.EditorConfig.PreviewSourceMode.Value;
        try
        {
            _testConfiguration.EditorConfig.PreviewSourceMode.Value = mode;
            Scene scene = CreateScene(_basePath);
            var capture = new SceneCompositorContextCaptureDrawable();
            scene.Children.Add(CreateElement(_basePath, isEnabled: true, capture));
            using var compositor = new SceneCompositor(scene, RenderServices);

            compositor.EvaluateGraphics(MediaTime.FromSeconds(0.5));

            Assert.Multiple(() =>
            {
                Assert.That(capture.CapturedPreferProxy, Has.Count.EqualTo(1));
                Assert.That(capture.CapturedPreferProxy[0], Is.EqualTo(expectedPreferProxy));
            });
        }
        finally
        {
            _testConfiguration.EditorConfig.PreviewSourceMode.Value = original;
        }
    }


    // The dangerous export configuration: the compositor forces original decode while the global
    // preview mode prefers proxies. Without SceneDrawable's propagation the nested compositor
    // would seed PreferProxy from the global config and export a referenced scene from proxies.
    [Test]
    public void EvaluateGraphics_ExportForceOriginal_OverridesPreferProxyConfigInReferencedScene()
    {
        PreviewSourceMode original = _testConfiguration.EditorConfig.PreviewSourceMode.Value;
        try
        {
            _testConfiguration.EditorConfig.PreviewSourceMode.Value = PreviewSourceMode.PreferProxy;
            Scene childScene = CreateScene(_basePath);
            var capture = new SceneCompositorContextCaptureDrawable();
            childScene.Children.Add(CreateElement(_basePath, isEnabled: true, capture));
            Scene parentScene = CreateScene(_basePath);
            var sceneDrawable = new SceneDrawable();
            sceneDrawable.ReferencedScene.Expression = SceneReferenceTestHelper.Create(parentScene, childScene);
            parentScene.Children.Add(CreateElement(_basePath, isEnabled: true, sceneDrawable));
            using var compositor = new SceneCompositor(parentScene, RenderServices) { ForceOriginalSource = true };

            compositor.EvaluateGraphics(MediaTime.FromSeconds(0.5));

            Assert.Multiple(() =>
            {
                Assert.That(capture.CapturedPreferProxy, Has.Count.EqualTo(1));
                Assert.That(capture.CapturedPreferProxy[0], Is.False);
            });
        }
        finally
        {
            _testConfiguration.EditorConfig.PreviewSourceMode.Value = original;
        }
    }

    [Test]
    public void EvaluateAudio_ExportForceOriginal_PropagatesIntoReferencedSceneSound()
    {
        PreviewSourceMode original = _testConfiguration.EditorConfig.PreviewSourceMode.Value;
        try
        {
            _testConfiguration.EditorConfig.PreviewSourceMode.Value = PreviewSourceMode.PreferProxy;
            Scene childScene = CreateScene(_basePath);
            Scene parentScene = CreateScene(_basePath);
            var sceneSound = new SceneSound();
            sceneSound.ReferencedScene.Expression = SceneReferenceTestHelper.Create(parentScene, childScene);
            parentScene.Children.Add(CreateElement(_basePath, isEnabled: true, sceneSound));
            using var compositor = new SceneCompositor(parentScene, RenderServices) { ForceOriginalSource = true };

            CompositionFrame frame = compositor.EvaluateAudio(
                new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)));

            var resource = (SceneSound.Resource)frame.Objects[0];
            Assert.Multiple(() =>
            {
                Assert.That(resource._compositor, Is.Not.Null);
                Assert.That(resource._compositor!.ForceOriginalSource, Is.True);
            });
        }
        finally
        {
            _testConfiguration.EditorConfig.PreviewSourceMode.Value = original;
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ReferencedSceneSoundKeepsTheHostPresetAndLiveSourceMode(bool forceOriginal)
    {
        _testConfiguration.ProxyStoreConfig.DefaultPreset.Value = (int)ProxyPreset.Half;
        Scene child = CreateScene(_basePath);
        Scene parent = CreateScene(_basePath);
        CompositionContext? captured = null;
        var capture = new EvaluationCaptureSound { OnEvaluate = context => captured = context };
        child.Children.Add(CreateElement(_basePath, isEnabled: true, capture));
        var sound = new SceneSound();
        sound.ReferencedScene.Expression = SceneReferenceTestHelper.Create(parent, child);
        parent.Children.Add(CreateElement(_basePath, isEnabled: true, sound));
        using var compositor = new SceneCompositor(parent, RenderServices)
        {
            ForceOriginalSource = forceOriginal
        };
        var range = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1));
        var resource = (SceneSound.Resource)compositor.EvaluateAudio(range).Objects.Single();
        resource._compositor!.EvaluateAudio(range);
        Assert.That(captured!.PreferredProxyPreset, Is.EqualTo(ProxyPreset.Half));
        Assert.That(captured.PreferProxy, Is.EqualTo(!forceOriginal));

        _testConfiguration.ProxyStoreConfig.DefaultPreset.Value = (int)ProxyPreset.Eighth;
        _testConfiguration.EditorConfig.PreviewSourceMode.Value = PreviewSourceMode.ForceOriginal;
        resource._compositor.EvaluateAudio(range);
        Assert.That(captured.PreferredProxyPreset, Is.EqualTo(ProxyPreset.Eighth));
        Assert.That(captured.PreferProxy, Is.False);
    }

    [Test]
    public void SceneSound_LatencyQueriesValidateSampleRateBeforeNestedComposerExists()
    {
        Scene childScene = CreateScene(_basePath);
        Scene parentScene = CreateScene(_basePath);
        var sceneSound = new SceneSound();
        parentScene.Children.Add(CreateElement(_basePath, isEnabled: true, sceneSound));
        sceneSound.ReferencedScene.Expression = SceneReferenceTestHelper.Create(parentScene, childScene);
        sceneSound.TimeRange.Value = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1));
        using var resource = (SceneSound.Resource)sceneSound.ToResource(new CompositionContext(MediaTime.Zero) { Fonts = TestFonts.Manager });
        using var context = new AudioContext(48000, 2);

        sceneSound.Compose(context, resource);
        AudioNode nestedNode = context.GetOutputNodes().Single();
        while (nestedNode.Inputs.Count == 1)
            nestedNode = nestedNode.Inputs[0];

        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => nestedNode.GetTotalLatencySamples(0));
            Assert.Throws<ArgumentOutOfRangeException>(() => nestedNode.GetDrainLatencySamples(-1));
        });
    }

    [Test]
    public void EvaluateAudio_ReferencedSceneFlushesNestedLimiterTail()
    {
        const int sampleRate = 48000;
        const int clipSamples = 4096;
        const int lookaheadSamples = 240;
        var duration = MediaTime.FromSeconds((double)clipSamples / sampleRate);
        Scene childScene = CreateScene(_basePath);
        var childSound = new LimiterTailSound { LookaheadMs = 5f };
        Element childElement = CreateElement(_basePath, isEnabled: true, childSound);
        childElement.Length.Value = duration;
        childScene.Children.Add(childElement);

        Scene parentScene = CreateScene(_basePath);
        var sceneSound = new SceneSound();
        sceneSound.ReferencedScene.Expression = SceneReferenceTestHelper.Create(parentScene, childScene);
        Element parentElement = CreateElement(_basePath, isEnabled: true, sceneSound);
        parentElement.Length.Value = duration;
        parentScene.Children.Add(parentElement);

        using var compositor = new SceneCompositor(parentScene, RenderServices);
        using var composer = new Composer { SampleRate = sampleRate };

        var firstRange = new TimeRange(MediaTime.Zero, duration);
        using AudioBuffer? first = composer.Compose(firstRange, compositor.EvaluateAudio(firstRange));

        var tailRange = new TimeRange(
            duration,
            MediaTime.FromSeconds((double)lookaheadSamples / sampleRate));
        using AudioBuffer? tail = composer.Compose(tailRange, compositor.EvaluateAudio(tailRange));

        Assert.That(first, Is.Not.Null);
        Assert.That(tail, Is.Not.Null);
        Assert.That(
            tail!.GetChannelData(0)[..lookaheadSamples].ToArray(),
            Has.Some.Not.EqualTo(0f),
            "A referenced scene must propagate its nested limiter tail through SceneNode.Flush.");
    }

    [Test]
    public void EvaluateAudio_ReferencedSceneMuteSuppressesNestedLimiterTail()
    {
        const int sampleRate = 48000;
        const int clipSamples = 4096;
        const int lookaheadSamples = 240;
        var duration = MediaTime.FromSeconds((double)clipSamples / sampleRate);
        Scene childScene = CreateScene(_basePath);
        var childSound = new LimiterTailSound { LookaheadMs = 5f };
        Element childElement = CreateElement(_basePath, isEnabled: true, childSound);
        childElement.Length.Value = duration;
        childScene.Children.Add(childElement);
        TimelineLayer childLayer = CreateLayer(0);
        childScene.Layers.Add(childLayer);

        Scene parentScene = CreateScene(_basePath);
        var sceneSound = new SceneSound();
        sceneSound.ReferencedScene.Expression = SceneReferenceTestHelper.Create(parentScene, childScene);
        Element parentElement = CreateElement(_basePath, isEnabled: true, sceneSound);
        parentElement.Length.Value = duration;
        parentScene.Children.Add(parentElement);

        using var compositor = new SceneCompositor(parentScene, RenderServices);
        using var composer = new Composer { SampleRate = sampleRate };

        var firstRange = new TimeRange(MediaTime.Zero, duration);
        using AudioBuffer? first = composer.Compose(firstRange, compositor.EvaluateAudio(firstRange));

        childLayer.IsAudioMuted.Value = true;
        var tailRange = new TimeRange(
            duration,
            MediaTime.FromSeconds((double)lookaheadSamples / sampleRate));
        using AudioBuffer? tail = composer.Compose(tailRange, compositor.EvaluateAudio(tailRange));

        Assert.That(first, Is.Not.Null);
        Assert.That(tail, Is.Not.Null);
        Assert.That(
            tail!.GetChannelData(0)[..lookaheadSamples].ToArray(),
            Has.All.EqualTo(0f),
            "A referenced scene muted before the terminal drain must not emit its retained limiter tail.");
    }

    [Test]
    public void EvaluateAudio_TrimmedReferencedSceneUsesTerminalNestedDrainLatency()
    {
        const int sampleRate = 48000;
        const int childSamples = sampleRate;
        const int parentSamples = sampleRate / 2;
        var childDuration = AudioProcessContext.GetDurationForSampleCount(childSamples, sampleRate);
        var parentDuration = AudioProcessContext.GetDurationForSampleCount(parentSamples, sampleRate);
        Scene childScene = CreateScene(_basePath);
        var childSound = new LimiterDelayTailSound
        {
            LookaheadMs = 20f,
            LookaheadRampEnd = MediaTime.FromSeconds(0.5),
        };
        Element childElement = CreateElement(_basePath, isEnabled: true, childSound);
        childElement.Length.Value = childDuration;
        childScene.Children.Add(childElement);

        Scene parentScene = CreateScene(_basePath);
        var sceneSound = new SceneSound();
        sceneSound.ReferencedScene.Expression = SceneReferenceTestHelper.Create(parentScene, childScene);
        Element parentElement = CreateElement(_basePath, isEnabled: true, sceneSound);
        parentElement.Length.Value = parentDuration;
        parentScene.Children.Add(parentElement);

        using var compositor = new SceneCompositor(parentScene, RenderServices);
        using var composer = new Composer { SampleRate = sampleRate };

        var firstRange = new TimeRange(MediaTime.Zero, parentDuration);
        using AudioBuffer? first = composer.Compose(firstRange, compositor.EvaluateAudio(firstRange));

        var tailRange = new TimeRange(parentDuration, AudioProcessContext.GetDurationForSampleCount(960, sampleRate));
        using AudioBuffer? tail = composer.Compose(tailRange, compositor.EvaluateAudio(tailRange));

        Assert.That(first, Is.Not.Null);
        Assert.That(tail, Is.Not.Null);
        Assert.That(tail!.GetChannelData(0).ToArray(), Has.All.EqualTo(0f),
            "A trimmed referenced scene whose limiter is at terminal zero latency must not flush excess zero-fed stateful delay blocks.");
    }

    [Beutl.Engine.SuppressResourceClassGeneration]
    private class TestGraphicsObject : EngineObject
    {
        public override CompositionTarget GetCompositionTarget() => CompositionTarget.Graphics;
    }

    [Beutl.Engine.SuppressResourceClassGeneration]
    private sealed class DisposalCallbackObject(Action onDispose) : TestGraphicsObject
    {
        public override Resource ToResource(CompositionContext context)
        {
            var resource = new CallbackResource(onDispose);
            bool versionBumped = true;
            resource.Reconcile(this, context, ref versionBumped);
            return resource;
        }

        private sealed class CallbackResource(Action callback) : Resource
        {
            protected override void Dispose(bool disposing)
            {
                if (disposing) callback();
                base.Dispose(disposing);
            }
        }
    }

    [Beutl.Engine.SuppressResourceClassGeneration]
    private sealed class BlockingReconcileObject(
        CompositionTarget target,
        ManualResetEventSlim entered,
        ManualResetEventSlim allowContinue) : EngineObject
    {
        private bool _blockNextReconcile;

        public bool BlockNextReconcile
        {
            get => Volatile.Read(ref _blockNextReconcile);
            set => Volatile.Write(ref _blockNextReconcile, value);
        }

        public override CompositionTarget GetCompositionTarget() => target;

        public override Resource ToResource(CompositionContext context)
        {
            var resource = new BlockingResource(this, entered, allowContinue);
            bool versionBumped = true;
            resource.Reconcile(this, context, ref versionBumped);
            return resource;
        }

        private sealed class BlockingResource(
            BlockingReconcileObject owner,
            ManualResetEventSlim entered,
            ManualResetEventSlim allowContinue) : Resource
        {
            public override void Reconcile(EngineObject obj, CompositionContext context, ref bool versionBumped)
            {
                if (owner.BlockNextReconcile)
                {
                    owner.BlockNextReconcile = false;
                    entered.Set();
                    if (!allowContinue.Wait(TestLimits.Hang))
                        throw new TimeoutException("Reconcile was not released.");
                }

                base.Reconcile(obj, context, ref versionBumped);
            }
        }
    }

    [Beutl.Engine.SuppressResourceClassGeneration]
    private sealed class BlockingToResourceObject(
        ManualResetEventSlim entered,
        ManualResetEventSlim allowContinue) : TestGraphicsObject
    {
        private int _blockFirst = 1;

        public void ResetBlock() => Interlocked.Exchange(ref _blockFirst, 1);

        public override Resource ToResource(CompositionContext context)
        {
            if (Interlocked.Exchange(ref _blockFirst, 0) == 1)
            {
                entered.Set();
                if (!allowContinue.Wait(TestLimits.Hang))
                    throw new TimeoutException("ToResource was not released.");
            }

            return base.ToResource(context);
        }
    }

    [Beutl.Engine.SuppressResourceClassGeneration]
    private sealed class CapturingFlowConsumerDrawable : Drawable, IFlowOperator
    {
        public override Drawable.Resource ToResource(CompositionContext context)
        {
            var resource = new ConsumerResource();
            bool versionBumped = true;
            resource.Reconcile(this, context, ref versionBumped);
            return resource;
        }

        public sealed class ConsumerResource : Drawable.Resource
        {
            public EngineObject.Resource? CapturedInput { get; private set; }

            public override void Reconcile(EngineObject obj, CompositionContext context, ref bool versionBumped)
            {
                base.Reconcile(obj, context, ref versionBumped);
                CapturedInput = context.Flow is { Count: > 0 } ? context.Flow[0] : null;
            }

            protected override Size MeasureCore(Size availableSize) => Size.Empty;

            protected override void OnDraw(GraphicsContext2D context)
            {
            }
        }
    }

    [Beutl.Engine.SuppressResourceClassGeneration]
    private class TestAudioObject : EngineObject
    {
        public override CompositionTarget GetCompositionTarget() => CompositionTarget.Audio;
    }

    [Beutl.Engine.SuppressResourceClassGeneration]
    private sealed class ValueEqualEligibilityObject : EngineObject
    {
        public override bool Equals(object? obj) => obj is ValueEqualEligibilityObject;

        public override int GetHashCode() => 0;
    }

    private sealed class ValueEqualElement : Element
    {
        public override bool Equals(object? obj) => obj is ValueEqualElement;

        public override int GetHashCode() => 0;
    }
}

internal sealed partial class CountingAudioObject : EngineObject, IFlowOperator
{
    public int UpdateCount { get; private set; }

    public override CompositionTarget GetCompositionTarget() => CompositionTarget.Audio;

    public partial class Resource
    {
        partial void PostReconcile(CountingAudioObject obj, CompositionContext context)
        {
            obj.UpdateCount++;
        }
    }
}

internal sealed partial class SceneCompositorContextCaptureDrawable : Drawable
{
    public List<bool> CapturedPreferProxy { get; } = [];

    public partial class Resource
    {
        protected override Size MeasureCore(Size availableSize) => Size.Empty;

        protected override void OnDraw(GraphicsContext2D context)
        {
        }

        partial void PostReconcile(SceneCompositorContextCaptureDrawable obj, CompositionContext context)
        {
            obj.CapturedPreferProxy.Add(context.PreferProxy);
        }
    }
}
