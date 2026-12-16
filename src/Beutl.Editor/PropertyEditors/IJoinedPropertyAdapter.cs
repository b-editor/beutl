namespace Beutl.Editor.PropertyEditors;

// The adapter of a row that stands for several properties.
internal interface IJoinedPropertyAdapter
{
    // Whether each of them is linked, while the row stands for them.
    IObservable<bool> ObserveIsLinked { get; }
}
