using System.Collections.ObjectModel;
using Avalonia;
using Beutl.Configuration;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.DockLayoutTab;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.VersionControl;
using Beutl.Logging;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.ViewModels.Dock;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.ViewModels.Dialogs;

public sealed class CreateNewProjectViewModel : NewDocumentViewModel, IDisposable
{
    private static readonly IReadOnlyList<int> s_sampleRates = [44100, 48000, 96000];

    private readonly ILogger _logger = Log.CreateLogger<CreateNewProjectViewModel>();
    private readonly CompositeDisposable _disposables = [];
    private readonly ProjectService _projectService;
    private readonly GlobalConfiguration _configuration;
    private readonly IProjectVersionControlInitializer _versionControlInitializer;
    private readonly ProjectTemplateLibrary? _templateLibrary;
    private readonly List<ProjectTemplateItem> _userTemplates = [];
    private DockLayoutOption? _templateLayout;

    // A user template taken off the list whose file stays until the deletion is final, so it can be put back:
    // whether it was selected, and what the list selected in its place.
    private (ProjectTemplateItem Template, ProjectTemplateItem? SelectedInstead)? _pendingDeletion;

    // The built-in layout the selected template opens in, when it keeps no arrangement of its own.
    private BuiltInDockLayout? _templateBuiltIn;

    // Whether the user picked a layout, which then stays when the size changes; until then the size picks it.
    private bool _layoutChosen;
    private bool _selectingLayout;

    internal CreateNewProjectViewModel(
        ProjectService projectService,
        IProjectVersionControlInitializer versionControlInitializer,
        GlobalConfiguration configuration,
        string? initialLocation = null,
        ProjectTemplateLibrary? templateLibrary = null,
        IEnumerable<DockLayoutPresetItem>? savedLayouts = null,
        Func<string, bool>? directoryExists = null,
        double windowWidth = 0
    )
        : base(initialLocation ?? GetDefaultLocation(configuration), "Project", directoryExists)
    {
        _configuration = configuration;
        _projectService = projectService ?? throw new ArgumentNullException(nameof(projectService));
        _versionControlInitializer = versionControlInitializer;
        _templateLibrary = templateLibrary;
        _ = DetectGitAsync();

        // The size editor takes the width and the height apart, while the checks the new-document dialogs share
        // read Size. Each follows the other; the second update of a change sets the value it already has.
        Width.SetValidateNotifyError(NewDocumentValidation.ValidatePositive);
        Height.SetValidateNotifyError(NewDocumentValidation.ValidatePositive);
        Width
            .CombineLatest(Height, (width, height) => new PixelSize(width, height))
            .Subscribe(size => Size.Value = size)
            .AddTo(_disposables);
        Size.Subscribe(size =>
            {
                Width.Value = size.Width;
                Height.Value = size.Height;
            })
            .AddTo(_disposables);

        AspectRatio = Width
            .CombineLatest(Height, AspectRatioText.Format)
            .ToReadOnlyReactivePropertySlim(string.Empty)
            .AddTo(_disposables);
        Destination = Location
            .CombineLatest(Name, (location, name) =>
                string.Format(
                    Strings.CreateNewProject_Destination,
                    Path.Combine(location ?? string.Empty, name ?? string.Empty) + Path.DirectorySeparatorChar
                )
            )
            .ToReadOnlyReactivePropertySlim(string.Empty)
            .AddTo(_disposables);

        BuiltInTemplates = ProjectTemplateItem.CreateBuiltIn();
        double agentShare = BuiltInDockLayouts.GetAgentShare(
            windowWidth,
            BeutlDockFactory.GetProjectListWidth(windowWidth, configuration.ViewConfig)
        );
        LayoutOptions = new ObservableCollection<DockLayoutOption>(
            BuiltInDockLayouts
                .All.Select(layout => DockLayoutOption.ForBuiltIn(layout, agentShare))
                .Concat((savedLayouts ?? DockLayoutPresetService.Instance.Items).Select(DockLayoutOption.ForPreset))
        );

        SelectedUserTemplate.Subscribe(t => OnTemplateSelectedInList(t)).AddTo(_disposables);
        SelectedBuiltInTemplate.Subscribe(t => OnTemplateSelectedInList(t)).AddTo(_disposables);
        SelectedLayout
            .Where(option => option is not null && !_selectingLayout)
            .Subscribe(_ => _layoutChosen = true)
            .AddTo(_disposables);
        Width
            .CombineLatest(Height)
            .Where(_ => !_layoutChosen)
            .Subscribe(_ => SelectLayoutAutomatically())
            .AddTo(_disposables);
        SearchText.Subscribe(_ => UpdateVisibleTemplates()).AddTo(_disposables);

        string? remembered = configuration.ViewConfig.LastProjectTemplate.Value;
        SelectedBuiltInTemplate.Value = BuiltInTemplates.FirstOrDefault(t => t.Id == remembered)
            ?? BuiltInTemplates.First(t => t.Id == ProjectTemplateItem.DefaultId);
        if (templateLibrary is not null)
            TemplatesLoading = LoadUserTemplatesAsync(templateLibrary, remembered);

        CanEditFormat = SelectedTemplate
            .Select(t => t is not { IsUserTemplate: true })
            .ToReadOnlyReactivePropertySlim(true)
            .AddTo(_disposables);

        Create.Subscribe(CreateAsync).AddTo(_disposables);
    }

