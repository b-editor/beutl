using Avalonia.Threading;
using Beutl.Controls.Navigation;
using Beutl.Editor.Components.Helpers;
using Beutl.RuntimeComponents;
using Beutl.Services;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.ViewModels.SettingsPages;

// The software that Beutl and its extensions install while they run: what of it is installed, and the buttons that install, update and
// remove it. It is about this PC only.
public sealed class ComponentsSettingsPageViewModel : PageContext, IDisposable
{
    private readonly RuntimeComponentManager _components;
    private readonly Func<string, bool> _isPackageInstalled;
    private readonly HttpClient _httpClient;
    private readonly RuntimeComponentNotifier? _notifier;
    private readonly ReactivePropertySlim<ComponentSectionViewModel[]> _sections;
    private readonly SerialDisposable _totalSubscription = new();
    private bool _disposed;

    // isPackageInstalled tells whether the package of an extension is installed, by its ID.
    internal ComponentsSettingsPageViewModel(
        RuntimeComponentManager components,
        Func<string, bool> isPackageInstalled,
        RuntimeComponentNotifier? notifier = null
    )
    {
        _components = components;
        _isPackageInstalled = isPackageInstalled;
        _httpClient = RuntimeComponentInstallContext.CreateClient(components.CreateHandler());
        _notifier = notifier;
        _sections = new ReactivePropertySlim<ComponentSectionViewModel[]>(CreateSections());
        ShowTotal();
        components.InstallersChanged += OnInstallersChanged;
    }

    internal IReadOnlyReactiveProperty<ComponentSectionViewModel[]> Sections => _sections;

    // What all of it takes on the disk. Null when nothing is installed.
    public ReactivePropertySlim<string?> Total { get; } = new();

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _components.InstallersChanged -= OnInstallersChanged;
        _totalSubscription.Dispose();
        DisposeSections(_sections.Value);
        _httpClient.Dispose();
    }

    // For as long as the page is shown, as its rows say what a notification would.
    internal IDisposable? PauseNotifications() => _notifier?.Pause();

    private void OnInstallersChanged() =>
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed)
                return;
            ComponentSectionViewModel[] previous = _sections.Value;
            _sections.Value = CreateSections();
            ShowTotal();
            DisposeSections(previous);
        });

    private ComponentSectionViewModel[] CreateSections()
    {
        ComponentSectionViewModel[] sections =
        [
            new(
                ComponentStrings.Own,
                ComponentStrings.Own_Description,
                CreateRows(_components.Installers.Where(installer => installer.Owner is null))
            ),
            new(
                ComponentStrings.Extensions,
                null,
                [
                    .. CreateRows(_components.Installers.Where(installer => installer.Owner is not null)),
                    .. CreateRows(FindLeftovers()),
                ]
            ),
        ];
        return [.. sections.Where(section => section.Rows.Count > 0)];
    }

    // What does not come by itself when it is needed first, as it is what is used the most, and the rest by name.
    private ComponentRowViewModel[] CreateRows(IEnumerable<RuntimeComponentInstaller> installers) =>
        [
            .. installers
                .OrderBy(installer => installer.Component.AutoInstall == RuntimeComponentAutoInstall.WhenNeeded)
                .ThenBy(installer => installer.Component.DisplayName, StringComparer.CurrentCulture)
                .Select(installer => new ComponentRowViewModel(installer, _httpClient)),
        ];

    // What extensions that are uninstalled by now have installed. One that is only turned off needs its software again.
    private IEnumerable<RuntimeComponentInstaller> FindLeftovers() =>
        _components
            .Records.GetInstalled()
            .Where(record =>
                _components.Find(record.Id) is null
                && !_isPackageInstalled(record.PackageId)
                && Directory.Exists(record.Directory)
            )
            .Select(record => new RuntimeComponentInstaller(_components, new LeftoverComponent(record, () =>
                {
                    _components.Records.Forget(record.Id);
                    OnInstallersChanged();
                }), owner: null));

    private void ShowTotal() =>
        _totalSubscription.Disposable = _sections
            .Value.SelectMany(section => section.Rows)
            .Select(row => row.Display)
            .CombineLatest(displays => displays.Sum(display => display.Size))
            .Subscribe(size =>
                Total.Value =
                    size > 0
                        ? string.Format(
                            CultureInfo.CurrentCulture,
                            ComponentStrings.Total,
                            RuntimeComponentText.FormatSize(size)
                        )
                        : null
            );

    private static void DisposeSections(ComponentSectionViewModel[] sections)
    {
        foreach (ComponentSectionViewModel section in sections)
            section.Dispose();
    }
}

// The rows under a heading, with one button for all of them where there is more than one to install or to update.
internal sealed class ComponentSectionViewModel : IDisposable
{
    private readonly CompositeDisposable _disposables = [];

    public ComponentSectionViewModel(string title, string? description, IReadOnlyList<ComponentRowViewModel> rows)
    {
        Title = title;
        Description = description;
        Rows = rows;
        AllState = rows.Select(row =>
                row.Installation.IsBusy.CombineLatest(row.Display, (busy, display) =>
                    busy ? ComponentRowState.Unknown : display.State
                )
            )
            .CombineLatest(states => FindStateOfSeveral(states))
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);
        AllAction = AllState
            .Select(state =>
                state switch
                {
                    ComponentRowState.Missing => ComponentStrings.InstallAll,
                    ComponentRowState.Outdated => ComponentStrings.UpdateAll,
                    _ => null,
                }
            )
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);
    }

    public string Title { get; }

    public string? Description { get; }

    public IReadOnlyList<ComponentRowViewModel> Rows { get; }

    public ReadOnlyReactivePropertySlim<string?> AllAction { get; }

    private ReadOnlyReactivePropertySlim<ComponentRowState> AllState { get; }

    public void ActOnAll()
    {
        ComponentRowState state = AllState.Value;
        foreach (ComponentRowViewModel row in Rows)
        {
            if (
                state != ComponentRowState.Unknown
                && row.Display.Value.State == state
                && !row.Installation.IsBusy.Value
            )
                row.Act();
        }
    }

    public void Dispose()
    {
        _disposables.Dispose();
        foreach (ComponentRowViewModel row in Rows)
            row.Dispose();
    }

    private static ComponentRowState FindStateOfSeveral(IList<ComponentRowState> states) =>
        new[] { ComponentRowState.Missing, ComponentRowState.Outdated }.FirstOrDefault(state =>
            states.Count(other => other == state) > 1
        );
}
