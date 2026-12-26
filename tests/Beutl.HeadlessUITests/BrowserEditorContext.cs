using Beutl.Editor.Components.WebBrowserTab;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.ProjectSystem;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

// The editor a browser tab test runs in. Media the tab adds is recorded in Imported, and the browser
// settings host and the extensions are offered when they are given.
internal sealed class BrowserEditorContext(
    CoreObject? document = null,
    IBrowserSettingsHost? settingsHost = null,
    IExtensionProvider? extensions = null
) : IEditorContext, IElementAdder
{
    public List<ElementDescription> Imported { get; } = [];

    public Action? OnImport { get; set; }

    public CoreObject Object { get; } = document ?? new Document();

    public EditorExtension Extension => null!;

    public IReactiveProperty<bool> IsEnabled { get; } = new ReactivePropertySlim<bool>(true);

    public T? FindToolTab<T>(Func<T, bool> condition)
        where T : IToolContext => default;

    public T? FindToolTab<T>()
        where T : IToolContext => default;

    // Takes a tab a page opens. Without it, none opens.
    public Func<IToolContext, bool>? OnOpenToolTab { get; set; }

    public bool OpenToolTab(IToolContext item) => OnOpenToolTab?.Invoke(item) == true;

    public void CloseToolTab(IToolContext item) { }

    public object? GetService(Type serviceType)
    {
        if (serviceType == typeof(Beutl.Services.INotificationService))
            return TestShell.Notifications;
        if (serviceType == typeof(Beutl.Media.FontManager))
            return TestShell.FontManager;
        if (serviceType == typeof(Beutl.Media.Decoding.DecoderRegistry))
            return TestShell.Decoders;
        if (serviceType == typeof(Beutl.Configuration.GlobalConfiguration))
            return TestShell.Configuration;
        if (serviceType == typeof(IElementAdder))
            return this;
        if (serviceType == typeof(IExtensionProvider))
            return extensions;

        return serviceType == typeof(IBrowserSettingsHost) ? settingsHost : null;
    }

    public ValueTask<ElementAddResult> AddAsync(
        IReadOnlyList<ElementDescription> descriptions,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        Imported.AddRange(descriptions);
        OnImport?.Invoke();
        return ValueTask.FromResult(
            ElementAddResult.Succeeded(
                descriptions.Select(description => new ElementAddItemResult(description, new Element(), [])).ToArray()
            )
        );
    }

    private sealed class Document : CoreObject;
}