    /// <summary>Gets the folder the project is created in, as the dialog shows it under the location.</summary>
    public ReadOnlyReactivePropertySlim<string> Destination { get; }

    /// <summary>Gets the width the size editor shows, which <see cref="NewDocumentViewModel.Size"/> follows.</summary>
    public ReactiveProperty<int> Width { get; } = new(1920);

    /// <summary>Gets the height the size editor shows, which <see cref="NewDocumentViewModel.Size"/> follows.</summary>
    public ReactiveProperty<int> Height { get; } = new(1080);

    /// <summary>Gets the shape of the frame, such as 16:9.</summary>
    public ReadOnlyReactivePropertySlim<string> AspectRatio { get; }

    public IReadOnlyList<int> SampleRates => s_sampleRates;

    /// <summary>
    /// Gets whether the size, frame rate and audio can be changed. A user template's scenes keep their own, so its
    /// values are only shown.
    /// </summary>
    public ReadOnlyReactivePropertySlim<bool> CanEditFormat { get; }

    public IReadOnlyList<ProjectTemplateItem> BuiltInTemplates { get; }

    /// <summary>Gets the built-in templates the search shows.</summary>
    public ObservableCollection<ProjectTemplateItem> VisibleBuiltInTemplates { get; } = [];

    /// <summary>Gets the user templates the search shows.</summary>
    public ObservableCollection<ProjectTemplateItem> VisibleUserTemplates { get; } = [];

    public ReactivePropertySlim<string> SearchText { get; } = new(string.Empty);

    public ReactivePropertySlim<bool> HasUserTemplates { get; } = new();

    /// <summary>Gets whether to tell how to add a user template: there is none, and no search hides one.</summary>
    public ReactivePropertySlim<bool> ShowsUserTemplatesHint { get; } = new(true);

    public ReactivePropertySlim<bool> ShowsUserTemplates { get; } = new();

    /// <summary>Gets whether the user templates' heading shows: over the templates, the hint, or a deletion.</summary>
    public ReactivePropertySlim<bool> ShowsUserSection { get; } = new(true);

    /// <summary>Gets what says that a user template was deleted, while the deletion can be undone; otherwise null.</summary>
    public ReactivePropertySlim<string?> TemplateDeletedMessage { get; } = new();

    public ReactivePropertySlim<bool> ShowsBuiltInTemplates { get; } = new(true);

    public ReactivePropertySlim<bool> ShowsNoMatch { get; } = new();

