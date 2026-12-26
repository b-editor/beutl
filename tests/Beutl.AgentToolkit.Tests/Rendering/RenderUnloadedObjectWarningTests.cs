using System.Text.Json;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Extensions;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Tests.Rendering;

// render_still, render_storyboard and export_video say once, among their warnings, that the render left out the objects
// Beutl could not load, naming an installed package with why, or the reason for the objects of no installed package.
[TestFixture]
public sealed class RenderUnloadedObjectWarningTests
{
    private const string PsdType = "[Beutl.Extensions.PsdTachie]Beutl.Extensions.PsdTachie.Graphics:PsdTachieDrawable";

    private const string MissingType = "[Missing.Assembly]Missing.Namespace:MissingShape";

    private static readonly InstalledExtensionPackage s_psd = new(
        "Beutl.Extensions.PsdTachie",
        "0.1.15",
        ["Beutl.Extensions.PsdTachie"],
        "it uses APIs this Beutl lacks"
    );

    [Test]
    public async Task Render_still_reports_an_installed_package_whose_type_could_not_load()
    {
        string dir = TestWorkspace.CreateDirectory();
        Scene scene = CreateScene(dir, PsdType);
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = TestRenderTools.Create(
            session.CreateManager(),
            extensionPackages: new FixedPackages(s_psd)
        );

        ToolResult<RenderStillResponse> still = ToolResultReader.Read<RenderStillResponse>(
            await tools.RenderStill(Path.Combine(dir, "still.png"), timeSeconds: 0.5)
        );

        Assert.That(still.IsSuccess, Is.True, still.Error?.Message);
        string[] warnings = [.. still.Value!.Warnings.Where(w => w.StartsWith("The render left out"))];
        Assert.Multiple(() =>
        {
            Assert.That(warnings, Has.Length.EqualTo(1));
            Assert.That(warnings[0], Does.StartWith("The render left out 1 object(s) Beutl could not load:"));
            Assert.That(
                warnings[0],
                Does.Contain("Beutl.Extensions.PsdTachie 0.1.15 (1 object(s); it uses APIs this Beutl lacks)")
            );
            Assert.That(warnings[0], Does.Not.Contain("not installed"));
        });
    }

    [Test]
    public async Task Render_still_reports_a_type_that_belongs_to_no_installed_package()
    {
        string dir = TestWorkspace.CreateDirectory();
        Scene scene = CreateScene(dir, MissingType);
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = TestRenderTools.Create(session.CreateManager());

        ToolResult<RenderStillResponse> still = ToolResultReader.Read<RenderStillResponse>(
            await tools.RenderStill(Path.Combine(dir, "still.png"), timeSeconds: 0.5)
        );

        Assert.That(still.IsSuccess, Is.True, still.Error?.Message);
        string[] warnings = [.. still.Value!.Warnings.Where(w => w.StartsWith("The render left out"))];
        Assert.Multiple(() =>
        {
            Assert.That(warnings, Has.Length.EqualTo(1));
            Assert.That(warnings[0], Does.StartWith("The render left out 1 object(s) Beutl could not load:"));
            Assert.That(
                warnings[0],
                Does.Contain(
                    "1 object(s) with type not found (TypeNotFound: a newer version of Beutl or an extension that is not installed)"
                )
            );
        });
    }

    [Test]
    public async Task Render_still_does_not_report_a_fallback_outside_the_element_or_on_a_disabled_element()
    {
        string dir = TestWorkspace.CreateDirectory();
        Scene scene = CreateScene(dir, PsdType, startSeconds: 0, lengthSeconds: 0.5);
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = TestRenderTools.Create(
            session.CreateManager(),
            extensionPackages: new FixedPackages(s_psd)
        );
        Element element = scene.Children.Single();

        ToolResult<RenderStillResponse> outside = ToolResultReader.Read<RenderStillResponse>(
            await tools.RenderStill(Path.Combine(dir, "outside.png"), timeSeconds: 1.0)
        );
        ToolResult<RenderStillResponse> atEnd = ToolResultReader.Read<RenderStillResponse>(
            await tools.RenderStill(Path.Combine(dir, "at-end.png"), timeSeconds: 0.5)
        );
        element.IsEnabled.Value = false;
        ToolResult<RenderStillResponse> disabled = ToolResultReader.Read<RenderStillResponse>(
            await tools.RenderStill(Path.Combine(dir, "disabled.png"), timeSeconds: 0.0)
        );

        Assert.Multiple(() =>
        {
            Assert.That(outside.IsSuccess, Is.True, outside.Error?.Message);
            Assert.That(atEnd.IsSuccess, Is.True, atEnd.Error?.Message);
            Assert.That(disabled.IsSuccess, Is.True, disabled.Error?.Message);
            Assert.That(outside.Value!.Warnings.Where(w => w.StartsWith("The render left out")), Is.Empty);
            Assert.That(atEnd.Value!.Warnings.Where(w => w.StartsWith("The render left out")), Is.Empty);
            Assert.That(disabled.Value!.Warnings.Where(w => w.StartsWith("The render left out")), Is.Empty);
        });
    }

