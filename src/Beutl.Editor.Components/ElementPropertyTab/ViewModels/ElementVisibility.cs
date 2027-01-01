using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.ElementPropertyTab.ViewModels;

// What the eye of an element says and does, wherever it is: in the panel, in the list of a group, and on the timeline.
internal static class ElementVisibility
{
    // Nothing shows either while the only object is off, as the list of all properties and earlier versions can leave it.
    public static IObservable<bool> Observe(Element element)
        => element.IsEnabled.GetObservable().CombineLatest(
            ObserveOnlyObject(element)
                .Select(only => only?.IsEnabled.GetObservable() ?? Observable.ReturnThenNever(true))
                .Switch(),
            (isShown, isOn) => isShown && isOn);

    // The eye of one of the element's objects, which is that of the element while there is no other.
    public static IObservable<bool> Observe(Element element, EngineObject obj)
        => ObserveOnlyObject(element)
            .Select(only => ReferenceEquals(only, obj))
            .DistinctUntilChanged()
            .Select(isOnly => isOnly ? Observe(element) : obj.IsEnabled.GetObservable())
            .Switch();

    public static bool IsShown(Element element)
        => element.IsEnabled.Value && ElementKind.FindOnlyObject(element)?.IsEnabled.Value != false;

    public static void Set(Element element, bool show, IServiceProvider services)
    {
        var attributes = services.GetRequiredService<IElementAttributeService>();
        if (!show || ElementKind.FindOnlyObject(element) is not { IsEnabled.Value: false } only)
        {
            attributes.SetEnabled(element, show);
            return;
        }

        services.GetRequiredService<HistoryManager>().ExecuteInTransaction(() =>
        {
            services.GetRequiredService<IElementObjectService>().SetEnabled(only, true);
            attributes.SetEnabled(element, true);
        }, CommandNames.ChangeElementEnabled);
    }

    private static IObservable<EngineObject?> ObserveOnlyObject(Element element)
        => Observable.FromEventPattern(h => element.Edited += h, h => element.Edited -= h)
            .Select(_ => 0)
            .StartWith(0)
            .Select(_ => ElementKind.FindOnlyObject(element))
            .DistinctUntilChanged();
}
