using System.Reactive;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.Helpers;

internal static class ObservableItems
{
    // Notifies at once, then when the list changes or when watch notifies for one of its items.
    public static IObservable<Unit> WatchItems<T>(IListProperty<T> items, Func<T, IObservable<Unit>> watch) =>
        items
            .CollectionChangedAsObservable()
            .Select(_ => Unit.Default)
            .StartWith(Unit.Default)
            .Select(_ => Observable.Merge(items.Select(watch)).StartWith(Unit.Default))
            .Switch();

    // Notifies when the property changes after it is observed.
    public static IObservable<Unit> Changed<T>(IProperty<T> property) =>
        property.GetObservable().Skip(1).Select(_ => Unit.Default);
}