    // The lists select apart, as a list cannot select what it does not hold; the view model keeps one selected.
    public ReactivePropertySlim<ProjectTemplateItem?> SelectedBuiltInTemplate { get; } = new();

    public ReactivePropertySlim<ProjectTemplateItem?> SelectedUserTemplate { get; } = new();

    public ReactivePropertySlim<ProjectTemplateItem?> SelectedTemplate { get; } = new();

    public ObservableCollection<DockLayoutOption> LayoutOptions { get; }

    public ReactivePropertySlim<DockLayoutOption?> SelectedLayout { get; } = new();

    public ReactivePropertySlim<bool> TrackHistory { get; } = new();

    public ReactivePropertySlim<bool> IsGitAvailable { get; } = new();

    internal ProjectTemplateLibrary? TemplateLibrary => _templateLibrary;

    // Completes once the user templates are listed, for a test to wait for.
    internal Task TemplatesLoading { get; } = Task.CompletedTask;

    internal INotificationService Notifications => _projectService.Notifications;

    public void SwapSize()
    {
        (Width.Value, Height.Value) = (Height.Value, Width.Value);
    }

    /// <summary>Selects <paramref name="template"/> in whichever list holds it.</summary>
    public void SelectTemplate(ProjectTemplateItem template)
    {
        if (template.IsUserTemplate)
            SelectedUserTemplate.Value = template;
        else
            SelectedBuiltInTemplate.Value = template;
    }

    /// <summary>Takes <paramref name="template"/> off the list, after its file was deleted or renamed.</summary>
    private void RemoveUserTemplate(ProjectTemplateItem template)
    {
        _userTemplates.Remove(template);
        if (ReferenceEquals(SelectedTemplate.Value, template))
            SelectedBuiltInTemplate.Value = BuiltInTemplates.First(t => t.Id == ProjectTemplateItem.DefaultId);

        UpdateVisibleTemplates();
    }

    /// <summary>Puts <paramref name="template"/> on the list, such as a template renamed in place of the old one.</summary>
    internal void AddUserTemplate(ProjectTemplateItem template, bool select)
    {
        _userTemplates.Add(template);
        _userTemplates.Sort((x, y) => StringComparer.CurrentCultureIgnoreCase.Compare(x.Name, y.Name));
        UpdateVisibleTemplates();
        if (select)
            SelectTemplate(template);
    }

    // Renames the template's file, as the rename flyout of its card confirms name, and lists it under the new name.
    internal void RenameUserTemplate(ProjectTemplateItem template, string? name)
    {
        if (_templateLibrary is not { } library || string.IsNullOrWhiteSpace(name) || name.Trim() == template.Name)
            return;

        // A deleted template keeps its file, and so its name, until the deletion is final.
        FinishTemplateDeletion();
        bool selected = ReferenceEquals(SelectedTemplate.Value, template);
        if (library.Rename(template, name) is { } renamed)
        {
            RemoveUserTemplate(template);
            AddUserTemplate(renamed, selected);
        }
        else
        {
            Notifications.ShowError(Strings.Rename, MessageStrings.OperationFailed);
        }
    }

    /// <summary>
    /// Takes <paramref name="template"/> off the list. Its file is deleted once the deletion is final: when the dialog
    /// closes, or another template is deleted or renamed. Until then <see cref="UndoTemplateDeletion"/> puts it back.
    /// </summary>
    internal void DeleteUserTemplate(ProjectTemplateItem template)
    {
        if (!template.IsUserTemplate || !_userTemplates.Contains(template))
            return;

        FinishTemplateDeletion();
        bool selected = ReferenceEquals(SelectedTemplate.Value, template);
        _pendingDeletion = (template, null);
        TemplateDeletedMessage.Value = string.Format(Strings.ProjectTemplates_Deleted, template.Name);
        RemoveUserTemplate(template);
        if (selected)
            _pendingDeletion = (template, SelectedTemplate.Value);
    }

