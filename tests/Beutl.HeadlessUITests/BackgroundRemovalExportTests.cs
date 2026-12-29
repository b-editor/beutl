using Avalonia;
using Avalonia.Headless.NUnit;
using Beutl.Editor;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Media;
using Beutl.Media.Mattes;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.ViewModels;

namespace Beutl.HeadlessUITests;

// An export makes the mattes of the backgrounds that it removes before anything renders.
[TestFixture]
public sealed class BackgroundRemovalExportTests
{
    private string _folder = null!;

    [SetUp]
    public void SetUp() => _folder = Directory.CreateTempSubdirectory("beutl_background_export_").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_folder, recursive: true);

    [AvaloniaTest]
    public async Task The_frames_of_the_range_are_made_before_the_encoder_starts()
    {
        using var host = new BackgroundRemovalTestHost();
        host.Models.Open();
        var encoder = new PanelEncoder();
        int madeAtEncode = -1;
        encoder.Length = _ =>
        {
            madeAtEncode = host.Models.Count;
            return 10;
        };
        var reported = new List<BackgroundMattePreparationProgress>();

        ExportJobResult result = await RunAsync(host, encoder, new Reports(reported.Add), CancellationToken.None)
            .WaitAsync(BackgroundRemovalTestHost.Limit);

        Assert.Multiple(() =>
        {
            // The 30 frames of the second, and the two after them that steady the last ones.
            Assert.That(madeAtEncode, Is.EqualTo(32));
            Assert.That(reported.Last().MadeFrames, Is.EqualTo(32));
            Assert.That(reported.Last().WantedFrames, Is.EqualTo(32));
            Assert.That(result.PreparationTime, Is.GreaterThan(TimeSpan.Zero));
        });
    }

    [AvaloniaTest]
    public async Task An_export_that_is_canceled_while_it_analyses_writes_nothing()
    {
        using var host = new BackgroundRemovalTestHost();
        var encoder = new PanelEncoder();
        using var canceled = new CancellationTokenSource();

        Task<ExportJobResult> export = RunAsync(host, encoder, new Reports(_ => canceled.Cancel()), canceled.Token);

        await Assert.ThrowsAsync(
            Is.InstanceOf<OperationCanceledException>(), async () => await export.WaitAsync(BackgroundRemovalTestHost.Limit));
        Assert.Multiple(() =>
        {
            Assert.That(encoder.Started, Is.Zero);
            Assert.That(File.Exists(Path.Combine(_folder, "out.mp4")), Is.False);
        });
    }

    [AvaloniaTest]
    public async Task An_export_fails_with_the_reason_that_it_cannot_be_analysed()
    {
        using var host = new BackgroundRemovalTestHost();
        host.Models.Fails = true;
        host.Models.Open();
        var encoder = new PanelEncoder();

        BackgroundMatteException? thrown = await Assert.ThrowsAsync<BackgroundMatteException>(
            async () => await RunAsync(host, encoder, null, CancellationToken.None).WaitAsync(BackgroundRemovalTestHost.Limit));

        Assert.Multiple(() =>
        {
            Assert.That(thrown!.Message, Is.EqualTo("The model fails."));
            Assert.That(encoder.Started, Is.Zero);
        });
    }

    [AvaloniaTest]
    public async Task The_copy_that_is_exported_keeps_its_mattes_where_the_project_has_them()
    {
        await TestReset.ResetShellAsync();
        using var host = new BackgroundRemovalTestHost();
        host.Models.Open();
        (Project project, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("background-snapshot");
        await TestShell.AddElementAsync(editor, () => CreateVideo(host), MediaTime.Zero, MediaTime.FromSeconds(1));
        var services = new SceneRenderServices(TestShell.FontManager, ((TestApp)Application.Current!).Decoders);
        var range = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1));

        Scene copy = SceneSnapshot.Create(scene);
        IReadOnlyList<BackgroundRemovalNeed> original = await BackgroundRemovalPreparation.CollectAsync(
            scene, range, null, services, CancellationToken.None);
        IReadOnlyList<BackgroundRemovalNeed> copied = await BackgroundRemovalPreparation.CollectAsync(
            copy, range, null, services, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(original.Single().Wanted.Subject.Folder, Is.EqualTo(Path.GetDirectoryName(project.Uri!.LocalPath)));
            Assert.That(copied.Single().Wanted, Is.EqualTo(original.Single().Wanted));
        });
    }

    private static SourceVideo CreateVideo(BackgroundRemovalTestHost host)
    {
        SourceVideo video = host.CreateVideoObject("cat");
        ((FilterEffectGroup)video.FilterEffect.Value!).Children.Add(new BackgroundRemoval());
        return video;
    }

    private Task<ExportJobResult> RunAsync(
        BackgroundRemovalTestHost host, PanelEncoder encoder, IProgress<BackgroundMattePreparationProgress>? progress,
        CancellationToken cancellationToken)
    {
        var element = new Element { Start = { Value = MediaTime.Zero }, Length = { Value = MediaTime.FromSeconds(1) } };
        element.Objects.Add(CreateVideo(host));
        var scene = new Scene(64, 36, "export") { Duration = { Value = MediaTime.FromSeconds(1) } };
        scene.Children.Add(element);
        var job = new ExportJob(scene, TestShell.FontManager, ((TestApp)Application.Current!).Decoders)
        {
            FrameRate = new Rational(30, 1),
            SampleRate = 44100,
            PreparationProgress = progress,
        };
        return job.RunAsync(encoder, Path.Combine(_folder, "out.mp4"), cancellationToken);
    }

    private sealed class Reports(Action<BackgroundMattePreparationProgress> report) : IProgress<BackgroundMattePreparationProgress>
    {
        public void Report(BackgroundMattePreparationProgress value) => report(value);
    }
}
