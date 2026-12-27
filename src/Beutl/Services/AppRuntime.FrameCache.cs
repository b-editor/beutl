using Beutl.Models;

namespace Beutl.Services;

// The frame caches of every editor of every window share this one budget, which follows the setting of
// the environment. An export clears every cache in the process through it, whichever window asked.
internal sealed partial class AppRuntime
{
    public FrameCacheBudget FrameCacheBudget { get; }
}
