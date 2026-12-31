using System.Globalization;
using System.Text.Json;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Extensions;
using Beutl.AgentToolkit.Feedback;
using Beutl.AgentToolkit.Installation;
using Beutl.AgentToolkit.Live;
using Beutl.AgentToolkit.NodeGraphs;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tools;
using Beutl.AgentToolkit.Workspace;
using Beutl.Configuration;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Media.Decoding;
using Beutl.RuntimeComponents;
using Beutl.Services;
using Beutl.Speech;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Extensions.Skills;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit;

// The one MCP server agents install: headless editing of project files, plus live forwarding to
// the running Beutl editors of the profile whenever a call names an instanceId.
public static class AgentToolkitMcpServer
{
    public static IServiceCollection AddAgentToolkitServer(
        this IServiceCollection services, string profileDirectory, Guid? agentThreadId = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(profileDirectory);

        var configuration = new GlobalConfiguration();
        // Without this computer's shared media folders, a file session would look for beutl-media: references in the
        // default folders only.
        ProfileSharedMediaFolders.Read(configuration.EditorConfig, profileDirectory);
        var decoders = new DecoderRegistry(configuration.ExtensionConfig);
        var fonts = new Beutl.Media.FontManager(configuration.FontConfig);
        var components = new RuntimeComponentManager();

        // Without the decoders the app registers at startup, every video, sound and animated image
        // would render as offline media and analyze_audio_rhythm could not open any file.
        DecoderRegistration.EnsureRegistered(decoders, components);
        // Without the app's fallback fonts, CJK and emoji in a font that lacks them would render as boxes.
        // The editor sets CurrentUICulture from its language setting; this server follows the system's, the setting's default.
        Beutl.Media.BundledFonts.Apply(fonts, CultureInfo.CurrentUICulture);
        // The app registers its built-in nodes at startup; without them list_node_types and edit_node_graph know none.
        NodeTypeCatalog.EnsureBuiltInNodesRegistered();

        services
            .AddSingleton(configuration)
            .AddSingleton(fonts)
            .AddSingleton(decoders)
            // Made here, so that the end of the server stops a download that is under way.
            .AddSingleton(_ => components)
            .AddSingleton(_ => TranscriptionService.Create(components, () => decoders))
            .AddSingleton(_ => new ObjectTemplateService(
                new SceneRenderServices(fonts, decoders, configuration.EditorConfig, configuration.ProxyStoreConfig),
                Path.Combine(profileDirectory, "templates")))
            .AddSingleton(_ => TypeRegistration.CreateLibraryService())
            .AddSingleton<SchemaGenerator>()
            .AddSingleton<IOutputOperationLeaseProvider>(StandaloneOutputOperationLeaseProvider.Instance)
            .AddSingleton<IExportObserver>(UnobservedExports.Instance)
            .AddSingleton<IExportPresets>(new ProfileExportPresets(HomeLayout.GetPath(profileDirectory, HomeLayout.OutputPresets)))
            .AddAgentToolkitRendering()
            .AddSingleton<FileSessionSource>()
            .AddSingleton<IProjectSessionGateway, FileProjectSessionGateway>()
            .AddSingleton(new ProjectTemplateLocation(profileDirectory))
            .AddSingleton<AgentSessionManager>()
            .AddSingleton(_ => FeedbackClient.CreateDefault());

        services.AddSingleton(provider => LiveMcpBroker.CreateForProfile(
            profileDirectory, provider.GetService<ILoggerFactory>()?.CreateLogger<LiveMcpBroker>(), agentThreadId));
        // File sessions leave the projects that a running Beutl has loaded to its live tools.
        services.AddSingleton<ILoadedProjectLocator>(provider => provider.GetRequiredService<LiveMcpBroker>());
        services.AddOptions<McpServerOptions>()
            .Configure<LiveMcpBroker>((options, broker) => broker.ConfigureServer(options))
            // Asked for as the server starts, as what nobody has asked for is not disposed at its end.
            .Configure<RuntimeComponentManager>(static (_, _) => { });

        // The tools of the installed packages' extensions, loaded as the server starts. They are added after the built-in
        // tools, which win a name collision, and run here without an editor; calls that name an instanceId still go to the
        // editor, which has the same tools with its editor.
        services.AddSingleton(provider => HeadlessExtensionTools.Load(
            profileDirectory,
            provider.GetRequiredService<GlobalConfiguration>(),
            provider.GetRequiredService<LibraryService>(),
            provider.GetRequiredService<RuntimeComponentManager>(),
            provider.GetService<ILoggerFactory>()));
        services.AddSingleton<IExtensionCapabilitySource>(provider => provider.GetRequiredService<HeadlessExtensionTools>().Catalog);
        // open_project and the render tools name the installed package that holds the type of an object this host could not load.
        services.AddSingleton<IInstalledExtensionPackages>(provider => provider.GetRequiredService<HeadlessExtensionTools>());
        services.AddSingleton<IExtensionEncoders>(provider => provider.GetRequiredService<HeadlessExtensionTools>());
        services.AddOptions<McpServerOptions>()
            .PostConfigure<HeadlessExtensionTools>((options, tools) => tools.Catalog.AddTo(options));
        return services;
    }