    [TestCase(false, TestName = "Render_storyboard_reports_the_unloaded_objects_once")]
    [TestCase(true, TestName = "A_background_render_storyboard_reports_the_unloaded_objects_once")]
    public async Task Render_storyboard_reports_the_unloaded_objects_once(bool background)
    {
        string dir = TestWorkspace.CreateDirectory();
        Scene scene = CreateScene(dir, PsdType);
        using var session = new AgentToolkitTestSession(scene);
        using var jobs = new RenderJobManager();
        RenderTools tools = TestRenderTools.Create(
            session.CreateManager(),
            renderJobs: jobs,
            extensionPackages: new FixedPackages(s_psd)
        );

        ToolResult<RenderStoryboardResult> result = ToolResultReader.Read<RenderStoryboardResult>(
            await tools.RenderStoryboard(
                Path.Combine(dir, "board"),
                timeSeconds: [0, 0.4, 0.8],
                basename: "unloaded",
                background: background
            )
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        RenderStoryboardResponse response = await ReadResultAsync<RenderStoryboardResponse>(
            tools,
            result.Value!,
            background
        );
        string[] warnings = [.. response.Warnings.Where(w => w.StartsWith("The render left out"))];
        Assert.Multiple(() =>
        {
            Assert.That(response.Shots, Has.Count.EqualTo(3));
            Assert.That(warnings, Has.Length.EqualTo(1));
            Assert.That(warnings[0], Does.StartWith("The render left out 1 object(s) Beutl could not load:"));
            Assert.That(
                warnings[0],
                Does.Contain("Beutl.Extensions.PsdTachie 0.1.15 (1 object(s); it uses APIs this Beutl lacks)")
            );
        });
    }

    [TestCase(false, TestName = "Export_video_reports_the_unloaded_objects_once")]
    [TestCase(true, TestName = "A_background_export_video_reports_the_unloaded_objects_once")]
    public async Task Export_video_reports_the_unloaded_objects_once(bool background)
    {
        string dir = TestWorkspace.CreateDirectory();
        Scene scene = CreateScene(dir, MissingType);
        scene.Duration.Value = MediaTime.FromSeconds(1);
        using var session = new AgentToolkitTestSession(scene);
        using var jobs = new RenderJobManager();
        var encoder = new DelegateEncoder(
            ".unloaded-warnings",
            async (controller, frames, _, token) =>
            {
                for (long frame = 0; frame < frames.FrameCount; frame++)
                {
                    using Bitmap? bitmap = await frames.ReadNextFrame();
                }

                await File.WriteAllTextAsync(controller.OutputFile, "encoded", token);
            },
            audioEnabled: false
        );
        RenderTools tools = TestRenderTools.Create(session.CreateManager(), new EncoderRegistration(encoder), jobs);

        ToolResult<ExportVideoResult> result = await tools.ExportVideo(
            Path.Combine(dir, "output.unloaded-warnings"),
            frameRateNumerator: 4,
            background: background
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        ExportVideoResponse response = await ReadResultAsync<ExportVideoResponse>(tools, result.Value!, background);
        string[] warnings = [.. response.Warnings.Where(w => w.StartsWith("The render left out"))];
        Assert.Multiple(() =>
        {
            Assert.That(response.Frames, Is.GreaterThan(0));
            Assert.That(warnings, Has.Length.EqualTo(1));
            Assert.That(warnings[0], Does.StartWith("The render left out 1 object(s) Beutl could not load:"));
            Assert.That(
                warnings[0],
                Does.Contain(
                    "1 object(s) with type not found (TypeNotFound: a newer version of Beutl or an extension that is not installed)"
                )
            );
        });
    }

    [Test]
    public async Task Render_still_and_render_storyboard_ignore_video_muted_and_non_solo_layers()
    {
        string dir = TestWorkspace.CreateDirectory();
        Scene scene = CreateScene(dir, PsdType, startSeconds: 0, lengthSeconds: 2);
        scene.Children[0].ZIndex.Value = 1;
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 1 }, IsVideoMuted = { Value = true } });
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = TestRenderTools.Create(
            session.CreateManager(),
            extensionPackages: new FixedPackages(s_psd)
        );

