using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Models;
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
    private static readonly FontFamily s_family = new("Beutl Test Variable");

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
        var request = new Dictionary<string, object?> { ["nameFilter"] = s_family.Name };
        JsonObject listed = Success(await client.CallToolAsync("list_fonts", request));
        Assert.Multiple(() =>
        {
            Assert.That(listed["projectFontsDirectory"]!.GetValue<string>(), Is.EqualTo(fonts));
            Assert.That(listed["families"]!.AsArray(), Is.Empty);
        });

        // Listed at once, where the editor waits a moment for the file to be complete.
        WriteFont(fonts);
        listed = Success(await client.CallToolAsync("list_fonts", request));
        Assert.That(listed["families"]!.AsArray().Single()!["name"]!.GetValue<string>(), Is.EqualTo(s_family.Name));
    }

    [AvaloniaTest]
    public async Task A_closed_project_keeps_the_fonts_a_render_still_draws_with()
    {
        (_, string fonts) = await OpenTextAsync("font-close");
        string file = WriteFont(fonts);
        FontManager projectFonts = TestShell.Project.ProjectFonts!;
        await HeadlessTestHelpers.WaitUntilAsync(() => projectFonts.IsRegistered(s_family));

        await TestShell.Project.CloseProjectAsync();
        File.Delete(file);
        // Longer than an open project takes to notice.
        await Task.Delay(TimeSpan.FromSeconds(1));

        Assert.That(projectFonts.IsRegistered(s_family), Is.True);
    }

    // Opens a project with text in a font nobody has, and returns the folder for its fonts, which does not exist.
    private static async Task<(EditViewModel Editor, string Fonts)> OpenTextAsync(string name)
    {
        var (project, _, editor) = await TestShell.OpenNewSceneAsync(name, 320, 120, duration: MediaTime.FromSeconds(2));
        await TestShell.AddElementAsync(editor, () => new TextBlock
        {
            Text = { Value = "IIII" },
            FontFamily = { Value = s_family },
            Size = { Value = 80 },
        }, MediaTime.Zero, MediaTime.FromSeconds(2));
        string fonts = Path.Combine(Path.GetDirectoryName(project.Uri!.LocalPath)!, "resources", "fonts");
        Assert.That(Directory.Exists(fonts), Is.False);
        return (editor, fonts);
    }

    private static string WriteFont(string directory)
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
        RenderThreadDrain.Drain(TimeSpan.FromSeconds(10));
    }

    private static byte[] PreviewPixels(EditViewModel editor)
    {
        using Ref<Bitmap> frame = editor.Player.PreviewImage.Value!.Clone();
        return frame.Value.GetPixelSpan().ToArray();
    }
}
