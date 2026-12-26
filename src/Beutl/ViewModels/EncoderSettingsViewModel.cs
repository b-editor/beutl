using Beutl.Api.Services;
using Beutl.Editor;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Media.Encoding;

namespace Beutl.ViewModels;

public sealed class EncoderSettingsViewModel : IPropertyEditorContextVisitor, IServiceProvider, IDisposable
{
    private readonly PropertyEditorHostServices _services;
    private readonly ExtensionProvider _extensionProvider;

    // With the editors of those settings that shows picks, or of all of them.
    public EncoderSettingsViewModel(
        MediaEncoderSettings settings, ExtensionProvider extensionProvider, IServiceProvider? services = null, Func<IProperty, bool>? shows = null)
    {
        Settings = settings;
        _extensionProvider = extensionProvider;
        var sequenceGenerator = new OperationSequenceGenerator();
        _services = new PropertyEditorHostServices(new HistoryManager(sequenceGenerator), extensionProvider, services);
        InitializeCoreObject(settings, shows);
    }

    public MediaEncoderSettings Settings { get; }

    public CoreList<IPropertyEditorContext?> Properties { get; } = [];

    public object? GetService(Type serviceType)
    {
        return _services.GetService(serviceType);
    }

    public void Visit(IPropertyEditorContext context)
    {
    }

    private void InitializeCoreObject(MediaEncoderSettings obj, Func<IProperty, bool>? shows)
    {
        List<IPropertyAdapter> props = CoreObjectPropertyEditorBuilder.CreateSettingsAdapters(obj);
        if (shows is not null) props.RemoveAll(adapter => adapter.GetEngineProperty() is { } property && !shows(property));

        var tempItems = new List<IPropertyEditorContext?>(props.Count);
        CoreObjectPropertyEditorBuilder.CreateContexts(props, _extensionProvider, context =>
        {
            tempItems.Add(context);
            context.Accept(this);
        });

        tempItems.Sort((x, y) =>
        {
            int xx = CoreObjectPropertyEditorBuilder.GetDisplayAttribute(x)?.GetOrder() ?? 0;
            int yy = CoreObjectPropertyEditorBuilder.GetDisplayAttribute(y)?.GetOrder() ?? 0;
            return xx - yy;
        });

        CoreObjectPropertyEditorBuilder.GroupByDisplayGroupName(tempItems);

        Properties.AddRange(tempItems);
    }

    public void Dispose()
    {
        for (int i = Properties.Count - 1; i >= 0; i--)
        {
            var item = Properties[i];
            Properties.RemoveAt(i);
            item?.Dispose();
        }
    }
}
