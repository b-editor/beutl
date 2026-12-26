using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Beutl.AgentHost;
using Beutl.Api;
using Beutl.Api.Services;
using Beutl.Services;
using Beutl.Testing.Headless;
using ModelContextProtocol.Client;
using static Beutl.HeadlessUITests.AgentHostTestHelpers;

namespace Beutl.HeadlessUITests;

// An agent loads the extension it builds with reload_extension, and reloads it after each build (b-editor/beutl#5387).
[TestFixture, NonParallelizable]
public sealed class AgentHostExtensionReloadTests
{
    private string _directory = null!;

    [SetUp]
    public void SetUp() => _directory = CreateDirectory("beutl-mcp-reload-");

    [TearDown]
    public void TearDown()
    {
        foreach (
            string folder in new[]
            {
                _directory,
                Path.Combine(DevelopmentExtensions.Root, DevelopmentExtensionReloadTests.Name),
            }
        )
        {
            try
            {
                if (Directory.Exists(folder))
                    Directory.Delete(folder, recursive: true);
            }
            catch (IOException) { }
        }
    }

    [AvaloniaTest]
    public async Task An_agent_loads_its_build_then_reloads_it()
    {
        await TestReset.ResetShellAsync();
        string build1 = DevelopmentExtensionReloadTests.Compile(_directory, "v1");
        string build2 = DevelopmentExtensionReloadTests.Compile(_directory, "v2");
        await using BeutlApiApplication app = CreateApplication(out EditorService editor);
        await using var host = CreateHost(editor, _directory, "extension-reload-token");
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);
        var tools = new AgentHostExtensionTools(editor, TestShell.Project);
        try
        {
            var listedTools = await client.ListToolsAsync();
            var relative = await tools.ReloadExtension("bin/Debug");
            var escaping = await tools.ReloadExtension(build1, assemblyName: "../../outside");
            // The loads go through MCP, as an agent's do.
            JsonObject first = Success(
                await client.CallToolAsync("reload_extension", new Dictionary<string, object?> { ["path"] = build1 })
            );
            JsonObject second = Success(
                await client.CallToolAsync("reload_extension", new Dictionary<string, object?> { ["path"] = build2 })
            );
            var installed = await tools.ListInstalledExtensions();

            Assert.Multiple(() =>
            {
                Assert.That(listedTools.Select(tool => tool.Name), Does.Contain("reload_extension"));
                Assert.That(relative.Error?.Target, Is.EqualTo("path"));
                Assert.That(
                    escaping.Error?.Code,
                    Is.EqualTo("build_not_found"),
                    "A name must stay inside the copies' folder."
                );
                Assert.That(first["status"]!.GetValue<string>(), Is.EqualTo("loaded"));
                Assert.That(first["name"]!.GetValue<string>(), Is.EqualTo(DevelopmentExtensionReloadTests.Name));
                Assert.That(first["beutlVersion"]!.GetValue<string>(), Is.EqualTo(BeutlApplication.Version));
                Assert.That(second["status"]!.GetValue<string>(), Is.EqualTo("reloaded"));
                Assert.That(second["loadError"], Is.Null);
                Assert.That(installed.Value!.BeutlVersion, Is.EqualTo(BeutlApplication.Version));
            });
        }
        finally
        {
            PackageManager packages = app.GetResource<PackageManager>();
            foreach (LocalPackage loaded in packages.FindLoadedPackage(DevelopmentExtensionReloadTests.Name))
                await packages.Unload(loaded);
            HeadlessTestHelpers.Settle();
        }
    }

    private static BeutlApiApplication CreateApplication(out EditorService editor)
    {
        var provider = new ExtensionProvider(TestShell.Configuration.ExtensionConfig);
        var app = new BeutlApiApplication(
            new HttpClient(),
            provider,
            TestShell.Configuration.ViewConfig,
            TestShell.Configuration.UpdateConfig,
            () => new HttpClient()
        );
        editor = new EditorService(provider, TestShell.MainViewModel.AppServices, TestShell.Sessions)
        {
            ApiApplication = app,
        };
        return app;
    }
}
