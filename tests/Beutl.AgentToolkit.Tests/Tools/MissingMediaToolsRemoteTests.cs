using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Configuration;
using Beutl.Graphics;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using SkiaSharp;

namespace Beutl.AgentToolkit.Tests.Tools;

public sealed class MissingMediaToolsRemoteTests
{
    [Test]
    public async Task Scan_reports_the_remote_a_project_lists_for_an_absent_shared_folder()
    {
        await using var server = await InProcessAgentToolkitServer.StartAsync(TestWorkspace.CreateDirectory());
        GlobalConfiguration configuration = server.Services.GetRequiredService<GlobalConfiguration>();
        string work = TestWorkspace.CreateDirectory();
        string footage = Directory.CreateDirectory(Path.Combine(work, "footage")).FullName;
        string image = WriteImage(footage, "logo.png", SKColors.Red);
        configuration.EditorConfig.SharedMediaFolders["footage"] = footage;
        const string Remote = "https://example.com/media.git";
        string projectDirectory = Directory.CreateDirectory(Path.Combine(work, "project")).FullName;
        string projectPath = Path.Combine(projectDirectory, "Remote.bep");
        Project project = ProjectOperations.CreateProject(new ProjectCreateOptions(
            projectPath,
            640,
            480,
            new Rational(30),
            TimeSpan.FromSeconds(3)));
        project.SharedMediaFolders = new SharedMediaFolders(
                [new KeyValuePair<string, string>("footage", footage)],
                Path.Combine(work, "default"))
            .WithRemotes([new KeyValuePair<string, string>("footage", Remote)]);
        Scene scene = project.Items.OfType<Scene>().Single();
        var element = new Element
        {
            Uri = new Uri(Path.Combine(Path.GetDirectoryName(scene.Uri!.LocalPath)!, "clip.belm")),
            Length = { Value = MediaTime.FromSeconds(1) },
        };
        element.Objects.Add(new SourceImage { Source = { Value = ImageSource.Open(image) } });
        scene.Children.Add(element);
        ProjectOperations.Save(project);
        Assert.That(File.ReadAllText(projectPath), Does.Contain(Remote));
        Directory.Move(footage, Path.Combine(work, "moved-footage"));

        await CallAsync<OpenProjectResponse>(
            server.Client,
            "open_project",
            new Dictionary<string, object?> { ["path"] = projectPath });
        ScanMissingMediaResponse scan = await CallAsync<ScanMissingMediaResponse>(
            server.Client,
            "scan_missing_media");

        MissingFolderItem folder = scan.Folders.Single();
        Assert.Multiple(() =>
        {
            Assert.That(folder.Name, Is.EqualTo("footage"));
            Assert.That(folder.ExpectedLocation, Is.EqualTo(footage));
            Assert.That(folder.Remote, Is.EqualTo(Remote));
            Assert.That(
                folder.MissingPaths,
                Is.EquivalentTo(new[] { Path.Combine(footage, "logo.png") }));
        });
    }

    private static string WriteImage(string directory, string name, SKColor color)
    {
        using var image = new SKBitmap(8, 8);
        image.Erase(color);
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        string path = Path.Combine(directory, name);
        File.WriteAllBytes(path, png.ToArray());
        return path;
    }

    private static async Task<T> CallAsync<T>(
        McpClient client,
        string name,
        Dictionary<string, object?>? arguments = null)
    {
        ToolResult<T> result = ToolResultReader.Read<T>(await client.CallToolAsync(name, arguments));
        Assert.That(result.IsSuccess, Is.True, result.Error?.ToString());
        return result.Value!;
    }
}
