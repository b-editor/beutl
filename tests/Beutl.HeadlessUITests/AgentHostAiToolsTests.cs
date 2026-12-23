using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Beutl.AgentHost;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Sessions;
using Beutl.Api.Services;
using Beutl.Audio;
using Beutl.Editor.Components.AiWorkspaceTab.Services;
using Beutl.Editor.Services.AI;
using Beutl.Graphics;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.NodeGraph.Generative;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Services.AI;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Reactive.Bindings;
using SkiaSharp;
using static Beutl.HeadlessUITests.AgentHostTestHelpers;
using DescriptionAttribute = System.ComponentModel.DescriptionAttribute;

namespace Beutl.HeadlessUITests;

[TestFixture]
[NonParallelizable]
public sealed class AgentHostAiToolsTests
{
    private string _directory = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "beutl-agent-ai-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [TearDown]
    public void TearDown()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    // Without sceneId a call made during a thread's turn — from the Agent tab or from a phone, whose
    // turn has no editor of its own — saves for that thread's project and never falls back to the
    // selected tab, so the generation descriptions must say so instead of promising it (#5590).
    [Test]
    public void GenerationDescriptionsStateWhereASceneIdLessCallSaves()
    {
        string[] methods =
        [
            nameof(AgentHostAiTools.GenerateImage),
            nameof(AgentHostAiTools.EditImage),
            nameof(AgentHostAiTools.GenerateVideo),
            nameof(AgentHostAiTools.EditVideo),
        ];

        Assert.Multiple(() =>
        {
            foreach (string method in methods)
            {
                string description = DescriptionOf(method);
                Assert.That(description,
                    Does.Contain("during a turn of your thread the thread's own scene or another open scene of its project"), method);
                Assert.That(description, Does.Contain("in any other call, the selected tab's"), method);
                Assert.That(description, Does.Not.Contain("or else the selected tab"), method);
            }
        });
    }

    private static string DescriptionOf(string method)
        => typeof(AgentHostAiTools).GetMethod(method)!.GetCustomAttribute<DescriptionAttribute>()!.Description;

    [AvaloniaTest]
    public async Task TheInAppHostListsTheAiToolsAndRefusesThemWithoutAnAccount()
    {
        await TestReset.ResetShellAsync();
        var endpoint = new AgentHostEndpoint(
            new ProjectService(TestShell.Configuration.ViewConfig, TestShell.FontManager, TestShell.Notifications, TestShell.Sessions),
            new EditorService(new ExtensionProvider(TestShell.Configuration.ExtensionConfig), TestShell.MainViewModel.AppServices, TestShell.Sessions),
            UnavailableAgentAiBackend.Instance,
            AvailablePort(),
            "test-token",
            registryDirectory: _directory);
        try
        {
            await endpoint.StartAsync();
            await using McpClient client = await ConnectAsync(endpoint);

            var listedTools = await client.ListToolsAsync();
            string[] names = [.. listedTools.Select(tool => tool.Name)];
            string[] paidTools = ["generate_image", "edit_image", "generate_video", "edit_video", "transcribe_audio"];
            foreach (var tool in listedTools.Where(tool => paidTools.Contains(tool.Name)))
            {
                var schema = tool.ProtocolTool.InputSchema;
                Assert.That(schema.GetProperty("properties").TryGetProperty("requestKey", out _), Is.True, tool.Name);
                if (schema.TryGetProperty("required", out var required))
                    Assert.That(required.EnumerateArray().Select(name => name.GetString()), Does.Not.Contain("requestKey"));
            }
            CallToolResult result = await client.CallToolAsync(
                "generate_image",
                new Dictionary<string, object?> { ["prompt"] = "a lighthouse", ["waitSeconds"] = 0 });
            string text = string.Join("\n", result.Content.OfType<TextContentBlock>().Select(block => block.Text));

            Assert.Multiple(() =>
            {
                Assert.That(names, Is.SupersetOf(new[]
                {
                    "list_ai_models", "generate_image", "edit_image", "generate_video", "edit_video",
                    "transcribe_audio", "list_ai_jobs", "read_ai_job", "cancel_ai_job",
                }));
                Assert.That(text, Does.Contain(ErrorCode.AiUnavailable), "the tools are constructed and report the missing account");
            });
        }
        finally
        {
            await endpoint.StopAsync();
        }
    }

    [AvaloniaTest]
    public async Task RetryingARequestWhoseWaitWasLostReturnsTheSameGeneration()
    {
        await TestShell.OpenNewSceneAsync("agent-ai-retry");
        var backend = new FakeBackend { Result = WritePng("result.png"), Gate = new TaskCompletionSource() };
        using var jobs = new AgentAiJobManager();
        var tools = CreateTools(TestShell.Editor, jobs, backend);
        using var disconnected = new CancellationTokenSource();

        Task<ToolResult<AgentAiJobSnapshot>> original = tools.GenerateImage(
            "a lighthouse", waitSeconds: 30, requestKey: "original", cancellationToken: disconnected.Token).AsTask();
        await HeadlessTestHelpers.WaitUntilAsync(() => jobs.List().Count == 1);
        disconnected.Cancel();
        Assert.That((await original).IsSuccess, Is.False);

        ToolResult<AgentAiJobSnapshot>[] retries = await Task.WhenAll(
            tools.GenerateImage("a lighthouse", waitSeconds: 0, requestKey: "original").AsTask(),
            tools.GenerateImage("a lighthouse", waitSeconds: 0, requestKey: "original").AsTask());
        string originalJobId = jobs.List().Single().JobId;
        Assert.That(retries.Select(result => result.Value?.JobId), Is.All.EqualTo(originalJobId));
        Assert.That(retries.Select(result => result.Value?.Status), Is.All.EqualTo(AgentAiJobStatus.Running));

        backend.Gate.SetResult();
        AgentAiJobSnapshot? completed = (await tools.GenerateImage("a lighthouse", waitSeconds: 10, requestKey: "original")).Value;
        AgentAiJobSnapshot? regenerated = (await tools.GenerateImage("a lighthouse", waitSeconds: 10, requestKey: "another")).Value;

        Assert.Multiple(() =>
        {
            Assert.That(completed?.JobId, Is.EqualTo(originalJobId));
            Assert.That(completed?.Status, Is.EqualTo(AgentAiJobStatus.Succeeded));
            Assert.That(regenerated?.Status, Is.EqualTo(AgentAiJobStatus.Succeeded));
            Assert.That(regenerated?.JobId, Is.Not.EqualTo(originalJobId));
            Assert.That(backend.Requests, Has.Count.EqualTo(2));
            Assert.That(backend.Requests.Select(request => request.RequestKeySeed).Distinct().ToArray(), Has.Length.EqualTo(2));
        });

        using var restartedJobs = new AgentAiJobManager();
        var restartedTools = CreateTools(TestShell.Editor, restartedJobs, backend);
        await restartedTools.GenerateImage("a lighthouse", waitSeconds: 10, requestKey: "original");
        Assert.That(backend.Requests[2].RequestKeySeed, Is.EqualTo(backend.Requests[0].RequestKeySeed),
            "the service key can be rebuilt even after the original job manager is gone");
    }