    /// <summary>Puts the template just deleted back on the list, and selects it again if it was selected.</summary>
    internal void UndoTemplateDeletion()
    {
        if (_pendingDeletion is not { } pending)
            return;

        _pendingDeletion = null;
        TemplateDeletedMessage.Value = null;
        // Only while the list still selects what it selected in its place: a template picked since stays picked.
        bool reselect = pending.SelectedInstead is { } instead && ReferenceEquals(SelectedTemplate.Value, instead);
        AddUserTemplate(pending.Template, reselect);
    }

    /// <summary>Deletes the file of the template just deleted, which can then no longer be put back.</summary>
    internal void FinishTemplateDeletion()
    {
        if (_pendingDeletion is not { } pending)
            return;

        _pendingDeletion = null;
        TemplateDeletedMessage.Value = null;
        UpdateVisibleTemplates();
        if (_templateLibrary?.Delete(pending.Template) == false)
        {
            Notifications.ShowError(Strings.Delete, MessageStrings.OperationFailed);
            // The file is still there, so is the template.
            AddUserTemplate(pending.Template, select: false);
        }
    }

    public void Dispose()
    {
        _disposables.Dispose();
    }

    private void OnTemplateSelectedInList(ProjectTemplateItem? template)
    {
        // A list that clears its selection, as the other list took it or the search hid the item, changes nothing.
        if (template is null || ReferenceEquals(template, SelectedTemplate.Value))
            return;

        if (template.IsUserTemplate)
            SelectedBuiltInTemplate.Value = null;
        else
            SelectedUserTemplate.Value = null;

        SelectedTemplate.Value = template;
        ApplyTemplate(template);
    }

    private void ApplyTemplate(ProjectTemplateItem template)
    {
        if (_templateLayout is not null)
        {
            // The template's layout goes with it; a layout picked over it stays picked.
            if (ReferenceEquals(SelectedLayout.Value, _templateLayout))
                _layoutChosen = false;

            LayoutOptions.Remove(_templateLayout);
            _templateLayout = null;
        }

        _templateBuiltIn = null;
        if (template.DockLayout is { } layout)
        {
            // A scene opens in the built-in layout its view state names only when it keeps no arrangement.
            if (layout["DockLayout"] is null && BuiltInDockLayouts.TryRead(layout, out BuiltInDockLayout? builtIn))
            {
                _templateBuiltIn = builtIn;
            }
            else
            {
                _templateLayout = DockLayoutOption.ForTemplate(layout);
                LayoutOptions.Insert(BuiltInDockLayouts.All.Count, _templateLayout);
            }

            _layoutChosen = false;
        }

        // The layout follows the size below unless it was picked.
        Width.Value = template.Width;
        Height.Value = template.Height;
        FrameRate.Value = template.FrameRate;
        SampleRate.Value = template.SampleRate;
        ChannelLayout.Value = template.ChannelLayout;
        if (!_layoutChosen)
            SelectLayoutAutomatically();
    }

    // The template's layout when it keeps one, otherwise the built-in layout for the size.
    private void SelectLayoutAutomatically()
    {
        if (LayoutOptions is null)
            return;

        BuiltInDockLayout builtIn = _templateBuiltIn ?? BuiltInDockLayouts.DefaultFor(Width.Value, Height.Value);
        DockLayoutOption? option = _templateLayout ?? LayoutOptions.FirstOrDefault(o => o.BuiltIn == builtIn);
        _selectingLayout = true;
        try
        {
            SelectedLayout.Value = option;
        }
        finally
        {
            _selectingLayout = false;
        }
    }