    // optionalSkillGroups are the optional skills to serve too (AgentToolkitOptionalGroups); none when null.
    public static IMcpServerBuilder WithAgentToolkitTools(
        this IMcpServerBuilder builder, IReadOnlySet<string>? optionalSkillGroups = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder
            .WithRequestFilters(filters =>
            {
                LiveMcpBroker.AddFilters(filters);
                filters.AddFontRefreshFilter();
                filters.AddToolkitCallToolErrorFilter();
            })
            .WithTools<LiveInstanceTools>(ToolResultExtensions.ToolSerializerOptions)
            .WithSharedAgentToolkitTools()
            .WithAgentToolkitSkills(optionalSkillGroups);
    }

    // Serves the bundled skills as skill:// resources: those outside an optional group, and those of optionalGroups
    // (AgentToolkitOptionalGroups); none of the optional ones when null. get_started recommends the same skills.
    public static IMcpServerBuilder WithAgentToolkitSkills(
        this IMcpServerBuilder builder, IReadOnlySet<string>? optionalGroups = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        optionalGroups ??= AgentToolkitOptionalGroups.None;
        builder.Services.AddSingleton(new AgentToolkitServedSkills(optionalGroups));

#pragma warning disable MCPEXP005 // The SDK marks its Skills extension experimental.
        var packages = BundledAgentToolkitAssets.Load()
            .Where(asset => asset.Kind == AgentToolkitAssetKind.Skill)
            .Offered(optionalGroups)
            .GroupBy(asset => asset.RelativePath.Split('/', 2)[0], StringComparer.Ordinal)
            .Select(skill => McpServerSkillPackage.Create(
                skill.Select(asset => McpServerSkillFile.FromText(
                    asset.RelativePath[(skill.Key.Length + 1)..], asset.Content)),
                new McpServerSkillPackageCreateOptions { Uri = GetSkillUri(skill.Key) }));

        return builder.WithSkillPackages(packages);
#pragma warning restore MCPEXP005
    }

    internal static string GetSkillUri(string name) => $"skill://beutl/{Uri.EscapeDataString(name)}/SKILL.md";

    // The services and tools both hosts share; each host adds its own lease provider, export observer, sessions and tools.
    public static IServiceCollection AddAgentToolkitRendering(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services
            .AddSingleton<DestructiveGuard>()
            .AddSingleton<StillRenderer>()
            .AddSingleton<StoryboardRenderer>()
            .AddSingleton<FrameDifferenceAnalyzer>()
            .AddSingleton<EncoderRegistration>()
            .AddSingleton<VideoExporter>()
            .AddSingleton<RenderJobManager>()
            .AddSingleton<TranscriptionJobs>();
    }

    // serializerOptions are those of the host's other tools, when it has its own (CreateToolSerializerOptions).
    public static IMcpServerBuilder WithSharedAgentToolkitTools(
        this IMcpServerBuilder builder, JsonSerializerOptions? serializerOptions = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        serializerOptions ??= ToolResultExtensions.ToolSerializerOptions;
        return builder
            .WithTools<SessionTools>(serializerOptions)
            .WithTools<SceneTools>(serializerOptions)
            .WithTools<VersionControlTools>(serializerOptions)
            .WithTools<QueryTools>(serializerOptions)
            .WithTools<EditTools>(serializerOptions)
            .WithTools<MarkerTools>(serializerOptions)
            .WithTools<TimelineEditTools>(serializerOptions)
            .WithTools<ElementTemplateTools>(serializerOptions)
            .WithTools<NodeGraphTools>(serializerOptions)
            .WithTools<Scene3DTools>(serializerOptions)
            .WithTools<HistoryTools>(serializerOptions)
            .WithTools<MissingMediaTools>(serializerOptions)
            .WithTools<ProjectAssetTools>(serializerOptions)
            .WithTools<MediaProbeTools>(serializerOptions)
            .WithTools<SubtitleTools>(serializerOptions)
            .WithTools<TranscriptTools>(serializerOptions)
            .WithTools<FeedbackTools>(serializerOptions)
            .WithTools<RenderTools>(serializerOptions);
    }
}

// The optional skill groups a server serves (AgentToolkitMcpServer.WithAgentToolkitSkills), which get_started
// recommends too.
public sealed record AgentToolkitServedSkills(IReadOnlySet<string> OptionalGroups);