    [AvaloniaTest]
    public async Task AGeneratedPictureIsSavedAndItsPathReturned()
    {
        (_, Scene scene, _) = await TestShell.OpenNewSceneAsync("agent-ai-image");
        var backend = new FakeBackend { Result = WritePng("result.png") };
        using var jobs = new AgentAiJobManager();
        var tools = CreateTools(TestShell.Editor, jobs, backend);

        ToolResult<AgentAiJobSnapshot> result = await tools.GenerateImage("a lighthouse at dusk", waitSeconds: 10);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        AgentAiJobSnapshot job = result.Value!;
        var request = (AiImageGenerationNodeRequest)backend.Requests.Single();
        Assert.Multiple(() =>
        {
            Assert.That(job.Status, Is.EqualTo(AgentAiJobStatus.Succeeded));
            Assert.That(job.Output?.OutputPath, Is.EqualTo(backend.Result));
            Assert.That(job.Output?.MediaKind, Is.EqualTo("image"));
            Assert.That(job.NextStep, Does.Contain("apply_edit"));
            Assert.That(request.Prompt, Is.EqualTo("a lighthouse at dusk"));
            Assert.That(request.AspectRatio, Is.EqualTo("4:3"), "the ratio nearest the 640x480 scene");
            Assert.That(backend.Scenes.Single(), Is.SameAs(scene));
        });
    }