    private void UpdateVisibleTemplates()
    {
        string[] words = FontFamilySearchQuery
            .Normalize(SearchText.Value ?? string.Empty)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Sync(VisibleUserTemplates, _userTemplates.Where(t => t.Matches(words)));
        Sync(VisibleBuiltInTemplates, BuiltInTemplates.Where(t => t.Matches(words)));

        HasUserTemplates.Value = _userTemplates.Count > 0;
        ShowsUserTemplates.Value = VisibleUserTemplates.Count > 0;
        // A deletion that can be undone shows in place of the hint, which would say there was never a template.
        ShowsUserTemplatesHint.Value = _userTemplates.Count == 0 && words.Length == 0 && _pendingDeletion is null;
        ShowsUserSection.Value =
            ShowsUserTemplates.Value || ShowsUserTemplatesHint.Value || _pendingDeletion is not null;
        ShowsBuiltInTemplates.Value = VisibleBuiltInTemplates.Count > 0;
        ShowsNoMatch.Value = VisibleUserTemplates.Count == 0 && VisibleBuiltInTemplates.Count == 0;

        // A list that showed the selection again selects it again.
        if (SelectedTemplate.Value is { } selected)
        {
            if (selected.IsUserTemplate && VisibleUserTemplates.Contains(selected))
                SelectedUserTemplate.Value = selected;
            else if (!selected.IsUserTemplate && VisibleBuiltInTemplates.Contains(selected))
                SelectedBuiltInTemplate.Value = selected;
        }
    }

    // Makes target hold items, in order, removing and inserting only what changed, so a list keeps the selection
    // of an item it still shows.
    private static void Sync(ObservableCollection<ProjectTemplateItem> target, IEnumerable<ProjectTemplateItem> items)
    {
        ProjectTemplateItem[] wanted = [.. items];
        for (int i = target.Count - 1; i >= 0; i--)
        {
            if (!wanted.Contains(target[i]))
                target.RemoveAt(i);
        }

        for (int i = 0; i < wanted.Length; i++)
        {
            if (i < target.Count && ReferenceEquals(target[i], wanted[i]))
                continue;

            int existing = target.IndexOf(wanted[i]);
            if (existing >= 0)
                target.Move(existing, i);
            else
                target.Insert(i, wanted[i]);
        }
    }

