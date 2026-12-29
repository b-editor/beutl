using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Editor;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Observers;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;
using PointRow = Beutl.Editor.Components.PropertyEditors.ViewModels.CombinedEditorViewModel<float, Beutl.Graphics.Point, (float, float)>;
using SizeRow = Beutl.Editor.Components.PropertyEditors.ViewModels.CombinedEditorViewModel<float, Beutl.Graphics.Size, (float, float)>;
using Vector3Row = Beutl.Editor.Components.PropertyEditors.ViewModels.CombinedEditorViewModel<float, System.Numerics.Vector3, (float, float, float)>;

namespace Beutl.HeadlessUITests;

public enum EditorSurface { Property, Node, Settings, ListItem }

// Shared setup for the property editor tests.
internal static class PropertyEditorTestHost
{
    // Creates the built-in editor the way the surface does.
    public static (PropertyEditorViewModel Vm, Control Control) CreateControl(IPropertyAdapter adapter, EditorSurface surface = EditorSurface.Property)
    {
        PropertyEditorSurface place = surface switch
        {
            EditorSurface.Node => PropertyEditorSurface.Node,
            EditorSurface.Settings => PropertyEditorSurface.Settings,
            EditorSurface.ListItem => PropertyEditorSurface.ListItem,
            _ => PropertyEditorSurface.Panel
        };
        IPropertyEditorContext? context = PropertyEditorResolver.CreateContext(adapter, [PropertyEditorExtension.Instance], place);
        Assert.That(context, Is.Not.Null);
        context!.Accept(new ServiceVisitor(
            (typeof(Beutl.Services.LibraryService), TestShell.Library),
            (typeof(ObjectTemplateService), TestShell.Templates)));
        Assert.That(PropertyEditorHost.TryCreateControl(context!, place, out Control? control), Is.True);
        if (control is PropertyLinkRow linkRow)
        {
            linkRow.Children.Remove(linkRow.Editor);
            control = linkRow.Editor;
        }
        control!.DataContext = context;
        return ((PropertyEditorViewModel)context!, control);
    }

    // Opens the menu of a field, which a right click anywhere on it does.
    public static FAMenuFlyout OpenFieldMenu(Control field)
    {
        HeadlessTestHelpers.Click(field, new Avalonia.Point(40, 16), MouseButton.Right, ticks: 3);
        var menu = (FAMenuFlyout)field.GetVisualDescendants().OfType<PropertyEditorMenu>().Single().FindControl<Button>("menuButton")!.ContextFlyout!;
        Assert.That(menu.IsOpen, Is.True);
        return menu;
    }

    // The contexts and those nested in their groups, depth first, with the groups themselves when includeGroups is true.
    public static IEnumerable<IPropertyEditorContext> Flatten(IEnumerable<IPropertyEditorContext?> contexts, bool includeGroups)
    {
        foreach (IPropertyEditorContext? context in contexts)
        {
            if (context is PropertyEditorGroupContext group)
            {
                if (includeGroups)
                    yield return group;
                foreach (IPropertyEditorContext nested in Flatten(group.Properties, includeGroups))
                    yield return nested;
            }
            else if (context is not null)
            {
                yield return context;
            }
        }
    }

    // The editor that reads and writes a float property, which the row it shares with other properties holds.
    public static NumberEditorViewModel<float> FindNumberEditor(IEnumerable<IPropertyEditorContext?> contexts, IProperty property)
        => Flatten(contexts, includeGroups: false)
            .SelectMany<IPropertyEditorContext?, IPropertyEditorContext?>(context => context switch
            {
                PointRow combined => combined.Components,
                SizeRow combined => combined.Components,
                Vector3Row combined => combined.Components,
                _ => [context]
            })
            .OfType<NumberEditorViewModel<float>>()
            .Single(editor => ReferenceEquals(editor.PropertyAdapter.GetEngineProperty(), property));

    public sealed class HistoryScope : IDisposable
    {
        private readonly CoreObjectOperationObserver _observer;
        private readonly IDisposable _subscription;

        public HistoryScope(CoreObject target)
        {
            var sequence = new OperationSequenceGenerator();
            History = new HistoryManager(sequence);
            _observer = new CoreObjectOperationObserver(null, target, sequence);
            _subscription = History.Subscribe(_observer);
        }

        public HistoryManager History { get; }

        public void Dispose()
        {
            _subscription.Dispose();
            _observer.Dispose();
            History.Dispose();
        }
    }

    // A visitor whose GetService answers with the services it was given, by type, and with the test shell's
    // library and templates when they are not given.
    public sealed class ServiceVisitor(params (Type Type, object? Service)[] services) : IServiceProvider, IPropertyEditorContextVisitor
    {
        // The history and, when given, the element that the property editors ask for.
        public static ServiceVisitor For(HistoryManager history, Element? element = null)
            => new((typeof(HistoryManager), history), (typeof(Element), element));

        // With what makes the editors of an object's properties, too.
        public static ServiceVisitor WithExtensions(HistoryManager history) => new(
            (typeof(HistoryManager), history),
            (typeof(IPropertyEditorFactory), new PropertyEditorFactoryAdapter(TestShell.Extensions)),
            (typeof(Beutl.Api.Services.ExtensionProvider), TestShell.Extensions));

        public Action<Type>? OnServiceRequested { get; init; }

        public object? GetService(Type type)
        {
            OnServiceRequested?.Invoke(type);
            int index = Array.FindIndex(services, service => service.Type == type);
            if (index >= 0)
                return services[index].Service;
            if (type == typeof(Beutl.Services.INotificationService)) return TestShell.Notifications;
            if (type == typeof(Beutl.Media.Decoding.DecoderRegistry))
                return TestShell.Decoders;
            if (type == typeof(Beutl.Media.FontManager))
                return TestShell.FontManager;
            if (type == typeof(Beutl.Configuration.GlobalConfiguration))
                return TestShell.Configuration;
            if (type == typeof(SceneRenderServices))
                return TestShell.CreateRenderServices();
            if (type == typeof(Beutl.Services.LibraryService))
                return TestShell.Library;
            if (type == typeof(ObjectTemplateService))
                return TestShell.Templates;
            return null;
        }

        public void Visit(IPropertyEditorContext context) { }
    }
}
