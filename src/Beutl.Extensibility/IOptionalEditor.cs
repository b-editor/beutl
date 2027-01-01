using Reactive.Bindings;

namespace Beutl.Extensibility;

// An editor among others that has nothing to show at times.
internal interface IOptionalEditor
{
    // Null for one that always has something.
    IReadOnlyReactiveProperty<bool>? HasContent { get; }
}
