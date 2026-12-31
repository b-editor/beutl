using Beutl.Editor.Components.Helpers;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

public sealed partial class ElementViewModel
{
    // The media of the element that are still on their way from another computer.
    internal ReadOnlyReactivePropertySlim<MediaArrival?> Arrival { get; private set; } = null!;

    // The name as the timeline shows it, with how much of the media is there.
    internal ReadOnlyReactivePropertySlim<string?> ShownName { get; private set; } = null!;

    private void InitializeArrival()
        => Arrival = (Timeline.EditorContext.GetService<MediaArrivals>()?.Elements
                // One that has ended would leave out the name as well.
                ?? Observable.Never<IReadOnlyDictionary<Element, MediaArrival>>().StartWith(new Dictionary<Element, MediaArrival>()))
            .Select(elements => elements.GetValueOrDefault(Model))
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);

    private void InitializeShownName()
        => ShownName = Name.CombineLatest(Arrival, static (name, arrival) => arrival is null ? name : $"{name}\u3000{arrival.ShortText}".TrimStart())
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);
}
