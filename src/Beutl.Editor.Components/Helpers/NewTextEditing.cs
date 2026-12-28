using Beutl.ProjectSystem;

namespace Beutl.Editor.Components.Helpers;

// Lets the preview edit a text that was added a moment ago, with everything selected, so that what is typed takes its place.
internal sealed class NewTextEditing : IDisposable
{
    public event Action<Element>? Requested;

    public void Begin(Element element) => Requested?.Invoke(element);

    public void Dispose() => Requested = null;
}
