using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Beutl.AgentHost;
using Beutl.AgentToolkit;
using Beutl.AgentToolkit.Installation;
using Beutl.AgentToolkit.Live;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static Beutl.HeadlessUITests.AgentHostTestHelpers;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class AgentHostInstanceTests
{
    [AvaloniaTest]
    public async Task A_single_connection_controls_separate_processes_and_detects_a_crashed_target()
    {
        await TestReset.ResetShellAsync();
        string directory = CreateDirectory("beutl-instance-tests-");
        try
        {
            int preferredPort = AvailablePort();
            await using Worker first = await Worker.StartAsync(directory, "process-first", preferredPort);
            await using Worker second = await Worker.StartAsync(directory, "process-second", preferredPort);
            Assert.That(first.Process.Id, Is.Not.EqualTo(second.Process.Id));
            await using McpClient client = await ConnectAsync(first.EndpointUri, AgentHostInstanceTestWorker.Token);
            JsonArray instances = Payload(await client.CallToolAsync("list_instances"))["value"]![
                "instances"
            ]!.AsArray();
            Assert.Multiple(() =>
            {
                Assert.That(
                    instances.Select(info => info!["processId"]!.GetValue<int>()),
                    Is.EquivalentTo(new[] { first.Process.Id, second.Process.Id })
                );
                Assert.That(
                    instances.Select(info => info!["projectName"]!.GetValue<string>()),
                    Is.EquivalentTo(new[] { "process-first", "process-second" })
                );
            });
            var firstTarget = new Dictionary<string, object?>
            {
                ["instanceId"] = first.InstanceId,
                ["sceneId"] = first.SceneId,
            };
            var secondTarget = new Dictionary<string, object?>
            {
                ["instanceId"] = second.InstanceId,
                ["sceneId"] = second.SceneId,
            };
            var edit = new Dictionary<string, object?>(secondTarget)
            {
                ["schemaVersion"] = "1",
                ["patch"] = new JsonObject { ["Id"] = second.SceneId, ["Name"] = "remote-process-edited" },
            };
            Success(await client.CallToolAsync("apply_edit", edit));
            JsonObject firstDocument = Payload(await client.CallToolAsync("read_document", firstTarget));
            JsonObject secondDocument = Payload(await client.CallToolAsync("read_document", secondTarget));
            Assert.Multiple(() =>
            {
                Assert.That(
                    firstDocument["value"]!["document"]!["Name"]!.GetValue<string>(),
                    Is.Not.EqualTo("remote-process-edited")
                );
                Assert.That(
                    secondDocument["value"]!["document"]!["Name"]!.GetValue<string>(),
                    Is.EqualTo("remote-process-edited")
                );
            });
            second.Process.Kill(entireProcessTree: true);
            await second.Process.WaitForExitAsync();
            AssertError(await client.CallToolAsync("apply_edit", edit), "instance_unavailable");
            JsonArray survivors = Payload(await client.CallToolAsync("list_instances"))["value"]![
                "instances"
            ]!.AsArray();
            Assert.That(
                survivors.Select(info => info!["instanceId"]!.GetValue<string>()),
                Is.EqualTo(new[] { first.InstanceId })
            );
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Agent_server_routes_explicit_instances_and_keeps_headless_calls_local(bool crash)
    {
        await TestReset.ResetShellAsync();
        string directory = CreateDirectory("beutl-instance-tests-");
        try
        {
            int preferredPort = AvailablePort();
            await using Worker first = await Worker.StartAsync(directory, "first", preferredPort);
            await using Worker second = await Worker.StartAsync(directory, "second", preferredPort);
            await using AgentServerHarness server = await AgentServerHarness.StartAsync(directory);
            McpClient client = server.Client;

            var tools = await client.ListToolsAsync();
            McpClientTool applyEdit = tools.Single(tool => tool.Name == "apply_edit");
            McpClientTool listScenes = tools.Single(tool => tool.Name == "list_scenes");
            string?[] applyRequired = applyEdit.JsonSchema.TryGetProperty("required", out JsonElement required)
                ? required.EnumerateArray().Select(item => item.GetString()).ToArray()
                : [];
            Assert.Multiple(() =>
            {
                Assert.That(tools.Count(tool => tool.Name == "list_instances"), Is.EqualTo(1));
                Assert.That(
                    applyEdit.JsonSchema.GetProperty("properties").TryGetProperty("instanceId", out _),
                    Is.True
                );
                Assert.That(applyRequired, Does.Not.Contain("session"));
                // Editor-only tools are described from a running editor and always need an instance.
                Assert.That(
                    listScenes.JsonSchema.GetProperty("required").EnumerateArray().Select(item => item.GetString()),
                    Does.Contain("instanceId")
                );
            });

            JsonObject discovery = Payload(await client.CallToolAsync("list_instances"));
            Assert.Multiple(() =>
            {
                Assert.That(discovery["value"]!["connectedInstanceId"], Is.Null);
                Assert.That(
                    discovery["value"]!["instances"]!.AsArray().Select(info => info!["instanceId"]!.GetValue<string>()),
                    Is.EquivalentTo(new[] { first.InstanceId, second.InstanceId })
                );
            });

            // Without instanceId the server works headlessly; with it, inside the named editor.
            JsonObject status = Payload(await client.CallToolAsync("read_operation_status"));
            Assert.That(status["value"]!["hasActiveSession"]!.GetValue<bool>(), Is.False);
            AssertError(await client.CallToolAsync("list_scenes"), "validation_rejected");
            JsonObject scenes = Payload(
                await client.CallToolAsync(
                    "list_scenes",
                    new Dictionary<string, object?> { ["instanceId"] = first.InstanceId }
                )
            );
            Assert.That(
                scenes["value"]!["scenes"]!.AsArray().Single()!["sceneId"]!.GetValue<string>(),
                Is.EqualTo(first.SceneId)
            );
            var edit = new Dictionary<string, object?>
            {
                ["instanceId"] = second.InstanceId,
                ["sceneId"] = second.SceneId,
                ["schemaVersion"] = "1",
                ["patch"] = new JsonObject { ["Id"] = second.SceneId, ["Name"] = "edited-through-agent-server" },
            };
            Success(await client.CallToolAsync("apply_edit", edit));

            if (crash)
                first.Process.Kill(entireProcessTree: true);
            else
            {
                await first.Process.StandardInput.WriteLineAsync("stop");
                await first.Process.StandardInput.FlushAsync();
            }
            await first.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));

            // The agent keeps its session: the survivor stays reachable by its instanceId, while the
            // exited instance stays an error rather than reaching another process or the headless editor.
            discovery = Payload(await client.CallToolAsync("list_instances"));
            Assert.That(
                discovery["value"]!["instances"]!.AsArray().Select(info => info!["instanceId"]!.GetValue<string>()),
                Is.EqualTo(new[] { second.InstanceId })
            );
            edit["instanceId"] = first.InstanceId;
            AssertError(await client.CallToolAsync("apply_edit", edit), "instance_unavailable");
            AssertError(
                await client.CallToolAsync(
                    "list_scenes",
                    new Dictionary<string, object?> { ["instanceId"] = first.InstanceId }
                ),
                "instance_unavailable"
            );
            JsonObject document = Payload(
                await client.CallToolAsync(
                    "read_document",
                    new Dictionary<string, object?> { ["instanceId"] = second.InstanceId, ["sceneId"] = second.SceneId }
                )
            );
            Assert.That(
                document["value"]!["document"]!["Name"]!.GetValue<string>(),
                Is.EqualTo("edited-through-agent-server")
            );
            Assert.That((await client.ListToolsAsync()).Select(tool => tool.Name), Does.Contain("list_scenes"));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [AvaloniaTest]
    public async Task Agent_server_announces_live_tools_as_editors_start_and_exit()
    {
        await TestReset.ResetShellAsync();
        string directory = CreateDirectory("beutl-instance-tests-");
        try
        {
            await using AgentServerHarness server = await AgentServerHarness.StartAsync(
                directory,
                TimeSpan.FromSeconds(0.1)
            );
            using var changes = new SemaphoreSlim(0);
            await using IAsyncDisposable subscription = server.Client.RegisterNotificationHandler(
                NotificationMethods.ToolListChangedNotification,
                (_, _) =>
                {
                    changes.Release();
                    return default;
                }
            );
            Assert.That(
                (await server.Client.ListToolsAsync()).Select(tool => tool.Name),
                Does.Not.Contain("list_scenes")
            );
            AssertError(await server.Client.CallToolAsync("list_scenes"), "validation_rejected");
            // Headless work needs no editor at all.
            Success(await server.Client.CallToolAsync("read_operation_status"));

            Worker worker = await Worker.StartAsync(directory, "appearing", AvailablePort());
            try
            {
                Assert.That(
                    await changes.WaitAsync(TimeSpan.FromSeconds(10)),
                    Is.True,
                    "A starting editor must announce its tools."
                );
                // A list leaves out an editor that is too busy to answer, as a starting one can be. The next list asks it again.
                var listing = Stopwatch.StartNew();
                while ((await server.Client.ListToolsAsync()).All(tool => tool.Name != "list_scenes"))
                    Assert.That(
                        listing.Elapsed,
                        Is.LessThan(TimeSpan.FromSeconds(30)),
                        "The tools of the editor are not listed."
                    );
                JsonObject scenes = Payload(
                    await server.Client.CallToolAsync(
                        "list_scenes",
                        new Dictionary<string, object?> { ["instanceId"] = worker.InstanceId }
                    )
                );
                Assert.That(
                    scenes["value"]!["scenes"]!.AsArray().Single()!["sceneId"]!.GetValue<string>(),
                    Is.EqualTo(worker.SceneId)
                );
            }
            finally
            {
                await worker.DisposeAsync();
            }

            Assert.That(
                await changes.WaitAsync(TimeSpan.FromSeconds(10)),
                Is.True,
                "An exiting editor must announce the removed tools."
            );
            Assert.That(
                (await server.Client.ListToolsAsync()).Select(tool => tool.Name),
                Does.Not.Contain("list_scenes")
            );
            AssertError(
                await server.Client.CallToolAsync(
                    "list_scenes",
                    new Dictionary<string, object?> { ["instanceId"] = worker.InstanceId }
                ),
                "instance_unavailable"
            );
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    // An agent reads skills from the server it is connected to, and an editor's host serves no optional skill. So
    // get_started recommends the skills of the agent's server, also when the call names an instance and runs there.
    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task Get_started_recommends_the_skills_of_the_agent_server_also_when_an_editor_answers(bool filmCraft)
    {
        await TestReset.ResetShellAsync();
        string directory = CreateDirectory("beutl-instance-tests-");
        await using AgentHostEndpoint host = CreateHost(
            new EditorService(TestShell.Extensions, TestShell.MainViewModel.AppServices, TestShell.Sessions),
            directory,
            AgentHostInstanceTestWorker.Token
        );
        try
        {
            await host.StartAsync();
            IReadOnlySet<string> groups = filmCraft
                ? AgentToolkitOptionalGroups.Parse(AgentToolkitOptionalGroups.FilmCraft)
                : AgentToolkitOptionalGroups.None;
            await using AgentServerHarness server = await AgentServerHarness.StartAsync(
                directory,
                optionalSkillGroups: groups
            );

            JsonArray headless = Success(await server.Client.CallToolAsync("get_started"))[
                "recommendedSkills"
            ]!.AsArray();
            JsonArray live = Success(
                await server.Client.CallToolAsync(
                    "get_started",
                    new Dictionary<string, object?> { ["instanceId"] = host.InstanceId }
                )
            )["recommendedSkills"]!.AsArray();

            Assert.Multiple(() =>
            {
                Assert.That(Names(headless).Contains("beutl-agent-film-craft"), Is.EqualTo(filmCraft));
                Assert.That(Names(live), Is.EqualTo(Names(headless)));
                Assert.That(JsonNode.DeepEquals(live, headless), Is.True, live.ToJsonString());
            });
        }
        finally
        {
            await host.StopAsync();
            Directory.Delete(directory, true);
        }

        static string[] Names(JsonArray skills) => [.. skills.Select(skill => skill!["name"]!.GetValue<string>())];
    }

    [AvaloniaTest]
    public async Task One_connection_discovers_and_edits_two_hosts_without_shared_selection()
    {
        await TestReset.ResetShellAsync();
        string directory = CreateDirectory("beutl-instance-tests-");
        var firstEditor = new EditorService(
            TestShell.Extensions,
            TestShell.MainViewModel.AppServices,
            TestShell.Sessions
        );
        var secondEditor = new EditorService(
            TestShell.Extensions,
            TestShell.MainViewModel.AppServices,
            TestShell.Sessions
        );
        Scene firstScene = OpenScene(firstEditor, directory, "first");
        Scene secondScene = OpenScene(secondEditor, directory, "second");
        int preferredPort = AvailablePort();
        await using var first = CreateHost(firstEditor, directory, AgentHostInstanceTestWorker.Token, preferredPort);
        await using var second = CreateHost(secondEditor, directory, AgentHostInstanceTestWorker.Token, preferredPort);
        try
        {
            await first.StartAsync();
            await second.StartAsync();
            await using McpClient client = await ConnectAsync(first);
            await using McpClient otherClient = await ConnectAsync(first);
            var tools = await client.ListToolsAsync();
            Assert.Multiple(() =>
            {
                Assert.That(tools.Select(tool => tool.Name), Does.Contain("list_instances"));
                foreach (var tool in tools.Where(tool => tool.Name != "list_instances"))
                {
                    Assert.That(
                        tool.JsonSchema.GetProperty("properties").TryGetProperty("instanceId", out _),
                        Is.True,
                        tool.Name
                    );
                    if (tool.JsonSchema.TryGetProperty("required", out JsonElement required))
                        Assert.That(
                            required.EnumerateArray().Select(item => item.GetString()),
                            Does.Not.Contain("instanceId"),
                            tool.Name
                        );
                }
            });

            JsonObject discovery = Payload(await client.CallToolAsync("list_instances"));
            JsonArray instances = discovery["value"]!["instances"]!.AsArray();
            Assert.Multiple(() =>
            {
                Assert.That(
                    discovery["value"]!["connectedInstanceId"]!.GetValue<string>(),
                    Is.EqualTo(first.InstanceId)
                );
                Assert.That(
                    instances.Select(info => info!["instanceId"]!.GetValue<string>()),
                    Is.EquivalentTo(new[] { first.InstanceId, second.InstanceId })
                );
                Assert.That(
                    instances.Single(info => info!["instanceId"]!.GetValue<string>() == second.InstanceId)![
                        "sceneName"
                    ]!.GetValue<string>(),
                    Is.EqualTo("second")
                );
            });

            Success(await client.CallToolAsync("list_scenes", Target(first)));
            Success(await client.CallToolAsync("list_scenes", Target(second)));
            await Task.WhenAll(
                RenameAsync(client, second, secondScene, "second-edited"),
                RenameAsync(otherClient, first, firstScene, "first-edited")
            );
            Assert.Multiple(() =>
            {
                Assert.That(firstScene.Name.Value, Is.EqualTo("first-edited"));
                Assert.That(secondScene.Name.Value, Is.EqualTo("second-edited"));
            });

            Success(await client.CallToolAsync("undo", Target(second, secondScene)));
            Assert.Multiple(() =>
            {
                Assert.That(firstScene.Name.Value, Is.EqualTo("first-edited"));
                Assert.That(secondScene.Name.Value, Is.EqualTo("second"));
            });
            Success(await client.CallToolAsync("redo", Target(second, secondScene)));
            JsonObject remote = Payload(
                await client.CallToolAsync("read_document_summary", Target(second, secondScene))
            );
            JsonObject local = Payload(await client.CallToolAsync("read_document_summary", Target(first, firstScene)));
            Assert.Multiple(() =>
            {
                Assert.That(
                    remote["value"]!["rootId"]!.GetValue<string>(),
                    Is.EqualTo(secondScene.Id.Value.ToString())
                );
                Assert.That(local["value"]!["rootId"]!.GetValue<string>(), Is.EqualTo(firstScene.Id.Value.ToString()));
            });
        }
        finally
        {
            await second.StopAsync();
            await first.StopAsync();
            await firstEditor.CloseTabItem(firstEditor.SelectedTabItem.Value!, saveChanges: false);
            await secondEditor.CloseTabItem(secondEditor.SelectedTabItem.Value!, saveChanges: false);
            Directory.Delete(directory, true);
        }
    }

    [AvaloniaTest]
    public async Task Stopped_instance_and_reused_port_never_redirect_an_edit_to_a_replacement()
    {
        await TestReset.ResetShellAsync();
        string directory = CreateDirectory("beutl-instance-tests-");
        var editor = new EditorService(TestShell.Extensions, TestShell.MainViewModel.AppServices, TestShell.Sessions);
        Scene scene = OpenScene(editor, directory, "replacement");
        await using var first = CreateHost(
            new EditorService(TestShell.Extensions, TestShell.MainViewModel.AppServices, TestShell.Sessions),
            directory,
            AgentHostInstanceTestWorker.Token
        );
        await using var second = CreateHost(
            new EditorService(TestShell.Extensions, TestShell.MainViewModel.AppServices, TestShell.Sessions),
            directory,
            AgentHostInstanceTestWorker.Token
        );
        try
        {
            await first.StartAsync();
            await second.StartAsync();
            await using McpClient client = await ConnectAsync(first);
            string registrationPath = Path.Combine(directory, second.InstanceId + ".json");
            string staleRegistration = File.ReadAllText(registrationPath);
            int port = second.EndpointUri!.Port;
            await second.StopAsync();
            Assert.That(File.Exists(registrationPath), Is.False);
            AssertError(await client.CallToolAsync("list_scenes", Target(second)), "instance_unavailable");

            await using var replacement = CreateHost(editor, directory, AgentHostInstanceTestWorker.Token, port);
            await replacement.StartAsync();
            Assert.That(replacement.EndpointUri!.Port, Is.EqualTo(port));
            File.WriteAllText(registrationPath, staleRegistration); // Simulate a crashed host's leftover entry.
            Success(await client.CallToolAsync("list_scenes", Target(replacement)));
            var arguments = Target(second, scene);
            arguments["patch"] = new JsonObject { ["Id"] = scene.Id.Value.ToString(), ["Name"] = "wrong-instance" };
            arguments["schemaVersion"] = "1";
            AssertError(await client.CallToolAsync("apply_edit", arguments), "instance_unavailable");
            Assert.That(scene.Name.Value, Is.EqualTo("replacement"));
            Assert.That(File.Exists(registrationPath), Is.False);
            JsonArray instances = Payload(await client.CallToolAsync("list_instances"))["value"]![
                "instances"
            ]!.AsArray();
            Assert.That(
                instances.Select(info => info!["instanceId"]!.GetValue<string>()),
                Is.EquivalentTo(new[] { first.InstanceId, replacement.InstanceId })
            );
            await replacement.StopAsync();
        }
        finally
        {
            await second.StopAsync();
            await first.StopAsync();
            await editor.CloseTabItem(editor.SelectedTabItem.Value!, saveChanges: false);
            Directory.Delete(directory, true);
        }
    }

    [AvaloniaTest]
    public async Task Routing_validates_arguments_and_authenticates_instance_discovery()
    {
        await TestReset.ResetShellAsync();
        string directory = CreateDirectory("beutl-instance-tests-");
        await using var first = CreateHost(
            new EditorService(TestShell.Extensions, TestShell.MainViewModel.AppServices, TestShell.Sessions),
            directory,
            AgentHostInstanceTestWorker.Token
        );
        await using var second = CreateHost(
            new EditorService(TestShell.Extensions, TestShell.MainViewModel.AppServices, TestShell.Sessions),
            directory,
            AgentHostInstanceTestWorker.Token
        );
        try
        {
            await first.StartAsync();
            await second.StartAsync();
            await using McpClient client = await ConnectAsync(first);
            AssertError(
                await client.CallToolAsync(
                    "read_operation_status",
                    new Dictionary<string, object?> { ["instanceId"] = 42 }
                ),
                "validation_rejected"
            );
            AssertError(
                await client.CallToolAsync(
                    "read_operation_status",
                    new Dictionary<string, object?> { ["instanceId"] = "not-an-id" }
                ),
                "validation_rejected"
            );
            var unknown = Target(second);
            unknown["unexpected"] = true;
            AssertError(await client.CallToolAsync("read_operation_status", unknown), "validation_rejected");
            Success(await client.CallToolAsync("read_operation_status", Target(first)));
            Success(await client.CallToolAsync("read_operation_status", Target(second)));

            using var http = new HttpClient();
            Uri infoUri = new(first.EndpointUri!, "/agent-host");
            using HttpResponseMessage rejected = await http.GetAsync(infoUri);
            Assert.That(rejected.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", first.Token);
            http.DefaultRequestHeaders.Add(AgentHostInstanceRouter.InstanceHeader, second.InstanceId);
            using HttpResponseMessage wrongInstance = await http.GetAsync(infoUri);
            Assert.That(wrongInstance.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
        }
        finally
        {
            await second.StopAsync();
            await first.StopAsync();
            Directory.Delete(directory, true);
        }
    }

    [Test]
    public void Registry_ignores_malformed_remote_and_reused_process_registrations()
    {
        string directory = CreateDirectory("beutl-instance-tests-");
        var registry = new AgentHostInstanceRegistry(directory);
        string instanceId = Guid.NewGuid().ToString("N");
        try
        {
            using IDisposable lease = registry.Register(instanceId, new Uri("http://127.0.0.1:59737/mcp"));
            Assert.That(registry.Read().Select(entry => entry.InstanceId), Is.EqualTo(new[] { instanceId }));
            string validPath = Path.Combine(directory, instanceId + ".json");
            JsonObject registration = JsonNode.Parse(File.ReadAllText(validPath))!.AsObject();
            Assert.That(registration.ContainsKey("token"), Is.False);
            registration["endpointUri"] = "http://example.com/mcp";
            File.WriteAllText(validPath, registration.ToJsonString());
            File.WriteAllText(Path.Combine(directory, "broken.json"), "{");
            Assert.That(registry.Read(), Is.Empty);
            registration["endpointUri"] = "http://127.0.0.1:59737/mcp";
            registration["processStartTime"] = 0;
            File.WriteAllText(validPath, registration.ToJsonString());
            Assert.That(registry.Read(), Is.Empty);
            Assert.That(File.Exists(validPath), Is.False);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Test]
    public void Registry_republishes_the_tools_version_and_removes_the_updated_registration_on_dispose()
    {
        string directory = CreateDirectory("beutl-instance-tests-");
        var registry = new AgentHostInstanceRegistry(directory);
        string instanceId = Guid.NewGuid().ToString("N");
        try
        {
            AgentHostInstanceLease lease = registry.Register(instanceId, new Uri("http://127.0.0.1:59737/mcp"));
            AgentHostInstanceRegistration registered = registry.Read().Single();
            Assert.That(registered.ToolsVersion, Is.EqualTo(0));
            lease.UpdateTools(2);
            Assert.That(registry.Read().Single(), Is.EqualTo(registered with { ToolsVersion = 2 }));
            lease.Dispose();
            Assert.That(registry.Read(), Is.Empty);
            Assert.That(Directory.GetFiles(directory), Is.Empty);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Test]
    public void Pruning_and_old_leases_preserve_a_replaced_registration()
    {
        string directory = CreateDirectory("beutl-instance-tests-");
        var registry = new AgentHostInstanceRegistry(directory);
        string instanceId = Guid.NewGuid().ToString("N");
        try
        {
            using IDisposable lease = registry.Register(instanceId, new Uri("http://127.0.0.1:59737/mcp"));
            AgentHostInstanceRegistration original = registry.Read().Single();
            AgentHostInstanceRegistration replacement = original with
            {
                EndpointUri = new Uri("http://127.0.0.1:59738/mcp"),
            };
            string path = Path.Combine(directory, instanceId + ".json");
            File.WriteAllText(
                path,
                JsonSerializer.Serialize(replacement, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            );
            registry.RemoveIfUnchanged(original);
            lease.Dispose();
            Assert.That(registry.Read().Single(), Is.EqualTo(replacement));
            Assert.That(Directory.GetFiles(directory), Has.Length.EqualTo(1));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Test]
    public void Directory_read_permission_errors_return_no_peers_and_preserve_registrations()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Unix directory permissions are unavailable on Windows.");
            return;
        }
        string directory = CreateDirectory("beutl-instance-tests-");
        var registry = new AgentHostInstanceRegistry(directory);
        UnixFileMode permissions = File.GetUnixFileMode(directory);
        try
        {
            using IDisposable lease = registry.Register(
                Guid.NewGuid().ToString("N"),
                new Uri("http://127.0.0.1:59737/mcp")
            );
            try
            {
                File.SetUnixFileMode(directory, UnixFileMode.UserExecute);
                Assert.That(registry.Read(), Is.Empty);
            }
            finally
            {
                File.SetUnixFileMode(directory, permissions);
            }
            Assert.That(registry.Read(), Has.Count.EqualTo(1));
        }
        finally
        {
            File.SetUnixFileMode(directory, permissions);
            Directory.Delete(directory, true);
        }
    }

    // Agents may work on the files of a project that a running editor has loaded, through a file session or their own
    // tools (#4939). The file session names the instance that has the project, and reload_from_disk there makes that
    // editor read what was saved, as one edit that undo takes back.
    [AvaloniaTest]
    public async Task A_file_session_on_a_loaded_project_names_the_instance_whose_editor_reloads_the_files()
    {
        await TestReset.ResetShellAsync();
        string directory = CreateDirectory("beutl-instance-tests-");
        string backgroundFile = TwoMainWindows.WriteProject("loaded-background");
        string shownFile = TwoMainWindows.WriteProject("loaded-shown");
        await TestShell.Project.OpenProject(backgroundFile);
        await TestShell.Project.OpenProject(shownFile);
        HeadlessTestHelpers.Settle();
        Scene shownScene = TestShell.Project.CurrentProject.Value!.Items.OfType<Scene>().Single();
        string originalName = shownScene.Name.Value;
        await using AgentHostEndpoint host = CreateHost(TestShell.Editor, directory, AgentHostInstanceTestWorker.Token);
        try
        {
            await host.StartAsync();
            await using AgentServerHarness server = await AgentServerHarness.StartAsync(directory);
            McpClient client = server.Client;

            JsonObject opened = Success(
                await client.CallToolAsync("open_project", new Dictionary<string, object?> { ["path"] = shownFile })
            );
            Success(
                await client.CallToolAsync(
                    "apply_edit",
                    new Dictionary<string, object?>
                    {
                        ["schemaVersion"] = "1",
                        ["patch"] = new JsonObject
                        {
                            ["Name"] = "edited-in-a-file-session",
                            ["Elements"] = new JsonArray(
                                new JsonObject
                                {
                                    ["$type"] = "[Beutl.ProjectSystem]:Element",
                                    ["Start"] = "00:00:00",
                                    ["Length"] = "00:00:04",
                                }
                            ),
                        },
                    }
                )
            );
            Success(await client.CallToolAsync("save_project"));
            (string Name, int Elements) beforeReload = (shownScene.Name.Value, shownScene.Children.Count);
            var target = new Dictionary<string, object?>
            {
                ["instanceId"] = host.InstanceId,
                ["sceneId"] = shownScene.Id.Value.ToString(),
            };
            JsonObject reloaded = Success(await client.CallToolAsync("reload_from_disk", target));
            (string Name, int Elements) afterReload = (shownScene.Name.Value, shownScene.Children.Count);
            Success(await client.CallToolAsync("undo", target));
            JsonObject background = Success(
                await client.CallToolAsync(
                    "open_project",
                    new Dictionary<string, object?> { ["path"] = backgroundFile }
                )
            );
            JsonObject instance = Success(await client.CallToolAsync("list_instances"))["instances"]!
                .AsArray()
                .Single()!
                .AsObject();

            Assert.Multiple(() =>
            {
                Assert.That(opened["source"]!.GetValue<string>(), Is.EqualTo("File"));
                Assert.That(Warnings(opened), Has.Some.Contains($"instanceId '{host.InstanceId}'"));
                Assert.That(Warnings(opened), Has.Some.Contains("reload_from_disk"));
                Assert.That(Warnings(background), Has.Some.Contains(host.InstanceId));
                Assert.That(
                    beforeReload,
                    Is.EqualTo((originalName, 0)),
                    "The editor keeps its own copy until it reads the files again."
                );
                Assert.That(reloaded["changeCount"]!.GetValue<int>(), Is.GreaterThan(0));
                Assert.That(afterReload, Is.EqualTo(("edited-in-a-file-session", 1)));
                Assert.That(
                    (shownScene.Name.Value, shownScene.Children.Count),
                    Is.EqualTo((originalName, 0)),
                    "Undo takes the reload back."
                );
                Assert.That(
                    instance["projects"]!.AsArray().Select(project => project!["projectPath"]!.GetValue<string>()),
                    Is.EquivalentTo(new[] { backgroundFile, shownFile })
                );
            });
        }
        finally
        {
            await host.StopAsync();
            Directory.Delete(directory, true);
        }

        static string[] Warnings(JsonObject response) =>
            [.. response["warnings"]!.AsArray().Select(warning => warning!.GetValue<string>())];
    }

    private static Dictionary<string, object?> Target(AgentHostEndpoint endpoint, Scene? scene = null)
    {
        var arguments = new Dictionary<string, object?> { ["instanceId"] = endpoint.InstanceId };
        if (scene is not null)
            arguments["sceneId"] = scene.Id.Value.ToString();
        return arguments;
    }

    private static async Task RenameAsync(McpClient client, AgentHostEndpoint endpoint, Scene scene, string name)
    {
        var arguments = Target(endpoint, scene);
        arguments["patch"] = new JsonObject { ["Id"] = scene.Id.Value.ToString(), ["Name"] = name };
        arguments["schemaVersion"] = "1";
        Success(await client.CallToolAsync("apply_edit", arguments));
    }

    // The installed MCP server, wired like Program.cs but over an in-memory stdio pair and pointed
    // at the test registry and token; the Beutl instances it routes to are real separate processes.
    private sealed class AgentServerHarness(
        IHost host,
        McpClient client,
        Task watch,
        CancellationTokenSource cancellation,
        IReadOnlyList<Stream> streams
    ) : IAsyncDisposable
    {
        public McpClient Client => client;

        // optionalSkillGroups stand for the groups the launcher names (AgentToolkitOptionalGroups.EnvironmentVariable).
        public static async Task<AgentServerHarness> StartAsync(
            string registryDirectory,
            TimeSpan? watchInterval = null,
            IReadOnlySet<string>? optionalSkillGroups = null
        )
        {
            var serverInput = new AnonymousPipeServerStream(PipeDirection.In);
            var serverOutput = new AnonymousPipeServerStream(PipeDirection.Out);
            var clientOutput = new AnonymousPipeClientStream(PipeDirection.Out, serverInput.ClientSafePipeHandle);
            var clientInput = new AnonymousPipeClientStream(PipeDirection.In, serverOutput.ClientSafePipeHandle);

            HostApplicationBuilder builder = Host.CreateApplicationBuilder();
            builder.Logging.ClearProviders();
            builder.Services.AddAgentToolkitServer(registryDirectory);
            builder.Services.AddSingleton(
                new LiveMcpBroker(new AgentHostInstanceRegistry(registryDirectory), () =>
                    AgentHostInstanceTestWorker.Token
                )
            );
            builder
                .Services.AddMcpServer()
                .WithStreamServerTransport(serverInput, serverOutput)
                .WithAgentToolkitTools(optionalSkillGroups);
            IHost host = builder.Build();
            await host.StartAsync();

            var cancellation = new CancellationTokenSource();
            Task watch = host
                .Services.GetRequiredService<LiveMcpBroker>()
                .WatchAsync(watchInterval ?? TimeSpan.FromMilliseconds(200), cancellation.Token);
            McpClient client = await McpClient.CreateAsync(new StreamClientTransport(clientOutput, clientInput));
            return new AgentServerHarness(
                host,
                client,
                watch,
                cancellation,
                [serverInput, serverOutput, clientOutput, clientInput]
            );
        }

        public async ValueTask DisposeAsync()
        {
            await client.DisposeAsync();
            cancellation.Cancel();
            try
            {
                await watch.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception) { }
            await host.StopAsync();
            host.Dispose();
            foreach (Stream stream in streams)
                await stream.DisposeAsync();
            cancellation.Dispose();
        }
    }

    private sealed class Worker(Process process, JsonObject ready, Task<string> errors) : IAsyncDisposable
    {
        private readonly Task<string> _remainingOutput = process.StandardOutput.ReadToEndAsync();

        public Process Process => process;
        public string InstanceId => ready["InstanceId"]!.GetValue<string>();
        public string SceneId => ready["SceneId"]!.GetValue<string>();
        public Uri EndpointUri => new(ready["EndpointUri"]!.GetValue<string>());

        public static async Task<Worker> StartAsync(string directory, string name, int preferredPort)
        {
            var info = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (
                string argument in new[]
                {
                    typeof(AgentHostInstanceTests).Assembly.Location,
                    "--agent-host-instance",
                    directory,
                    name,
                    preferredPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
                }
            )
                info.ArgumentList.Add(argument);
            Process process = Process.Start(info)!;
            Task<string> errors = process.StandardError.ReadToEndAsync();
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                while (await process.StandardOutput.ReadLineAsync(deadline.Token) is { } line)
                {
                    if (line.StartsWith(AgentHostInstanceTestWorker.ReadyPrefix, StringComparison.Ordinal))
                        return new Worker(
                            process,
                            JsonNode.Parse(line[AgentHostInstanceTestWorker.ReadyPrefix.Length..])!.AsObject(),
                            errors
                        );
                }
                await process.WaitForExitAsync();
                throw new InvalidOperationException(
                    $"Instance worker exited before startup (exit {process.ExitCode}): " + await errors
                );
            }
            catch
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                process.Dispose();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (!process.HasExited)
            {
                await process.StandardInput.WriteLineAsync("stop");
                await process.StandardInput.FlushAsync();
                try
                {
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (TimeoutException)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                }
            }
            string error = await errors;
            await _remainingOutput;
            if (!string.IsNullOrWhiteSpace(error))
                TestContext.WriteLine(error);
            process.Dispose();
        }
    }
}
