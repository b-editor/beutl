using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Headless.NUnit;
using Beutl.AgentHost;
using Beutl.Agents;
using Beutl.AgentToolkit.Rendering;
using Beutl.Extensibility;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Encoding;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.RemoteControl;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using ModelContextProtocol.Client;
using static Beutl.HeadlessUITests.AgentHostTestHelpers;

namespace Beutl.HeadlessUITests;

// Fonts that are put into the folder of an open project and deleted again.
[TestFixture]
public class ProjectFontChangeTests
{
    internal static readonly FontFamily Family = new("Beutl Test Variable");

    [AvaloniaTest]
    public async Task The_shown_frame_is_drawn_again()
    {
        TestGpu.RequireAnyDevice();
        (EditViewModel editor, string fonts) = await OpenTextAsync("font-preview");
        // A frame stays in the cache as it was drawn, and another render shows it from there, in another pixel format.
        FrameCacheManager cache = editor.FrameCacheManager.Value;
        cache.IsEnabled = false;
        cache.Clear();
        DrawPreview(editor);
        byte[] drawn = PreviewPixels(editor);
        cache.IsEnabled = true;
        DrawPreview(editor);
        Assert.That(cache.TryGet(0, out Ref<Bitmap>? frame), Is.True);
        byte[] cached;
        using (frame) cached = frame!.Value.GetPixelSpan().ToArray();
        Assert.That(ShowsFallback(), Is.True);

        string file = WriteFont(fonts);
        await HeadlessTestHelpers.WaitUntilAsync(() => !ShowsFallback(), message: "The text was not drawn with the added font.");

        File.Delete(file);
        await HeadlessTestHelpers.WaitUntilAsync(ShowsFallback, message: "The text was still drawn with the deleted font.");

        bool ShowsFallback()
        {
            byte[] shown = PreviewPixels(editor);
            return shown.SequenceEqual(drawn) || shown.SequenceEqual(cached);
        }
    }

    [AvaloniaTest]
    public async Task The_missing_font_warning_follows()
    {
        using var notifications = new NotificationCapture(TestShell.Notifications);
        (_, string fonts) = await OpenTextAsync("font-warning");
        await HeadlessTestHelpers.WaitUntilAsync(() => !notifications.All.IsEmpty, message: "The font was not reported missing.");
        Notification warning = notifications.Single();

        string file = WriteFont(fonts);
        await HeadlessTestHelpers.WaitUntilAsync(
            () => warning.CancellationToken.IsCancellationRequested, message: "The warning outlived the missing font.");

        File.Delete(file);
        await HeadlessTestHelpers.WaitUntilAsync(() => notifications.All.Count == 2, message: "The deleted font was not reported missing.");
    }

    [AvaloniaTest]
    public async Task An_agent_finds_the_folder_and_then_the_font_in_it()
    {
        (_, string fonts) = await OpenTextAsync("font-agent");
        string directory = CreateDirectory("agent-fonts-");
        await using var host = CreateHost(TestShell.Editor, directory, Guid.NewGuid().ToString("N"));
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);
        var request = new Dictionary<string, object?> { ["nameFilter"] = Family.Name };
        JsonObject listed = Success(await client.CallToolAsync("list_fonts", request));
        Assert.Multiple(() =>
        {
            Assert.That(listed["projectFontsDirectory"]!.GetValue<string>(), Is.EqualTo(fonts));
            Assert.That(listed["families"]!.AsArray(), Is.Empty);
        });

