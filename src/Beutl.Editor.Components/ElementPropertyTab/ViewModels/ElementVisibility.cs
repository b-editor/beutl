using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.ElementPropertyTab.ViewModels;

// What the eye of an element says and does.
internal static class ElementVisibility
{
    // Nothing shows either while the only object is off, as the list of all properties and earlier versions can leave it.
    public static IObservable<bool> Observe(Element element) =>
        element
            .IsEnabled.GetObservable()
            .CombineLatest(
                Observable
                    .FromEventPattern(h => element.Edited += h, h => element.Edited -= h)
                    .Select(_ => 0)
                    .StartWith(0)
                    .Select(_ => ElementKind.FindOnlyObject(element))
                    .DistinctUntilChanged()
                    .Select(only => only?.IsEnabled.GetObservable() ?? Observable.ReturnThenNever(true))
                    .Switch(),
                (isShown, isOn) => isShown && isOn
            );

    public static void Set(Element element, bool show, IServiceProvider services)
    {
        if (show && ElementKind.FindOnlyObject(element) is { IsEnabled.Value: false } only)
            services.GetService<IElementObjectService>()?.SetEnabled(only, true);
        if (element.IsEnabled.Value != show)
            services.GetService<IElementAttributeService>()?.SetEnabled(element, show);
    }
}
