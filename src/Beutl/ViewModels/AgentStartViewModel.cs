using Beutl.AgentHost;
using Beutl.Agents;
using Beutl.Configuration;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.DockLayoutTab;
using Beutl.Editor.VersionControl;
using Beutl.Logging;
using Beutl.Services;
using Beutl.ViewModels.Dialogs;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.ViewModels;

// An entry of the picker for the format of the project that a message on the start screen makes: a template's, one that is
// left to the agent, or the heading over a group.
internal sealed record ProjectFormatChoice(ProjectTemplateItem? Template = null, string? Heading = null)
{
    public bool IsHeading => Heading is not null;

    public string Name => Heading ?? Template?.Name ?? Strings.StartScreen_OpenFormat;

    public string? FrameSize => Template is { } template ? $"{template.Width} × {template.Height}" : null;

    public string Description => Template?.Summary ?? Strings.StartScreen_OpenFormat_Description;
}

// The start screen on a PC with an agent: a message in its middle makes a project, whose Agent tab goes on with it.
internal sealed class AgentStartViewModel : IDisposable
{
    private readonly ILogger _logger = Log.CreateLogger<AgentStartViewModel>();
    private readonly IAgentWorkspaceHost _host;
    private readonly EditorService _editors;
    private readonly GlobalConfiguration _configuration;
    private readonly NewProjectCreator _creator;
    private readonly ProjectTemplateLibrary _templates;
    private readonly IReadOnlyList<ProjectFormatChoice> _builtInFormats;

    // draftFolder is Beutl's own folder or one in it, where no project's settings of the agents have a say. It need not exist.
    public AgentStartViewModel(
        IAgentWorkspaceHost host, string draftFolder, ProjectService projects, EditorService editors,
        IProjectVersionControlInitializer versionControl, GlobalConfiguration configuration, ProjectTemplateLibrary templates)
    {
        _host = host;
        _editors = editors;
        _configuration = configuration;
        _creator = new NewProjectCreator(projects, versionControl);
        _templates = templates;
        DraftFolder = draftFolder;
        Composer = new AgentTabViewModel(host, draftFolder, StartProjectAsync);

        _builtInFormats = [new ProjectFormatChoice(), .. Group(ProjectTemplateItem.CreateBuiltIn(), Strings.BuiltIn)];
        Formats.Value = _builtInFormats;
        Format.Value = _builtInFormats[0];
    }

    public AgentTabViewModel Composer { get; }

    public string DraftFolder { get; }

    // Whether the start screen has the composer. What the last look at this PC found holds until another one has ended, so
    // the screen does not change its layout at each launch.
    public IProperty<bool> IsShown => _host.HasAgent;

    public ReactivePropertySlim<IReadOnlyList<ProjectFormatChoice>> Formats { get; } = new([]);

    public ReactivePropertySlim<ProjectFormatChoice?> Format { get; } = new();

    // Each time the start screen comes into sight, and when it gets the composer there.
    public async Task OnShownAsync()
    {
        try
        {
            if (!IsShown.Value)
            {
                // The composer has the login shell run to find the agents. Someone who has none is spared that.
                IReadOnlyList<AgentProviderDescriptor> providers = _host.GetProviders();
                if (await Task.Run(() => providers.Any(_host.Runtime.IsProviderInUsualPlace)))
                    IsShown.Value = true;
                return;
            }

            _ = Composer.InitializeAsync();
            _ = Composer.LookForAgentsAsync();
            // The user can have saved a template since the last time.
            await LoadTemplatesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to prepare the composer of the start screen.");
        }
    }

    public void Dispose() => Composer.Dispose();

    private static IEnumerable<ProjectFormatChoice> Group(IReadOnlyList<ProjectTemplateItem> templates, string heading)
        => templates.Count == 0 ? []
            : [new ProjectFormatChoice(Heading: heading), .. templates.Select(template => new ProjectFormatChoice(template))];

    private async Task LoadTemplatesAsync()
    {
        IReadOnlyList<ProjectTemplateItem> templates = await _templates.LoadAsync(CancellationToken.None);
        // A list that is replaced lets go of its selection.
        string? chosen = Format.Value?.Template?.Id;
        Formats.Value = [.. _builtInFormats, .. Group(templates, Strings.ProjectTemplates_Mine)];
        Format.Value = Formats.Value.FirstOrDefault(format => format.Template?.Id == chosen) ?? _builtInFormats[0];
    }

    private async Task<bool> StartProjectAsync(AgentProjectStart start, CancellationToken cancellationToken)
    {
        ProjectTemplateItem? chosen = Format.Value?.Template;
        ProjectTemplateItem template = chosen
            ?? ProjectTemplateItem.CreateBuiltIn().First(item => item.Id == ProjectTemplateItem.DefaultId);
        string location = CreateNewProjectViewModel.GetDefaultLocation(_configuration);
        string name = await NewDocumentValidation.AskDiskAsync(
            () => ProjectNaming.FindFree(location, start.Text, cancellationToken), cancellationToken);
        bool tracksHistory = _configuration.VersionControlConfig.EnableForNewProjects.Value
            && await _creator.CanTrackHistoryAsync();

        AgentThreadMetadata? thread = null;
        Project? project = await _creator.CreateAsync(NewProject.FromTemplate(template, name, location) with
        {
            Layout = DockLayoutOption.ForBuiltIn(BuiltInDockLayout.Agent),
            TracksHistory = tracksHistory,
            Written = async written =>
                thread = await start.CreateThreadAsync(_host, written.Uri!.LocalPath, CancellationToken.None),
        });
        if (project is null || thread is null)
            return false;

        // The next message starts out like the first.
        Format.Value = _builtInFormats[0];
        await start.SendAsync(_host, project.Uri!.LocalPath, thread, AgentRequestEditor.EditorsOf(_editors, project).FirstOrDefault(),
            leavesFormatOpen: chosen is null, CancellationToken.None);
        return true;
    }
}