    // The job keeps the project it saves its result for busy, by that project's file, even when the user switches
    // to another project while it is prepared.
    [AvaloniaTest]
    public async Task AJobKeepsTheProjectOfItsSceneBusyWhenAnotherProjectBecomesActive()
    {
        await TestReset.ResetShellAsync();
        try
        {
            (Project first, _, _) = await TestShell.OpenNewSceneAsync("agent-ai-own-project");
            string second = Path.Combine(TestShell.NewWorkspace("agent-ai-other-project"), "other.bep");
            ProjectOperations.Save(ProjectOperations.CreateProject(new ProjectCreateOptions(
                second, 640, 360, new Rational(30), TimeSpan.FromSeconds(2))));
            var backend = new FakeBackend
            {
                Result = WritePng("result.png"),
                Gate = new TaskCompletionSource(),
                BeforeGetModelsAsync = async _ =>
                    await Dispatcher.UIThread.InvokeAsync(() => TestShell.Project.OpenProject(second)),
            };
            using var jobs = new AgentAiJobManager(AgentAiJobManager.ActivityOf(TestShell.Editor));
            var tools = CreateTools(TestShell.Editor, jobs, backend);

            ToolResult<AgentAiJobSnapshot> started = await tools.GenerateImage("a lighthouse", waitSeconds: 0);

            SessionActivityTracker own = TestShell.Editor.WorkspaceFor(first).Activity;
            SessionActivityTracker active = TestShell.Editor.ActiveWorkspace.Value.Activity;
            Assert.Multiple(() =>
            {
                Assert.That(started.IsSuccess, Is.True, started.Error?.Message);
                Assert.That(TestShell.Project.CurrentProject.Value!.Uri!.LocalPath, Is.EqualTo(second));
                Assert.That(own.CountOf(SessionActivityKind.AgentAiJob), Is.EqualTo(1));
                Assert.That(active.CountOf(SessionActivityKind.AgentAiJob), Is.Zero);
            });

            backend.Gate.SetResult();
            await jobs.WaitAsync(started.Value!.JobId, TimeSpan.FromSeconds(10), CancellationToken.None);
            await HeadlessTestHelpers.WaitUntilAsync(() => !own.HasActiveLeases, TimeSpan.FromSeconds(10));
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task ALongJobIsReadBackByIdAndCanBeCancelled()
    {
        await TestShell.OpenNewSceneAsync("agent-ai-video");
        var backend = new FakeBackend { Result = WriteFile("clip.mp4"), Gate = new TaskCompletionSource() };
        using var jobs = new AgentAiJobManager();
        var tools = CreateTools(TestShell.Editor, jobs, backend);

        AgentAiJobSnapshot running = (await tools.GenerateVideo("waves", waitSeconds: 0)).Value!;
        backend.Gate.SetResult();
        AgentAiJobSnapshot finished = (await tools.ReadAiJob(running.JobId, waitSeconds: 10)).Value!;

        backend.Gate = new TaskCompletionSource();
        AgentAiJobSnapshot second = (await tools.GenerateVideo("rain", waitSeconds: 0)).Value!;
        // A job whose call was cancelled before the jobId came back is still found here.
        IReadOnlyList<AgentAiJobSnapshot> listed = tools.ListAiJobs().Value!.Jobs;
        tools.CancelAiJob(second.JobId);
        AgentAiJobSnapshot cancelled = (await tools.ReadAiJob(second.JobId, waitSeconds: 10)).Value!;

        Assert.Multiple(() =>
        {
            Assert.That(running.Status, Is.EqualTo(AgentAiJobStatus.Running));
            Assert.That(running.NextStep, Does.Contain("read_ai_job"));
            Assert.That(finished.Status, Is.EqualTo(AgentAiJobStatus.Succeeded));
            Assert.That(finished.Output?.MediaKind, Is.EqualTo("video"));
            Assert.That(cancelled.Status, Is.EqualTo(AgentAiJobStatus.Cancelled));
            Assert.That(listed.Select(job => job.JobId), Is.EqualTo(new[] { second.JobId, running.JobId }), "newest first");
            Assert.That(listed[0].Status, Is.EqualTo(AgentAiJobStatus.Running));
        });
    }

    [AvaloniaTest]
    public async Task ATranscriptIsReturnedWithTheJob()
    {
        await TestShell.OpenNewSceneAsync("agent-ai-transcribe");
        var backend = new FakeBackend();
        // The default model is not open to this account, so the one it can use is sent.
        backend.Models["audio.transcribe"] =
        [
            new GenerativeModelInfo("default", "Default", IsDefault: true, IsAvailable: false, Image: null),
            new GenerativeModelInfo("usable", "Usable", IsDefault: false, IsAvailable: true, Image: null),
        ];
        using var jobs = new AgentAiJobManager();
        var tools = CreateTools(TestShell.Editor, jobs, backend);

        ToolResult<AgentAiJobSnapshot> result = await tools.TranscribeAudio(WriteFile("voice.wav"), language: "ja", waitSeconds: 10);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.Multiple(() =>
        {
            Assert.That(result.Value!.Output?.Transcript?.Segments.Single().Text, Is.EqualTo("こんにちは"));
            Assert.That(backend.TranscribedModels.Single(), Is.EqualTo("usable"));
            Assert.That(result.Value!.Output?.ModelId, Is.EqualTo("usable"));
        });
    }

    [AvaloniaTest]
    public async Task BadArgumentsAreTheCallsErrorsAndCostNothing()
    {
        await TestShell.OpenNewSceneAsync("agent-ai-errors");
        var backend = new FakeBackend();
        using var jobs = new AgentAiJobManager();
        var tools = CreateTools(TestShell.Editor, jobs, backend);

        ToolResult<AgentAiJobSnapshot> unknownTask = await tools.EditImage(WritePng("a.png"), "sharpen");
        ToolResult<AgentAiJobSnapshot> missingFile = await tools.EditImage(Path.Combine(_directory, "missing.png"), "upscale");
        ToolResult<AgentAiJobSnapshot> noPrompt = await tools.EditImage(WritePng("b.png"), "restyle");
        ToolResult<AgentAiJobSnapshot> unknownJob = await tools.ReadAiJob("nope", waitSeconds: 0);
        ToolResult<AgentAiJobSnapshot> negativeWait = await tools.GenerateImage("a cat", waitSeconds: -1);
        ToolResult<AgentAiJobSnapshot> longWait = await tools.ReadAiJob("nope", waitSeconds: 111);
        ToolResult<AgentAiJobSnapshot> oddOutpaint = await tools.EditImage(WritePng("c.png"), "outpaint", "more sky", outpaintExpansionPercent: 30);
        string[] fiveReferences = [.. Enumerable.Range(0, 5).Select(index => WritePng($"reference-{index}.png"))];
        ToolResult<AgentAiJobSnapshot> tooManyReferences = await tools.GenerateImage("a cat", referenceImagePaths: fiveReferences);
        string huge = Path.Combine(_directory, "huge.png");
        using (var bitmap = new Bitmap(8_193, 1))
            Assert.That(bitmap.Save(huge, EncodedImageFormat.Png), Is.True);
        ToolResult<AgentAiJobSnapshot> hugePicture = await tools.EditImage(huge, "upscale");
        string wide = Path.Combine(_directory, "wide.png");
        using (var bitmap = new Bitmap(8_000, 10))
            Assert.That(bitmap.Save(wide, EncodedImageFormat.Png), Is.True);
        // Within the limits itself, but 9600 pixels wide once outpainted by 10%.
        ToolResult<AgentAiJobSnapshot> wideOutpaint = await tools.EditImage(wide, "outpaint", "more sky", outpaintExpansionPercent: 10);
        // The executor puts about 95 characters in front of an outpaint's prompt.
        ToolResult<AgentAiJobSnapshot> outpaintPrompt = await tools.EditImage(WritePng("d.png"), "outpaint", new string('a', 3_950));
        ToolResult<AgentAiJobSnapshot> badLanguage = await tools.TranscribeAudio(WriteFile("speech.wav"), language: "english");
        // A noisy JPEG well under the 20 MB upload limit whose widened canvas is far over it as PNG.
        string noisy = Path.Combine(_directory, "noisy.jpg");
        using (var noise = new SKBitmap(3_000, 3_000, SKColorType.Rgba8888, SKAlphaType.Opaque))
        {
            new Random(1).NextBytes(noise.GetPixelSpan());
            using SKData jpeg = noise.Encode(SKEncodedImageFormat.Jpeg, 80);
            File.WriteAllBytes(noisy, jpeg.ToArray());
        }
        ToolResult<AgentAiJobSnapshot> noisyOutpaint = await tools.EditImage(noisy, "outpaint", "more sky", outpaintExpansionPercent: 10);
        ToolResult<ListAiModelsResponse> typo = await tools.ListAiModels("image.generat");
        ToolResult<ListAiModelsResponse> blank = await tools.ListAiModels(" ");
        backend.Models["image.generate"] = [SquareModel];
        ToolResult<AgentAiJobSnapshot> unknownModel = await tools.GenerateImage("a cat", model: "nope");
        backend.Models["image.generate"] = [SquareModel with { IsAvailable = false }];
        ToolResult<AgentAiJobSnapshot> noUsableModel = await tools.GenerateImage("a cat");
        ToolResult<AgentAiJobSnapshot> promptOnUpscale = await tools.EditImage(WritePng("p.png"), "upscale", "sharper edges");
        ToolResult<AgentAiJobSnapshot> percentOnRestyle = await tools.EditImage(WritePng("q.png"), "restyle", "watercolor", outpaintExpansionPercent: 50);
        backend.Models.Clear();
        ToolResult<AgentAiJobSnapshot> negativeSeed = await tools.GenerateImage("a cat", seed: -1);
        // With no model to check against, the lists the AI dialog offers stand in.
        ToolResult<AgentAiJobSnapshot> oddRatio = await tools.GenerateImage("a cat", aspectRatio: "17:3");
        ToolResult<AgentAiJobSnapshot> oddBackground = await tools.GenerateImage("a cat", background: "blurred");
        // With no catalog, the executor cannot confirm a named model and refuses it.
        ToolResult<AgentAiJobSnapshot> unconfirmedModel = await tools.GenerateImage("a cat", model: "anything");
        // The executor checks against the fallback lists, which offer 4, 6 and 8 seconds.
        ToolResult<AgentAiJobSnapshot> fallbackDuration = await tools.GenerateVideo("a cat", durationSeconds: 7);
        ToolResult<AgentAiJobSnapshot> editDuration = await tools.EditVideo(WriteFile("e.mp4"), "rain", mode: "edit", durationSeconds: 6);
        ToolResult<AgentAiJobSnapshot> corruptReference = await tools.GenerateImage("a cat", referenceImagePaths: [WriteFile("bad.png")]);
        backend.Catalog = new AiModelCatalog(
            [],
            imageReferenceLimits: [KeyValuePair.Create(AiOperations.ImageGeneration, new AiImageReferenceLimits(10))]);
        ToolResult<AgentAiJobSnapshot> overBudget = await tools.GenerateImage("a cat", referenceImagePaths: [WritePng("budget.png")]);

        Assert.Multiple(() =>
        {
            Assert.That(unknownTask.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(missingFile.Error?.Code, Is.EqualTo(ErrorCode.MediaNotFound));
            Assert.That(noPrompt.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(unknownJob.Error?.Code, Is.EqualTo(ErrorCode.AiJobNotFound));
            Assert.That(negativeWait.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(longWait.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(oddOutpaint.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(tooManyReferences.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(hugePicture.Error?.Code, Is.EqualTo(ErrorCode.MediaUnsupported), "checked before it is decoded");
            Assert.That(wideOutpaint.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(outpaintPrompt.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(badLanguage.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(noisyOutpaint.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected), "measured on the widened canvas the executor would send");
            Assert.That(noisyOutpaint.Error?.Target, Is.EqualTo("outpaintExpansionPercent"));
            Assert.That(backend.TranscribedPaths, Is.Empty);
            Assert.That(typo.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(blank.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(unknownModel.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(noUsableModel.Error?.Code, Is.EqualTo(ErrorCode.AiUnavailable));
            Assert.That(promptOnUpscale.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(percentOnRestyle.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(negativeSeed.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(oddRatio.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(oddBackground.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(unconfirmedModel.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(fallbackDuration.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(editDuration.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(corruptReference.Error?.Code, Is.EqualTo(ErrorCode.MediaUnsupported));
            Assert.That(corruptReference.Error?.Target, Is.EqualTo("referenceImagePaths[0]"), "errors name the tool argument");
            Assert.That(hugePicture.Error?.Target, Is.EqualTo("sourcePath"));
            Assert.That(overBudget.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected), "the references come to more than the catalog's budget");
            Assert.That(backend.Requests, Is.Empty);
        });
    }

    [AvaloniaTest]
    public async Task EditImageAsksForAPromptWhereTheCatalogSays()
    {
        await TestShell.OpenNewSceneAsync("agent-ai-edit-prompt");
        var backend = new FakeBackend
        {
            Result = WritePng("result.png"),
            Catalog = new AiModelCatalog([])
            {
                PromptRequirements = ImmutableDictionary<AiOperationId, bool>.Empty
                    .Add(new AiOperationId("image.edit.upscale"), true)
                    .Add(new AiOperationId("image.edit.restyle"), false),
            },
        };
        using var jobs = new AgentAiJobManager();
        var tools = CreateTools(TestShell.Editor, jobs, backend);

        ToolResult<AgentAiJobSnapshot> upscale = await tools.EditImage(WritePng("a.png"), "upscale", "sharper edges", waitSeconds: 10);
        ToolResult<AgentAiJobSnapshot> bareUpscale = await tools.EditImage(WritePng("b.png"), "upscale");
        ToolResult<AgentAiJobSnapshot> restyle = await tools.EditImage(WritePng("c.png"), "restyle", "watercolor");

        Assert.Multiple(() =>
        {
            Assert.That(upscale.IsSuccess, Is.True, upscale.Error?.Message);
            Assert.That(backend.Requests.OfType<AiImageEditNodeRequest>().Single().Prompt, Is.EqualTo("sharper edges"));
            Assert.That(bareUpscale.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(restyle.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected), "a prompt the task does not take is refused");
        });
    }

    [AvaloniaTest]
    public async Task OmittedSettingsAreChosenFromTheModelsOwnChoices()
    {
        await TestShell.OpenNewSceneAsync("agent-ai-model-choices");
        var backend = new FakeBackend { Result = WritePng("result.png") };
        backend.Models["image.generate"] = [SquareModel];
        backend.Models["video.generate"] = [PortraitModel];
        using var jobs = new AgentAiJobManager();
        var tools = CreateTools(TestShell.Editor, jobs, backend);

        ToolResult<AgentAiJobSnapshot> image = await tools.GenerateImage("a cat", waitSeconds: 10);
        ToolResult<AgentAiJobSnapshot> video = await tools.GenerateVideo("a cat", waitSeconds: 10);
        ToolResult<AgentAiJobSnapshot> sound = await tools.GenerateVideo("a cat", generateAudio: true, waitSeconds: 0);

        Assert.That(image.IsSuccess, Is.True, image.Error?.Message);
        Assert.That(video.IsSuccess, Is.True, video.Error?.Message);
        var imageRequest = backend.Requests.OfType<AiImageGenerationNodeRequest>().Single();
        var videoRequest = backend.Requests.OfType<AiVideoGenerationNodeRequest>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(imageRequest.AspectRatio, Is.EqualTo("1:1"), "the only ratio the model offers, not the 4:3 nearest the scene");
            Assert.That(imageRequest.Background, Is.EqualTo("opaque"));
            Assert.That(videoRequest.DurationSeconds, Is.EqualTo(5));
            Assert.That(videoRequest.Resolution, Is.EqualTo("480p"), "the smallest that covers the 480-line scene");
            Assert.That(videoRequest.AspectRatio, Is.EqualTo("9:16"));
            Assert.That(sound.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected), "a silent clip is not paid for");
            Assert.That(backend.Requests, Has.Count.EqualTo(2));
        });
    }

    [AvaloniaTest]
    public async Task ExplicitSettingsTheModelDoesNotTakeAreRefusedBeforeAJobStarts()
    {
        await TestShell.OpenNewSceneAsync("agent-ai-explicit");
        var backend = new FakeBackend();
        backend.Models["image.generate"] = [SquareModel];
        backend.Models["video.generate"] = [PortraitModel];
        backend.Models["video.extend"] = [PortraitModel];
        backend.Models["audio.transcribe"] = [new GenerativeModelInfo("whisper", "Whisper", IsDefault: true, IsAvailable: true, Image: null)];
        using var jobs = new AgentAiJobManager();
        var tools = CreateTools(TestShell.Editor, jobs, backend);
        var decoder = new StubVideoDecoder();
        TestShell.Decoders.Register(decoder);
        try
        {
            ToolResult<AgentAiJobSnapshot>[] refused =
            [
                await tools.GenerateImage("a cat", aspectRatio: "16:9"),
                await tools.GenerateImage("a cat", background: "transparent"),
                await tools.GenerateVideo("a cat", resolution: "1080p"),
                await tools.GenerateVideo("a cat", durationSeconds: 6),
                await tools.GenerateVideo("a cat", aspectRatio: "16:9"),
                await tools.EditVideo(WriteFile("clip.mp4"), "more", mode: "extend", durationSeconds: 6),
                await tools.TranscribeAudio(WriteFile("voice.wav"), model: "nope"),
                await tools.GenerateImage("a cat", seed: 7),
                await tools.GenerateVideo("a cat", seed: 7),
                await tools.GenerateImage(new string('a', 4_001)),
            ];

            Assert.Multiple(() =>
            {
                foreach (ToolResult<AgentAiJobSnapshot> result in refused)
                    Assert.That(result.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected), result.Error?.Message);
                Assert.That(backend.Requests, Is.Empty);
                Assert.That(backend.TranscribedPaths, Is.Empty);
            });
        }
        finally
        {
            TestShell.Decoders.Unregister(decoder);
        }
    }

    [AvaloniaTest]
    public async Task ARefusalNamesTheArgumentAndWhereToLookUpWhatTheModelTakes()
    {
        await TestShell.OpenNewSceneAsync("agent-ai-refusal-target");
        var backend = new FakeBackend();
        backend.Models["image.generate"] = [SquareModel];
        backend.Models["video.generate"] = [PortraitModel];
        using var jobs = new AgentAiJobManager();
        var tools = CreateTools(TestShell.Editor, jobs, backend);

        ToolError? ratio = (await tools.GenerateImage("a cat", aspectRatio: "16:9")).Error;
        ToolError? background = (await tools.GenerateImage("a cat", background: "transparent")).Error;
        ToolError? prompt = (await tools.GenerateImage(new string('a', 4_001))).Error;
        ToolError? resolution = (await tools.GenerateVideo("a cat", resolution: "1080p")).Error;
        ToolError? duration = (await tools.GenerateVideo("a cat", durationSeconds: 6)).Error;

        Assert.Multiple(() =>
        {
            Assert.That(ratio?.Target, Is.EqualTo("aspectRatio"));
            Assert.That(ratio?.Hint, Does.Contain("list_ai_models(\"image.generate\")"));
            Assert.That(background?.Target, Is.EqualTo("background"));
            Assert.That(prompt?.Target, Is.EqualTo("prompt"));
            Assert.That(resolution?.Target, Is.EqualTo("resolution"));
            Assert.That(resolution?.Hint, Does.Contain("list_ai_models(\"video.generate\")"));
            Assert.That(duration?.Target, Is.EqualTo("durationSeconds"));
        });
    }

    // The tools hold no copy of the executor's rules, so one they have never heard of reaches the call too.
    [AvaloniaTest]
    public async Task WhatTheExecutorWouldRefuseIsTheCallsErrorAndStartsNoJob()
    {
        await TestShell.OpenNewSceneAsync("agent-ai-executor-refusal");
        var backend = new FakeBackend
        {
            Result = WritePng("result.png"),
            Refusal = new GenerativeRefusal("Not this one.", nameof(AiImageGenerationNodeRequest.Background)),
        };
        using var jobs = new AgentAiJobManager();
        var tools = CreateTools(TestShell.Editor, jobs, backend);

        ToolResult<AgentAiJobSnapshot> refused = await tools.GenerateImage("a cat", waitSeconds: 10);

        Assert.Multiple(() =>
        {
            Assert.That(refused.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(refused.Error?.Message, Is.EqualTo("Not this one."));
            Assert.That(refused.Error?.Target, Is.EqualTo("background"));
            Assert.That(backend.Requests, Is.Empty);
            Assert.That(tools.ListAiJobs().Value!.Jobs, Is.Empty);
        });
    }

    [AvaloniaTest]
    public async Task AModelsListShowsTheCapabilitiesOfTheOperationAsked()
    {
        await TestReset.ResetShellAsync();
        var backend = new FakeBackend();
        // The catalog gives video models image capabilities too, with the unrestricted seed.
        backend.Models["video.generate"] =
        [
            PortraitModel with
            {
                Image = new GenerativeImageCapabilities(null, null, SupportsSeed: true, MaxReferenceImages: 4),
                Video = PortraitModel.Video! with { SupportsPromptToVideo = false },
            },
        ];
        using var jobs = new AgentAiJobManager();
        var tools = CreateTools(TestShell.Editor, jobs, backend);

        AiModelSummary summary = (await tools.ListAiModels("video.generate")).Value!.Models.Single();

        Assert.Multiple(() =>
        {
            Assert.That(summary.SupportsSeed, Is.False);
            Assert.That(summary.AspectRatios, Is.EqualTo(new[] { "9:16" }));
            Assert.That(summary.MaxReferenceImages, Is.Null);
            Assert.That(summary.DurationsSeconds, Is.EqualTo(new[] { 5, 10 }));
            Assert.That(summary.SupportsPromptToVideo, Is.False, "generate_video needs a first frame for it");
        });
    }

    [AvaloniaTest]
    public async Task ConcurrentPreparationCanRecoverWhenTheOriginalJobAlreadyReadTheSource()
    {
        await TestShell.OpenNewSceneAsync("agent-ai-retry-source");
        var backend = new FakeBackend { Result = WritePng("result.png") };
        using var jobs = new AgentAiJobManager();
        var tools = CreateTools(TestShell.Editor, jobs, backend);
        string source = WritePng("input.png");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        backend.BeforeGetModelsAsync = async token =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.SetResult();
                await resume.Task.WaitAsync(token);
            }
        };

        var delayed = tools.EditImage(source, "remove_background", waitSeconds: 10, requestKey: "same").AsTask();
        ToolResult<AgentAiJobSnapshot> first;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            first = await tools.EditImage(source, "remove_background", waitSeconds: 10, requestKey: "same");
            File.Delete(source);
        }
        finally
        {
            resume.TrySetResult();
        }

        ToolResult<AgentAiJobSnapshot> replay = await delayed;
        Assert.Multiple(() =>
        {
            Assert.That(first.Value?.Status, Is.EqualTo(AgentAiJobStatus.Succeeded), first.Error?.Message);
            Assert.That(replay.Value?.JobId, Is.EqualTo(first.Value?.JobId), replay.Error?.Message);
            Assert.That(backend.Requests, Has.Count.EqualTo(1));
        });
    }

    [AvaloniaTest]
    public async Task AClipIsOpenedBeforeItsEditIsPaidFor()
    {
        await TestShell.OpenNewSceneAsync("agent-ai-edit-video");
        var backend = new FakeBackend { Result = WriteFile("result.mp4") };
        using var jobs = new AgentAiJobManager();
        var tools = CreateTools(TestShell.Editor, jobs, backend);
        var decoder = new StubVideoDecoder();
        TestShell.Decoders.Register(decoder);
        backend.VideoDurationReader = path =>
        {
            using var reader = MediaReader.Open(path, new MediaOptions(MediaMode.Video), TestShell.Decoders);
            return reader.VideoInfo.Duration.ToDouble();
        };
        try
        {
            ToolResult<AgentAiJobSnapshot> broken = await tools.EditVideo(WriteFile("broken.webm"), "rain");
            string clip = WriteFile("clip.mp4");
            ToolResult<AgentAiJobSnapshot> edited = await tools.EditVideo(clip, "rain", waitSeconds: 10, requestKey: "edit");
            ToolResult<AgentAiJobSnapshot> invalidMode = await tools.EditVideo(clip, "rain", mode: "replace", requestKey: "edit");
            // The stub clip lasts six seconds.
            backend.Models["video.edit"] = [PortraitModel with { Video = PortraitModel.Video! with { MaxSourceVideoSeconds = 5 } }];
            ToolResult<AgentAiJobSnapshot> tooLong = await tools.EditVideo(WriteFile("long.mp4"), "rain");

            Assert.Multiple(() =>
            {
                Assert.That(broken.Error?.Code, Is.EqualTo(ErrorCode.MediaUnsupported));
                Assert.That(broken.Error?.Message, Is.EqualTo(Strings.AiVideoInputUnavailable), "the executor's refusal, not a second probe");
                Assert.That(broken.Error?.Target, Is.EqualTo("sourcePath"));
                Assert.That(tooLong.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
                Assert.That(invalidMode.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
                Assert.That(invalidMode.Error?.Target, Is.EqualTo("mode"));
                Assert.That(edited.IsSuccess, Is.True, edited.Error?.Message);
                Assert.That(((AiVideoEditNodeRequest)backend.Requests.Single()).SourceVideo.Name, Is.EqualTo("source.mp4"));
                Assert.That(decoder.OpenedPaths.Select(Path.GetFileName), Has.None.EqualTo("clip.mp4"), "the bytes read are probed, not the file again");
            });
        }
        finally
        {
            TestShell.Decoders.Unregister(decoder);
        }
    }

    [AvaloniaTest]
    public async Task AnAccountWhosePlanCannotBeReadLeavesTheModelToTheService()
    {
        await TestShell.OpenNewSceneAsync("agent-ai-plan-unknown");
        // Without the plan the catalog marks every model unavailable; that is not a refusal.
        var backend = new FakeBackend { Result = WritePng("result.png"), KnowsModelAvailability = false };
        backend.Models["image.generate"] = [SquareModel with { IsAvailable = false }];
        using var jobs = new AgentAiJobManager();
        var tools = CreateTools(TestShell.Editor, jobs, backend);

        backend.Models["audio.transcribe"] = [new GenerativeModelInfo("whisper", "Whisper", IsDefault: true, IsAvailable: false, Image: null)];

        ToolResult<AgentAiJobSnapshot> result = await tools.GenerateImage("a cat", aspectRatio: "1:1", waitSeconds: 10);
        // Transcription sends the id itself, so the service decides on a named model too.
        ToolResult<AgentAiJobSnapshot> transcript = await tools.TranscribeAudio(WriteFile("voice.wav"), model: "whisper", waitSeconds: 10);
        // The executor refuses a model the catalog marks unavailable, so a named one is refused here.
        ToolResult<AgentAiJobSnapshot> named = await tools.GenerateImage("a cat", model: "square");

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(transcript.IsSuccess, Is.True, transcript.Error?.Message);
        Assert.Multiple(() =>
        {
            Assert.That(backend.Requests.Single().ModelId, Is.Null, "the service picks the model");
            Assert.That(backend.TranscribedModels.Single(), Is.EqualTo("whisper"));
            Assert.That(named.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
        });
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task IdentityChangeDuringPreparationDoesNotQueueAnAiJob(bool transcription)
    {
        await TestShell.OpenNewSceneAsync("agent-ai-account");
        using var identity = new ReactivePropertySlim<AiAuthenticatedRequestIdentity?>(new("account-a", User: null));
        using var recovery = new AiRequestRecoveryContext(
            new FileAiRequestKeyMap(_directory), () => identity.Value, identity);
        var backend = new FakeBackend { RecoveryContext = recovery };
        void ChangeAccount()
        {
            Assert.That(AiAuthenticatedRequestScope.Identity?.AccountId, Is.EqualTo("account-a"));
            identity.Value = new("account-b", User: null);
        }
        if (transcription)
            backend.OnGetModels = ChangeAccount;
        else
            backend.OnValidate = ChangeAccount;
        using var jobs = new AgentAiJobManager();
        var tools = CreateTools(TestShell.Editor, jobs, backend);

        ToolResult<AgentAiJobSnapshot> result = transcription
            ? await tools.TranscribeAudio(WriteFile("voice.wav"), waitSeconds: 0)
            : await tools.GenerateImage("a cat", waitSeconds: 0);

        Assert.Multiple(() =>
        {
            Assert.That(result.Error?.Code, Is.EqualTo(ErrorCode.AiUnavailable));
            Assert.That(jobs.List(), Is.Empty);
            Assert.That(backend.Requests, Is.Empty);
            Assert.That(backend.TranscribedPaths, Is.Empty);
        });
    }

    [AvaloniaTest]
    public async Task AccountChangesStillFailTheJobAfterTheStartingToolReturns()
    {
        await TestShell.OpenNewSceneAsync("agent-ai-account-background");
        using var identity = new ReactivePropertySlim<AiAuthenticatedRequestIdentity?>(new("account-a", User: null));
        using var recovery = new AiRequestRecoveryContext(
            new FileAiRequestKeyMap(_directory), () => identity.Value, identity);
        var backend = new FakeBackend
        {
            RecoveryContext = recovery,
            Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        using var jobs = new AgentAiJobManager();
        var tools = CreateTools(TestShell.Editor, jobs, backend);
        AgentAiJobSnapshot queued = (await tools.GenerateImage("a cat", waitSeconds: 0)).Value!;

        identity.Value = null;

        AgentAiJobSnapshot? finished = await jobs.WaitAsync(queued.JobId, TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(finished?.Status, Is.EqualTo(AgentAiJobStatus.Failed));
            Assert.That(finished?.ErrorCode, Is.EqualTo(ErrorCode.AiUnavailable));
        });
    }

    [AvaloniaTest]
    [TestCase(false, AgentAiJobStatus.Succeeded, null)]
    [TestCase(true, AgentAiJobStatus.Failed, ErrorCode.AiUnavailable)]
    public async Task ACompletedJobPublishesOnlyWhileItsStartingAccountIsCurrent(
        bool changeAccount, AgentAiJobStatus expectedStatus, string? expectedError)
    {
        await TestShell.OpenNewSceneAsync("agent-ai-account-completion");
        using var identity = new ReactivePropertySlim<AiAuthenticatedRequestIdentity?>(new("account-a", User: null));
        using var recovery = new AiRequestRecoveryContext(
            new FileAiRequestKeyMap(_directory), () => identity.Value, identity);
        var backend = new FakeBackend { RecoveryContext = recovery, Result = WritePng("result.png") };
        backend.BeforeReturningResult = () =>
        {
            if (changeAccount)
                identity.Value = new("account-b", User: null);
        };
        using var jobs = new AgentAiJobManager();
        var tools = CreateTools(TestShell.Editor, jobs, backend);

        AgentAiJobSnapshot finished = (await tools.GenerateImage("a cat", waitSeconds: 5)).Value!;

        Assert.Multiple(() =>
        {
            Assert.That(finished.Status, Is.EqualTo(expectedStatus));
            Assert.That(finished.ErrorCode, Is.EqualTo(expectedError));
            Assert.That(finished.Output?.OutputPath, Is.EqualTo(changeAccount ? null : backend.Result));
        });
    }

    [AvaloniaTest]
    public async Task AnAccountOutOfCreditsIsUnavailableNotAFailedGeneration()
    {
        await TestShell.OpenNewSceneAsync("agent-ai-credits");
        var backend = new FakeBackend
        {
            Failure = new GenerativeExecutionException("Out of credits.", new AiUsageLimitExceededException()),
        };
        using var jobs = new AgentAiJobManager();
        var tools = CreateTools(TestShell.Editor, jobs, backend);

        AgentAiJobSnapshot noCredits = (await tools.GenerateImage("a cat", waitSeconds: 10)).Value!;
        backend.Failure = new GenerativeExecutionException("The provider failed.", new AiProviderErrorException());
        AgentAiJobSnapshot providerError = (await tools.GenerateImage("a cat", waitSeconds: 10)).Value!;

        Assert.Multiple(() =>
        {
            Assert.That(noCredits.Status, Is.EqualTo(AgentAiJobStatus.Failed));
            Assert.That(noCredits.ErrorCode, Is.EqualTo(ErrorCode.AiUnavailable), "retrying will not help");
            Assert.That(providerError.ErrorCode, Is.EqualTo(ErrorCode.AiGenerationFailed));
        });
    }

    [Test]
    public async Task AFileThatCannotBeDecodedIsUnsupportedMediaNotAFailedGeneration()
    {
        using var recovery = AiRetryTestContext.CreateForm();
        var backend = new AgentHostAiBackend(recovery, null!, null!, null!, () => null!, _ => null!, null!, new DecoderRegistry(new()), null!);
        string path = WriteFile("noise.wav");

        AgentAiException? error = await Assert.ThrowsAsync<AgentAiException>(
            () => backend.TranscribeAsync(path, null, null, new Progress<string>(), CancellationToken.None));

        Assert.That(error?.Code, Is.EqualTo(ErrorCode.MediaUnsupported));
    }

    [AvaloniaTest]
    public async Task AnInputIsReadFromAnyAbsolutePathButARelativePathIsRefused()
    {
        await TestShell.OpenNewSceneAsync("agent-ai-paths");
        string outside = Path.Combine(Path.GetTempPath(), "beutl-agent-ai-outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        try
        {
            string picture = Path.Combine(outside, "picture.png");
            using (var bitmap = new Bitmap(4, 4))
                Assert.That(bitmap.Save(picture, EncodedImageFormat.Png), Is.True);
            WritePng("relative.png");

            var backend = new FakeBackend { Result = WritePng("result.png") };
            using var jobs = new AgentAiJobManager();
            var tools = CreateTools(TestShell.Editor, jobs, backend);

            // The editor's working directory is not one the agent chose, so nothing resolves a bare name.
            ToolResult<AgentAiJobSnapshot> relative = await tools.EditImage("relative.png", "upscale", waitSeconds: 0);
            ToolResult<AgentAiJobSnapshot> transcript = await tools.TranscribeAudio("relative.png", waitSeconds: 0);
            ToolResult<AgentAiJobSnapshot> missing = await tools.EditImage(Path.Combine(outside, "missing.png"), "upscale", waitSeconds: 0);

            Assert.Multiple(() =>
            {
                Assert.That(relative.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
                Assert.That(relative.Error?.Target, Is.EqualTo("sourcePath"));
                Assert.That(transcript.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
                Assert.That(missing.Error?.Code, Is.EqualTo(ErrorCode.MediaNotFound));
                Assert.That(backend.Requests, Is.Empty);
                Assert.That(backend.TranscribedPaths, Is.Empty);
            });

            ToolResult<AgentAiJobSnapshot> edited = await tools.EditImage(picture, "upscale", waitSeconds: 10);

            Assert.Multiple(() =>
            {
                Assert.That(edited.IsSuccess, Is.True, edited.Error?.Message);
                Assert.That(backend.Requests, Has.Count.EqualTo(1));
            });
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    // The generation tools take sceneId like the scene tools: the result is saved for the scene the call
    // names and shaped by its frame, whichever tab is selected. Only a call without sceneId uses the
    // selected tab's scene.
    [AvaloniaTest]
    public async Task AGenerationIsSavedForTheSceneItsSceneIdNames()
    {
        await TestReset.ResetShellAsync();
        string workspace = Path.Combine(BeutlHomeIsolation.CurrentHome!, "agent-ai-scene-target");
        Directory.CreateDirectory(workspace);
        Project project = (await TestShell.Project.CreateProject(640, 360, new Rational(30), 44100, "agent-ai-scene-target", workspace))!;
        Scene landscape = project.Items.OfType<Scene>().Single();
        Scene portrait = ProjectOperations.AddScene(project, new SceneCreateOptions(
            360, 640, TimeSpan.Zero, TimeSpan.FromSeconds(5), "Portrait"));
        ProjectOperations.Save(project);
        TestShell.Editor.ActivateTabItem(landscape);
        HeadlessTestHelpers.Settle();
        // As the real executor does, the result is kept in the scene's resources/ai folder.
        var backend = new FakeBackend { ResultForScene = scene => WritePngIn(AiResultImporter.GetResourceDirectory(scene)) };
        var endpoint = new AgentHostEndpoint(
            TestShell.Project,
            TestShell.Editor,
            backend,
            AvailablePort(),
            "test-token",
            registryDirectory: _directory);
        try
        {
            await endpoint.StartAsync();
            await using McpClient client = await ConnectAsync(endpoint);

            JsonObject targeted = Success(await client.CallToolAsync(
                "generate_image",
                new Dictionary<string, object?>
                {
                    ["prompt"] = "a lighthouse",
                    ["waitSeconds"] = 10,
                    ["sceneId"] = portrait.Id.Value.ToString(),
                }));
            JsonObject selected = Success(await client.CallToolAsync(
                "generate_image",
                new Dictionary<string, object?> { ["prompt"] = "a harbour", ["waitSeconds"] = 10 }));

            AiImageGenerationNodeRequest[] requests = [.. backend.Requests.Cast<AiImageGenerationNodeRequest>()];
            Assert.Multiple(() =>
            {
                Assert.That(targeted["status"]?.GetValue<string>(), Is.EqualTo("Succeeded"));
                Assert.That(targeted["sceneId"]?.GetValue<string>(), Is.EqualTo(portrait.Id.Value.ToString()));
                Assert.That(targeted["output"]?["outputPath"]?.GetValue<string>(),
                    Does.StartWith(AiResultImporter.GetResourceDirectory(portrait)));
                Assert.That(requests[0].AspectRatio, Is.EqualTo("9:16"));
                Assert.That(selected["sceneId"]?.GetValue<string>(), Is.EqualTo(landscape.Id.Value.ToString()));
                Assert.That(requests[1].AspectRatio, Is.EqualTo("16:9"));
                Assert.That(backend.Scenes, Is.EqualTo(new[] { portrait, landscape }));
                Assert.That(((EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value).Scene,
                    Is.SameAs(landscape), "the call leaves the user's selected tab alone");
            });
        }
        finally
        {
            await endpoint.StopAsync();
        }
    }

    // An Agent tab thread's call without a sceneId generates for the thread's own scene, of a project the window keeps in the
    // background, not for the scene of the tab the user selected in another project (#5489).
    [AvaloniaTest]
    public async Task AThreadsGenerationWithoutASceneIdIsSavedForTheThreadsOwnScene()
    {
        await TestReset.ResetShellAsync();
        string workspace = Path.Combine(BeutlHomeIsolation.CurrentHome!, "agent-ai-thread-scene");
        Directory.CreateDirectory(workspace);
        Project own = (await TestShell.Project.CreateProject(640, 360, new Rational(30), 44100, "agent-ai-own", workspace))!;
        Scene ownScene = own.Items.OfType<Scene>().Single();
        TestShell.Editor.ActivateTabItem(ownScene);
        HeadlessTestHelpers.Settle();
        var ownEditor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
        Project shown = (await TestShell.Project.CreateProject(360, 640, new Rational(30), 44100, "agent-ai-shown", workspace))!;
        TestShell.Editor.ActivateTabItem(shown.Items.OfType<Scene>().Single());
        HeadlessTestHelpers.Settle();
        var backend = new FakeBackend { ResultForScene = scene => WritePngIn(AiResultImporter.GetResourceDirectory(scene)) };
        var endpoint = new AgentHostEndpoint(
            TestShell.Project,
            TestShell.Editor,
            backend,
            AvailablePort(),
            "test-token",
            registryDirectory: _directory);
        try
        {
            await endpoint.StartAsync();
            Guid thread = Guid.NewGuid();
            Assert.That(endpoint.TurnHistory.TryBegin(
                thread, Guid.NewGuid(), ownEditor.HistoryManager, own.Uri!.LocalPath, ownEditor), Is.Not.Null);
            await using McpClient client = await ConnectAsync(endpoint, thread);

            JsonObject generated = Success(await client.CallToolAsync(
                "generate_image",
                new Dictionary<string, object?> { ["prompt"] = "a lighthouse", ["waitSeconds"] = 10 }));

            Assert.Multiple(() =>
            {
                Assert.That(generated["sceneId"]?.GetValue<string>(), Is.EqualTo(ownScene.Id.Value.ToString()));
                Assert.That(generated["output"]?["outputPath"]?.GetValue<string>(),
                    Does.StartWith(AiResultImporter.GetResourceDirectory(ownScene)));
                Assert.That(backend.Requests.Cast<AiImageGenerationNodeRequest>().Single().AspectRatio, Is.EqualTo("16:9"));
                Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(shown));
            });
        }
        finally
        {
            await endpoint.StopAsync();
        }
    }

    [AvaloniaTest]
    public async Task WithoutAnOpenSceneThereIsNowhereToSaveTheResult()
    {
        await TestReset.ResetShellAsync();
        using var jobs = new AgentAiJobManager();
        var tools = CreateTools(new EditorService(new ExtensionProvider(TestShell.Configuration.ExtensionConfig), TestShell.MainViewModel.AppServices, TestShell.Sessions), jobs, new FakeBackend());

        ToolResult<AgentAiJobSnapshot> result = await tools.GenerateImage("a lighthouse", waitSeconds: 0);

        Assert.That(result.Error?.Code, Is.EqualTo(ErrorCode.NoActiveEditorSession));
    }

    private static GenerativeModelInfo PortraitModel { get; } =
        new("portrait", "Portrait", IsDefault: true, IsAvailable: true, Image: null, Video: new GenerativeVideoCapabilities(
            DurationsSeconds: [5, 10],
            Resolutions: ["480p", "720p"],
            AspectRatios: ["9:16"],
            SupportsAudio: false,
            SupportsSeed: false,
            SupportsFirstFrame: true,
            SupportsLastFrame: true,
            SupportsPromptToVideo: true,
            SupportsInputReferences: false,
            MaxImageReferences: 0,
            MaxImageReferenceBytes: 0,
            MaxVideoReferences: 0,
            MaxVideoReferenceBytes: 0,
            MaxPromptLength: 4_000));

    private static GenerativeModelInfo SquareModel { get; } =
        new("square", "Square", IsDefault: true, IsAvailable: true, new GenerativeImageCapabilities(["1:1"], ["opaque"], SupportsSeed: false, MaxReferenceImages: 4));

    private AgentHostAiTools CreateTools(EditorService editor, AgentAiJobManager jobs, FakeBackend backend)
        => new(editor, jobs, backend, new AgentSessionManager());

    private static string WritePngIn(string directory)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"{Guid.NewGuid():N}.png");
        using var bitmap = new Bitmap(4, 4);
        Assert.That(bitmap.Save(path, EncodedImageFormat.Png), Is.True);
        return path;
    }

    private string WritePng(string name)
    {
        string path = Path.Combine(_directory, name);
        using var bitmap = new Bitmap(4, 4);
        Assert.That(bitmap.Save(path, EncodedImageFormat.Png), Is.True);
        return path;
    }

    private string WriteFile(string name)
    {
        string path = Path.Combine(_directory, name);
        File.WriteAllBytes(path, [0, 1, 2, 3]);
        return path;
    }

    private sealed class StubVideoDecoder : IDecoderInfo
    {
        public string Name => "Agent edit test decoder";

        public IEnumerable<string> VideoExtensions() => [".mp4"];

        public IEnumerable<string> AudioExtensions() => [];

        public List<string> OpenedPaths { get; } = [];

        public MediaReader Open(string file, MediaOptions options)
        {
            OpenedPaths.Add(file);
            return new StubVideoReader();
        }
    }

    private sealed class StubVideoReader : MediaReader
    {
        public override VideoStreamInfo VideoInfo { get; } =
            new("test", new Rational(180, 1), new PixelSize(2, 2), new Rational(30, 1)) { Duration = new Rational(6, 1) };

        public override AudioStreamInfo AudioInfo => throw new InvalidOperationException();

        public override bool HasVideo => true;

        public override bool HasAudio => false;

        public override bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Bitmap>? image)
        {
            image = null;
            return false;
        }

        public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound)
        {
            sound = null;
            return false;
        }
    }

    private sealed class SceneExecutor(FakeBackend owner, Scene scene) : IGenerativeNodeExecutor
    {
        public Task<GenerativeExecutionResult> ExecuteAsync(
            GenerativeRequest request,
            IProgress<GenerativeProgress> progress,
            CancellationToken cancellationToken)
        {
            owner.Requests.Add(request);
            return Task.FromResult(new GenerativeExecutionResult(
                new Uri(owner.ResultForScene!(scene)), "model", 1, request.Operation == GenerativeOperation.VideoGeneration));
        }
    }

    private sealed class FakeBackend : IAgentAiBackend, IGenerativeNodeExecutor
    {
        public AiRequestRecoveryContext? RecoveryContext { get; set; }

        public string Result { get; set; } = string.Empty;

        public TaskCompletionSource? Gate { get; set; }

        public Exception? Failure { get; set; }

        public List<GenerativeRequest> Requests { get; } = [];

        public List<Scene> Scenes { get; } = [];

        public List<string> TranscribedPaths { get; } = [];

        public List<string?> TranscribedModels { get; } = [];

        public Dictionary<string, IReadOnlyList<GenerativeModelInfo>> Models { get; } = [];

        public bool KnowsModelAvailability { get; set; } = true;

        public AiModelCatalog? Catalog { get; set; }

        public GenerativeRefusal? Refusal { get; set; }

        public Action? OnGetModels { get; set; }

        public Func<CancellationToken, Task>? BeforeGetModelsAsync { get; set; }

        public Action? OnValidate { get; set; }

        public Action? BeforeReturningResult { get; set; }

        public Func<string, double> VideoDurationReader { get; set; } = _ => 6;

        // The real executor's checks, against this backend's models. The stub clip lasts six seconds.
        public Task<GenerativeRefusal?> ValidateAsync(GenerativeRequest request, CancellationToken cancellationToken)
        {
            OnValidate?.Invoke();
            return Task.FromResult(Refusal ?? AiGenerativeNodeExecutor.Validate(
                request,
                Catalog ?? AiModelCatalog.Empty,
                Models.GetValueOrDefault(request.CatalogOperationId) ?? [],
                VideoDurationReader));
        }

        public Task<bool> RequiresPromptAsync(string imageEditTask, CancellationToken cancellationToken)
            => Task.FromResult(AiRequestRules.RequiresPrompt(Catalog, imageEditTask));

        public Task<string?> GetUnavailableReasonAsync(CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public async Task<IReadOnlyList<GenerativeModelInfo>> GetModelsAsync(string operationId, CancellationToken cancellationToken)
        {
            OnGetModels?.Invoke();
            if (BeforeGetModelsAsync is { } before)
                await before(cancellationToken);
            return Models.GetValueOrDefault(operationId) ?? [];
        }

        // When set, an executor keeps its result where this puts it for the scene it was made for.
        public Func<Scene, string>? ResultForScene { get; set; }

        public IGenerativeNodeExecutor CreateExecutor(Scene scene)
        {
            Scenes.Add(scene);
            return ResultForScene is null ? this : new SceneExecutor(this, scene);
        }

        public async Task<GenerativeExecutionResult> ExecuteAsync(
            GenerativeRequest request,
            IProgress<GenerativeProgress> progress,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (Gate is { } gate)
                await gate.Task.WaitAsync(cancellationToken);
            if (Failure is { } failure)
                throw failure;
            var result = new GenerativeExecutionResult(new Uri(Result), "model", 1, request.Operation == GenerativeOperation.VideoGeneration);
            BeforeReturningResult?.Invoke();
            return result;
        }

        public Task<AgentTranscriptionResult> TranscribeAsync(
            string path,
            string? language,
            string? modelId,
            IProgress<string> progress,
            CancellationToken cancellationToken,
            AgentTranscriptionRetry? retry = null)
        {
            TranscribedPaths.Add(path);
            TranscribedModels.Add(modelId);
            var transcript = new AgentTranscript(language, [new AgentTranscriptSegment(0, 1.5, "こんにちは")], null);
            return Task.FromResult(new AgentTranscriptionResult(transcript, modelId));
        }
    }
}