        ToolResult<RenderStillResponse> mutedStill = ToolResultReader.Read<RenderStillResponse>(
            await tools.RenderStill(Path.Combine(dir, "muted.png"), timeSeconds: 0.5)
        );
        ToolResult<RenderStoryboardResult> mutedBoard = ToolResultReader.Read<RenderStoryboardResult>(
            await tools.RenderStoryboard(Path.Combine(dir, "muted-board"), timeSeconds: [0.5], basename: "muted")
        );

        scene.Layers[0].IsVideoMuted.Value = false;
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 2 }, IsSolo = { Value = true } });

        ToolResult<RenderStillResponse> soloExcludedStill = ToolResultReader.Read<RenderStillResponse>(
            await tools.RenderStill(Path.Combine(dir, "solo-excluded.png"), timeSeconds: 0.5)
        );

        Assert.Multiple(() =>
        {
            Assert.That(mutedStill.IsSuccess, Is.True, mutedStill.Error?.Message);
            Assert.That(mutedBoard.IsSuccess, Is.True, mutedBoard.Error?.Message);
            Assert.That(soloExcludedStill.IsSuccess, Is.True, soloExcludedStill.Error?.Message);
            Assert.That(mutedStill.Value!.Warnings.Where(w => w.StartsWith("The render left out")), Is.Empty);
            Assert.That(mutedBoard.Value!.Result!.Warnings.Where(w => w.StartsWith("The render left out")), Is.Empty);
            Assert.That(soloExcludedStill.Value!.Warnings.Where(w => w.StartsWith("The render left out")), Is.Empty);
        });
    }

    [Test]
    public async Task Render_still_reports_unloaded_objects_inside_an_embedded_scene_drawable()
    {
        string dir = TestWorkspace.CreateDirectory();
        var project = new Project();
        var outer = new Scene(160, 90, "outer")
        {
            Uri = new Uri(Path.Combine(dir, "Outer.scene")),
            Duration = { Value = MediaTime.FromSeconds(4) },
        };
        var inner = new Scene(160, 90, "inner")
        {
            Uri = new Uri(Path.Combine(dir, "Inner.scene")),
            Duration = { Value = MediaTime.FromSeconds(4) },
        };
        project.Items.Add(outer);
        project.Items.Add(inner);

        var innerElement = new Element
        {
            Start = { Value = MediaTime.FromSeconds(2) },
            Length = { Value = MediaTime.FromSeconds(1) },
            Uri = new Uri(Path.Combine(dir, "inner.belm")),
        };
        innerElement.AddObject(
            new FallbackDrawable
            {
                Json = new System.Text.Json.Nodes.JsonObject { ["$type"] = PsdType },
                Reason = FallbackReason.TypeNotFound,
            }
        );
        inner.Children.Add(innerElement);

        var outerElement = new Element
        {
            Start = { Value = MediaTime.FromSeconds(0.5) },
            Length = { Value = MediaTime.FromSeconds(2) },
            Uri = new Uri(Path.Combine(dir, "outer.belm")),
        };
        outerElement.AddObject(
            new SceneDrawable
            {
                ReferencedScene = { Expression = new ReferenceExpression<Scene?>(inner.Id.Value) },
                OffsetPosition = { Value = MediaTime.FromSeconds(1.0) },
            }
        );
        outer.Children.Add(outerElement);

        using var session = new AgentToolkitTestSession(outer);
        RenderTools tools = TestRenderTools.Create(
            session.CreateManager(),
            extensionPackages: new FixedPackages(s_psd)
        );

        // outer t=1.8 -> local 1.3 + offset 1.0 = 2.3 (hits innerElement [2, 3))
        ToolResult<RenderStillResponse> hit = ToolResultReader.Read<RenderStillResponse>(
            await tools.RenderStill(Path.Combine(dir, "hit.png"), timeSeconds: 1.8)
        );
        // outer t=1.0 -> local 0.5 + offset 1.0 = 1.5 (misses innerElement [2, 3))
        ToolResult<RenderStillResponse> miss = ToolResultReader.Read<RenderStillResponse>(
            await tools.RenderStill(Path.Combine(dir, "miss.png"), timeSeconds: 1.0)
        );

        Assert.Multiple(() =>
        {
            Assert.That(hit.IsSuccess, Is.True, hit.Error?.Message);
            Assert.That(miss.IsSuccess, Is.True, miss.Error?.Message);
            string[] hitWarnings = [.. hit.Value!.Warnings.Where(w => w.StartsWith("The render left out"))];
            Assert.That(hitWarnings, Has.Length.EqualTo(1));
            Assert.That(
                hitWarnings[0],
                Does.Contain("Beutl.Extensions.PsdTachie 0.1.15 (1 object(s); it uses APIs this Beutl lacks)")
            );
            Assert.That(miss.Value!.Warnings.Where(w => w.StartsWith("The render left out")), Is.Empty);
        });
    }

    private static async Task<T> ReadResultAsync<T>(RenderTools tools, RenderStoryboardResult result, bool background)
    {
        if (!background)
        {
            Assert.That(result.Result, Is.InstanceOf<T>());
            return (T)(object)result.Result!;
        }

        RenderJobSnapshot job = await PollUntilTerminalAsync(tools, result.JobId!);
        Assert.That(job.State, Is.EqualTo("completed"));
        return job.Result!.Deserialize<T>(JsonSerializerOptions.Web)!;
    }

    private static async Task<T> ReadResultAsync<T>(RenderTools tools, ExportVideoResult result, bool background)
    {
        if (!background)
        {
            Assert.That(result.Result, Is.InstanceOf<T>());
            return (T)(object)result.Result!;
        }

        RenderJobSnapshot job = await PollUntilTerminalAsync(tools, result.JobId!);
        Assert.That(job.State, Is.EqualTo("completed"));
        return job.Result!.Deserialize<T>(JsonSerializerOptions.Web)!;
    }

    private static async Task<RenderJobSnapshot> PollUntilTerminalAsync(RenderTools tools, string jobId)
    {
        for (int attempt = 0; attempt < 300; attempt++)
        {
            ToolResult<RenderJobSnapshot> poll = tools.ReadRenderJob(jobId);
            Assert.That(poll.IsSuccess, Is.True, poll.Error?.Message);
            if (poll.Value!.State != "running")
            {
                return poll.Value;
            }

            await Task.Delay(100);
        }

        Assert.Fail($"Render job '{jobId}' did not reach a terminal state in time.");
        throw new InvalidOperationException("unreachable");
    }

    private static Scene CreateScene(string dir, string fallbackType, double startSeconds = 0, double lengthSeconds = 1)
    {
        var scene = new Scene(160, 90, "unloaded-warnings")
        {
            Uri = new Uri(Path.Combine(dir, "Scene.scene")),
            Duration = { Value = MediaTime.FromSeconds(2) },
        };
        var element = new Element
        {
            Start = { Value = MediaTime.FromSeconds(startSeconds) },
            Length = { Value = MediaTime.FromSeconds(lengthSeconds) },
            Uri = new Uri(Path.Combine(dir, "element.belm")),
        };
        element.AddObject(
            new FallbackDrawable
            {
                Json = new System.Text.Json.Nodes.JsonObject { ["$type"] = fallbackType },
                Reason = FallbackReason.TypeNotFound,
            }
        );
        scene.Children.Add(element);
        return scene;
    }

    private sealed class FixedPackages(params InstalledExtensionPackage[] packages) : IInstalledExtensionPackages
    {
        public IReadOnlyList<InstalledExtensionPackage> Packages { get; } = packages;
    }
}
