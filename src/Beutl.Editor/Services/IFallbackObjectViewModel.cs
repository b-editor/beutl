using System.Reactive.Linq;
using Beutl.Serialization;
using Reactive.Bindings;

namespace Beutl.Editor.Services;

public interface IFallbackObjectViewModel
{
    IReadOnlyReactiveProperty<bool> IsFallback { get; }

    IReadOnlyReactiveProperty<string> ActualTypeName { get; }

    IReadOnlyReactiveProperty<string> FallbackMessage { get; }

    // What stands for the object that could not be read, or null while there is none.
    IObservable<IFallback?> GetFallback() => Observable.Empty<IFallback?>();

    IObservable<string?> GetJsonString();

    void SetJsonString(string? json);
}