        // Listed at once, where the editor waits a moment for the file to be complete.
        WriteFont(fonts);
        listed = Success(await client.CallToolAsync("list_fonts", request));
        Assert.That(listed["families"]!.AsArray().Single()!["name"]!.GetValue<string>(), Is.EqualTo(Family.Name));
    }

    [AvaloniaTest]
    public async Task Open_project_fonts_resolves_the_requesting_turn_off_the_ui_thread()
    {
        var (a, _, _) = await TestShell.OpenNewSceneAsync("manager-a");
        FontManager managerA = TestShell.Project.ProjectFonts!;
        await using var host = CreateHost(TestShell.Editor, CreateDirectory("agent-fonts-"), Guid.NewGuid().ToString("N"));
        var fonts = new OpenProjectFonts(TestShell.Project);
        Guid threadA = Guid.NewGuid();
        Assert.That(host.TurnHistory.TryBegin(threadA, Guid.NewGuid(), null, a.Uri!.LocalPath), Is.Not.Null);

        await TestShell.OpenNewSceneAsync("manager-b", reset: false);
        FontManager managerB = TestShell.Project.ProjectFonts!;
        Guid unloaded = Guid.NewGuid();
        string missing = Path.Combine(Path.GetDirectoryName(a.Uri.LocalPath)!, "missing.beutl");
        Assert.That(host.TurnHistory.TryBegin(unloaded, Guid.NewGuid(), null, missing), Is.Not.Null);

        await CheckAsync(threadA, managerA);
        await CheckAsync(Guid.NewGuid(), managerB);
        await CheckAsync(unloaded, managerB);
        await CheckAsync(threadA, managerA);

        Task CheckAsync(Guid thread, FontManager expected)
            => Task.Run(() => host.TurnHistory.RunRequestAsync(thread, () =>
            {
                Assert.That(fonts.Fonts, Is.SameAs(expected));
                return Task.CompletedTask;
            }));
    }

    [AvaloniaTest]
    public async Task List_fonts_follows_the_requesting_project_while_another_project_is_shown()
    {
        var (a, _, _) = await TestShell.OpenNewSceneAsync("fonts-a");
        string fileA = a.Uri!.LocalPath;
        string fontsA = Path.Combine(Path.GetDirectoryName(fileA)!, "resources", "fonts");
        await using var host = CreateHost(TestShell.Editor, CreateDirectory("agent-fonts-"), Guid.NewGuid().ToString("N"));
        await host.StartAsync();
        await using McpClient clientA = await BeginAsync(fileA);

        var (b, _, _) = await TestShell.OpenNewSceneAsync("fonts-b", reset: false);
        string fileB = b.Uri!.LocalPath;
        string fontsB = Path.Combine(Path.GetDirectoryName(fileB)!, "resources", "fonts");
        Directory.CreateDirectory(fontsB);
        using (Stream input = typeof(ProjectFontChangeTests).Assembly.GetManifestResourceStream("FontWithAxes.ttf")!)
        using (Stream output = File.Create(Path.Combine(fontsB, "axes.ttf")))
            input.CopyTo(output);

        await using McpClient clientB = await BeginAsync(fileB);
        await using McpClient unbound = await ConnectAsync(host);
        await using McpClient missing = await BeginAsync(Path.Combine(Path.GetDirectoryName(fileA)!, "missing.beutl"));
        await CheckAsync(clientA, fontsA);
        await CheckAsync(clientB, fontsB);

        WriteFont(fontsA);
        await CheckAsync(clientA, fontsA, Family.Name);
        await CheckAsync(unbound, fontsB);
        await CheckAsync(missing, fontsB);
        await CheckAsync(clientA, fontsA, Family.Name);
        Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(b));

        Task<McpClient> BeginAsync(string file)
        {
            Guid thread = Guid.NewGuid();
            Assert.That(host.TurnHistory.TryBegin(thread, Guid.NewGuid(), null, file), Is.Not.Null);
            return ConnectAsync(host, thread);
        }

        static async Task CheckAsync(McpClient client, string directory, params string[] expected)
        {
            var request = new Dictionary<string, object?> { ["nameFilter"] = Family.Name };
            JsonObject listed = Success(await client.CallToolAsync("list_fonts", request));
            Assert.That(listed["projectFontsDirectory"]!.GetValue<string>(), Is.EqualTo(directory));
            Assert.That(listed["families"]!.AsArray().Select(f => f!["name"]!.GetValue<string>()), Is.EquivalentTo(expected));
        }
    }

    [AvaloniaTest]
    public async Task A_closed_project_keeps_the_fonts_a_render_still_draws_with()
    {
        (_, string fonts) = await OpenTextAsync("font-close");
        string file = WriteFont(fonts);
        FontManager projectFonts = TestShell.Project.ProjectFonts!;
        await HeadlessTestHelpers.WaitUntilAsync(() => projectFonts.IsRegistered(Family));

        await TestShell.Project.CloseProjectAsync();
        File.Delete(file);
        // Longer than an open project takes to notice.
        await Task.Delay(TimeSpan.FromSeconds(1));

        Assert.That(projectFonts.IsRegistered(Family), Is.True);
    }

    [AvaloniaTest]
    public async Task An_export_started_from_the_phone_draws_with_them()
    {
        TestGpu.RequireAnyDevice();
        (EditViewModel editor, string fonts) = await OpenTextAsync("font-phone-export");
        string project = TestShell.Project.CurrentProject.Value!.Uri!.LocalPath;
        var encoder = new FirstFrameEncoder();
        await using var agents = new AgentRuntimeManager(new AgentTabTestBridge(),
            new AgentThreadStore(CreateDirectory("phone-export-")), new AgentBinaryLocator(probeVersions: false));
        await using var api = RemoteTestPhone.CreateApi();
        using var sources = new AppRemoteProjectSources(BeutlApplication.Current, TestShell.Configuration.ViewConfig, agents,
            TestShell.Project.Sessions.Ledger, TestShell.CreateRenderServices(), TestShell.Configuration.EditorConfig, api,
            TestShell.Configuration, ((TestApp)Application.Current!).Services)
        {
            Encoders = new EncoderRegistration(encoder)
        };
        byte[] fallback = await ExportAsync();
        Assert.That(await ExportAsync(), Is.EqualTo(fallback), "The same text is drawn alike each time.");

        WriteFont(fonts);
        FontManager projectFonts = TestShell.Project.ProjectFonts!;
        await HeadlessTestHelpers.WaitUntilAsync(() => projectFonts.IsRegistered(Family));

        Assert.That((await ExportAsync()).SequenceEqual(fallback), Is.False, "The export drew the text in a fallback font.");

        async Task<byte[]> ExportAsync()
        {
            var ended = new TaskCompletionSource<RemoteExport>(TaskCreationOptions.RunContinuationsAsynchronously);
            await sources.StartExportAsync(Guid.NewGuid().ToString("N"), "project", project, editor.Scene.Uri!.LocalPath, "account",
                export =>
                {
                    if (export.State != RemoteExportState.Running) ended.TrySetResult(export);
                }, CancellationToken.None);
            RemoteExport export = await ended.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.That(export.State, Is.EqualTo(RemoteExportState.Completed), export.Message);
            return encoder.Frame!;
        }
    }

    // Opens a project with text in a font nobody has, and returns the folder for its fonts, which does not exist.
    private static async Task<(EditViewModel Editor, string Fonts)> OpenTextAsync(string name)
    {
        var (project, _, editor) = await TestShell.OpenNewSceneAsync(name, 320, 120, duration: MediaTime.FromSeconds(2));
        await TestShell.AddElementAsync(editor, () => new TextBlock
        {
            Text = { Value = "IIII" },
            FontFamily = { Value = Family },
            Size = { Value = 80 },
        }, MediaTime.Zero, MediaTime.FromSeconds(2));
        string fonts = Path.Combine(Path.GetDirectoryName(project.Uri!.LocalPath)!, "resources", "fonts");
        Assert.That(Directory.Exists(fonts), Is.False);
        return (editor, fonts);
    }

    internal static string WriteFont(string directory)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "custom.ttf");
        using Stream input = typeof(ProjectFontChangeTests).Assembly.GetManifestResourceStream("ProjectFontFixture.ttf")!;
        using Stream output = File.Create(path);
        input.CopyTo(output);
        return path;
    }

    private static void DrawPreview(EditViewModel editor)
    {
        editor.Player.QueuePreviewRender();
        RenderThreadDrain.Drain(TimeSpan.FromSeconds(60));
    }

    private static byte[] PreviewPixels(EditViewModel editor)
    {
        using Ref<Bitmap> frame = editor.Player.PreviewImage.Value!.Clone();
        return frame.Value.GetPixelSpan().ToArray();
    }

    private sealed class FirstFrameEncoder : ControllableEncodingExtension
    {
        public byte[]? Frame { get; private set; }

        public override IEnumerable<string> SupportExtensions() => [".mp4"];

        public override EncodingController CreateController(string file) => new Controller(file, this);

        private sealed class Controller(string file, FirstFrameEncoder owner) : EncodingController(file)
        {
            public override VideoEncoderSettings VideoSettings { get; } = new();

            public override AudioEncoderSettings AudioSettings { get; } = new();

            public override async ValueTask Encode(IFrameProvider frames, ISampleProvider samples, CancellationToken token)
            {
                using Bitmap frame = (await frames.ReadNextFrame())!;
                owner.Frame = frame.GetPixelSpan().ToArray();
                await File.WriteAllTextAsync(OutputFile, "encoded", token);
            }
        }
    }
}