    private async Task LoadUserTemplatesAsync(ProjectTemplateLibrary library, string? remembered)
    {
        // The remembered template is selected only while the dialog shows what it opened with: a template, format or
        // layout the user chose while the templates were read stays.
        ProjectTemplateItem? selectedAtStart = SelectedTemplate.Value;
        var formatAtStart = (Size.Value, FrameRate.Value, SampleRate.Value, ChannelLayout.Value);
        try
        {
            IReadOnlyList<ProjectTemplateItem> templates = await library.LoadAsync(CancellationToken.None);
            _userTemplates.AddRange(templates);
            UpdateVisibleTemplates();
            if (
                templates.FirstOrDefault(t => t.Id == remembered) is { } last
                && ReferenceEquals(SelectedTemplate.Value, selectedAtStart)
                && formatAtStart == (Size.Value, FrameRate.Value, SampleRate.Value, ChannelLayout.Value)
                && !_layoutChosen
            )
            {
                SelectedUserTemplate.Value = last;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to list the project templates.");
        }
    }

    private async Task CreateAsync()
    {
        ProjectTemplateItem? template = SelectedTemplate.Value;
        DockLayoutOption? layout = SelectedLayout.Value;
        string name = Name.Value;
        string location = Location.Value;

        // Capture only an option that was visible before creation started. Git detection can
        // finish while the project is being written, but that must not silently opt the user in.
        bool initializeVersionControl = IsGitAvailable.Value && TrackHistory.Value;

        // The first version is recorded before the project opens, so the editor never appears while
        // it still has to wait for Git.
        INewProjectVersionControlSetup? versionControl = initializeVersionControl
            ? _versionControlInitializer.BeginNewProject()
            : null;
        try
        {
            async Task BeforeOpening(Project project, CancellationToken cancellationToken)
            {
                if (layout is not null)
                    WriteLayout(project, layout);
                if (versionControl is not null)
                    await InitializeVersionControlAsync(versionControl, project, cancellationToken);
            }

            // Creating surfaces failures to the user itself, so no fallback notification here.
            Project? created = template is { PackagePath: { } packagePath }
                ? await _projectService.CreateProjectFromTemplate(packagePath, name, location, BeforeOpening)
                : await _projectService.CreateProject(
                    Width.Value,
                    Height.Value,
                    FrameRateText.Parse(FrameRate.Value)!.Value,
                    SampleRate.Value,
                    name,
                    location,
                    BeforeOpening,
                    ChannelLayout.Value
                );

            if (created is not null && template is not null)
                _configuration.ViewConfig.LastProjectTemplate.Value = template.Id;
        }
        finally
        {
            if (versionControl is not null)
            {
                await versionControl.DisposeAsync();
            }
        }
    }

    // Opens the project's first scene in layout, with the project list open or closed as the layout has it. The
    // scene's view state is where the editor finds its layout; a layout that cannot be written leaves the default.
    private void WriteLayout(Project project, DockLayoutOption layout)
    {
        try
        {
            if (project.Items.OfType<Scene>().FirstOrDefault() is { Uri: { IsFile: true } sceneUri } scene)
            {
                bool isDefault =
                    layout.BuiltIn is { } builtIn
                    && builtIn
                        == BuiltInDockLayouts.DefaultFor(scene.FrameSize.Value.Width, scene.FrameSize.Value.Height);
                string file = Path.Combine(
                    Path.GetDirectoryName(sceneUri.LocalPath)!,
                    EditorConstants.BeutlFolder,
                    EditorConstants.ViewStateFolder,
                    Path.GetFileNameWithoutExtension(sceneUri.LocalPath) + ".config"
                );
                // A scene opens in the layout for its size without a view state, but one a template brought would
                // open the template's layout instead of the one picked.
                if (!isDefault || File.Exists(file))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    layout.CreateSceneViewState().JsonSave(file);
                }
            }

            // A layout that does not say leaves the project list as it was last used.
            if (layout.ShowsProjectList is { } expanded && project.Uri is { IsFile: true } projectUri)
                ProjectViewState.SaveProjectListExpanded(projectUri.LocalPath, expanded);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Failed to write the dock layout of the new project.");
        }
    }

    // A failed or canceled initialization still opens the project, untracked, so the user keeps what they
    // created.
    private async Task InitializeVersionControlAsync(
        INewProjectVersionControlSetup versionControl,
        Project project,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await versionControl.InitializeAsync(project, cancellationToken);
        }
        catch (Exception ex)
        {
            await ex.Handle(_projectService.Notifications);
        }
    }

    private async Task DetectGitAsync()
    {
        try
        {
            GitAvailability availability = await _versionControlInitializer.GetAvailabilityAsync(
                CancellationToken.None
            );
            bool isAvailable = availability.State == GitAvailabilityState.Installed;
            TrackHistory.Value = isAvailable && _configuration.VersionControlConfig.EnableForNewProjects.Value;
            IsGitAvailable.Value = isAvailable;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            TrackHistory.Value = false;
            IsGitAvailable.Value = false;
            _logger.LogWarning(ex, "Failed to detect Git while creating a project.");
        }
    }

    // The folder chosen in the settings, otherwise the one that holds the project used last. The chosen one stays the
    // default while it is missing, such as on a drive that is not connected: creating a project there then fails with the
    // reason, instead of putting the project in a folder nobody chose.
    internal static string GetDefaultLocation(GlobalConfiguration configuration)
    {
        if (configuration.EditorConfig.DefaultProjectDirectory.Value is { } chosen && Path.IsPathFullyQualified(chosen))
            return chosen;

        if (
            configuration.ViewConfig.RecentProjects.FirstOrDefault() is { } last
            && Path.GetDirectoryName(last) is { } projectFolder
            && Path.GetDirectoryName(projectFolder) is { Length: > 0 } directory
        )
        {
            return directory;
        }

        return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    }
}
