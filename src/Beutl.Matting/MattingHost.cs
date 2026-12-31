using Beutl.Media.Decoding;
using Beutl.RuntimeComponents;

namespace Beutl.Matting;

/// <summary>Gives a host the removal of backgrounds: the models that it can install, and what makes mattes with them.</summary>
public static class MattingHost
{
    /// <summary>Creates the provider for <see cref="DecoderRegistry.BackgroundMattes"/>.</summary>
    /// <param name="components">Installs the models when they are first needed.</param>
    /// <param name="decoders">Reads the videos whose subjects are looked for.</param>
    public static BackgroundMatteService Create(RuntimeComponentManager components, Func<DecoderRegistry> decoders)
    {
        ArgumentNullException.ThrowIfNull(components);
        ArgumentNullException.ThrowIfNull(decoders);
        string cacheFolder = HomeLayout.GetPath(HomeLayout.Mattes);
        var models = new MatteModels(
            components, cacheFolder, new OnnxRuntimeComponent(), new BackgroundModelComponent(), new SubjectTrackerComponent());
        models.Register();
        return new BackgroundMatteService(models, decoders, cacheFolder);
    }
}
