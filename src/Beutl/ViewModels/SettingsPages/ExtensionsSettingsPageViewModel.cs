using System.Collections.ObjectModel;
using Beutl.Api.Services;
using Beutl.Configuration;
using Beutl.Controls.Navigation;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Media.Decoding;
using Beutl.Services;
using DynamicData;
using DynamicData.Binding;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.ViewModels.SettingsPages;

public sealed class ExtensionsSettingsPageViewModel : PageContext, IDisposable
{
    private readonly CompositeDisposable _disposables = [];
    private readonly ExtensionProvider _extensionProvider;
    private EditorExtensionPriorityPageViewModel? _editorPriority;
    private DecoderPriorityPageViewModel? _decoderPriority;

    private readonly GlobalConfiguration _configuration;
    private readonly DecoderRegistry _decoders;
    // Removes the development builds of this PC. Null for another environment's settings, which shows none.
    private readonly DevelopmentExtensionReloader? _developmentBuilds;
    private readonly INotificationService? _notifications;

    public ExtensionsSettingsPageViewModel(ExtensionProvider extensionProvider, IServiceProvider services)
        : this(extensionProvider, services, services.GetRequiredService<GlobalConfiguration>())
    {
    }

    // Over a configuration other than the app's: the copy that holds another environment's settings (#5192).
    internal ExtensionsSettingsPageViewModel(
        ExtensionProvider extensionProvider, IServiceProvider services, GlobalConfiguration configuration,
        DevelopmentExtensionReloader? developmentBuilds = null)
    {
        _decoders = services.GetRequiredService<DecoderRegistry>();
        _configuration = configuration;
        _extensionProvider = extensionProvider;
        _developmentBuilds = developmentBuilds;
        _notifications = services.GetService<INotificationService>();

        NavigateToEditorPriority = new AsyncReactiveCommand()
            .WithSubscribe(async () =>
            {
                INavigationProvider nav = await GetNavigation();
                await nav.NavigateAsync(
                    x => x is not null,
                    () => EditorPriority);
            })
            .DisposeWith(_disposables);

        NavigateToDecoderPriority = new AsyncReactiveCommand()
            .WithSubscribe(async () =>
            {
                INavigationProvider nav = await GetNavigation();
                await nav.NavigateAsync(
                    x => x is not null,
                    () => DecoderPriority);
            })
            .DisposeWith(_disposables);

        NavigateToExtensionSettings = new AsyncReactiveCommand<Extension>()
            .WithSubscribe(async e =>
            {
                INavigationProvider nav = await GetNavigation();
                await nav.NavigateAsync(
                    x => x?.Extension == e,
                    () => new AnExtensionSettingsPageViewModel(e, extensionProvider, services));
            })
            .DisposeWith(_disposables);

        ICoreReadOnlyList<Extension> allExtension = extensionProvider.AllExtensions;
        var comparer = SortExpressionComparer<Extension>.Ascending(i => i.Name);
        allExtension.ToObservableChangeSet<ICoreReadOnlyList<Extension>, Extension>()
            .Filter(v => v.Settings is { } settings && CoreObjectPropertyEditorBuilder.CreateSettingsAdapters(settings).Count > 0)
            .Sort(comparer)
            .Bind(out ReadOnlyObservableCollection<Extension>? extensions)
            .Subscribe()
            .DisposeWith(_disposables);

        Extensions = extensions;
        RefreshDevelopmentBuilds();
        // An agent can reload or add a build while the page is shown.
        if (developmentBuilds is not null)
            DevelopmentExtensionReloader.BuildsChanged += RefreshDevelopmentBuilds;
    }

    public EditorExtensionPriorityPageViewModel EditorPriority => _editorPriority ??= new(_extensionProvider, _configuration.ExtensionConfig);

    public DecoderPriorityPageViewModel DecoderPriority => _decoderPriority ??= new(_configuration.ExtensionConfig, _decoders);

    public IProperty<ExtensionUpdateMode> ExtensionUpdates => _configuration.UpdateConfig.ExtensionUpdates;

    public AsyncReactiveCommand NavigateToEditorPriority { get; }

    public AsyncReactiveCommand NavigateToDecoderPriority { get; }

    public AsyncReactiveCommand<Extension> NavigateToExtensionSettings { get; }

    public ReadOnlyObservableCollection<Extension> Extensions { get; }

    // The development builds that load at startup, which the user can remove (b-editor/beutl#5431).
    public ObservableCollection<DevelopmentBuildViewModel> DevelopmentBuilds { get; } = [];

    public ReactivePropertySlim<bool> HasDevelopmentBuilds { get; } = new();

    internal void RefreshDevelopmentBuilds()
    {
        DevelopmentBuilds.Clear();
        if (_developmentBuilds is { } reloader)
        {
            foreach (DevelopmentBuild build in DevelopmentExtensions.List(reloader.Root))
                DevelopmentBuilds.Add(new DevelopmentBuildViewModel(build, RemoveDevelopmentBuildAsync));
        }

        HasDevelopmentBuilds.Value = DevelopmentBuilds.Count > 0;
    }

    private async Task RemoveDevelopmentBuildAsync(string name)
    {
        try
        {
            await _developmentBuilds!.RemoveAsync(name);
        }
        catch (DevelopmentReloadException ex)
        {
            _notifications?.ShowWarning(
                ExtensionsStrings.PackageInstaller, string.Format(ExtensionsStrings.DevelopmentBuild_RemoveFailed, name, ex.Message));
        }
        finally
        {
            RefreshDevelopmentBuilds();
        }
    }

    public void Dispose()
    {
        _editorPriority?.Dispose();
        _decoderPriority?.Dispose();
        _disposables.Dispose();
        DevelopmentExtensionReloader.BuildsChanged -= RefreshDevelopmentBuilds;
        HasDevelopmentBuilds.Dispose();
    }
}

// A development build in the extension settings: its name, the folder it was built in, and its removal.
public sealed class DevelopmentBuildViewModel
{
    internal DevelopmentBuildViewModel(DevelopmentBuild build, Func<string, Task> remove)
    {
        Name = build.Name;
        Folder = build.BuildOutput ?? build.Folder;
        Remove = new AsyncReactiveCommand().WithSubscribe(() => remove(Name));
    }

    public string Name { get; }

    public string Folder { get; }

    public AsyncReactiveCommand Remove { get; }
}
