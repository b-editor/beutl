using Reactive.Bindings;

namespace Beutl.Editor.Components.Helpers;

// Binds an editor to a setting in both directions. The settings pages, the preview settings tab and the player all bind
// through here, so a setting behaves the same whichever view it is opened from.
//
// Only an edit writes the setting: opening a view leaves one that does not read, such as a bad color or a value a
// newer build wrote, as it is.
internal static class SettingBinding
{
    public static ReactiveProperty<T> Bind<T>(IProperty<T> property, CompositeDisposable disposables) =>
        Bind(property, v => v, v => v, disposables);

    // When showHeld is set, an edit the setting turns down or coerces, such as a size over its cap, sets the editor
    // back to what the setting holds, although the setting may raise no change when it keeps the value it had. Not for
    // text that is still being typed, which would lose a space before the next letter came.
    public static ReactiveProperty<TValue> Bind<TSetting, TValue>(
        IProperty<TSetting> property,
        Func<TSetting, TValue> read,
        Func<TValue, TSetting> write,
        CompositeDisposable disposables,
        bool showHeld = false
    )
    {
        ReactiveProperty<TValue> reactive = property
            .GetObservable()
            .Select(read)
            .ToReactiveProperty<TValue>()
            .DisposeWith(disposables);
        reactive
            .Skip(1)
            .Subscribe(value =>
            {
                property.Value = write(value);
                if (!showHeld)
                    return;

                TValue held = read(property.Value);
                if (!EqualityComparer<TValue>.Default.Equals(reactive.Value, held))
                    reactive.Value = held;
            })
            .DisposeWith(disposables);
        return reactive;
    }

    // For a setting written through a method of its own, such as one that maps a list's index to the setting or turns
    // down the -1 of no selection.
    public static ReactiveProperty<TValue> Bind<TValue>(
        IObservable<TValue> source,
        Action<TValue> write,
        CompositeDisposable disposables
    )
    {
        ReactiveProperty<TValue> reactive = source.ToReactiveProperty<TValue>().DisposeWith(disposables);
        reactive.Skip(1).Subscribe(write).DisposeWith(disposables);
        return reactive;
    }

    // For a combo box that lists an enum's values in an order of its own.
    public static ReactiveProperty<int> BindIndex<TEnum>(
        IProperty<TEnum> property,
        TEnum[] order,
        CompositeDisposable disposables
    )
        where TEnum : struct, Enum =>
        Bind(
            property.GetObservable().Select(value => Array.IndexOf(order, value)),
            index =>
            {
                if ((uint)index < (uint)order.Length)
                    property.Value = order[index];
            },
            disposables
        );

    // For a combo box that lists an int-backed enum's values in order. An undefined index, such as the -1 of a
    // transient no-selection or a value a newer build wrote, is no choice.
    public static ReactiveProperty<int> BindIndex<TEnum>(IProperty<TEnum> property, CompositeDisposable disposables)
        where TEnum : struct, Enum =>
        Bind(
            property.GetObservable().Select(value => Convert.ToInt32(value)),
            index =>
            {
                var value = (TEnum)Enum.ToObject(typeof(TEnum), index);
                if (Enum.IsDefined(value))
                    property.Value = value;
            },
            disposables
        );
}
