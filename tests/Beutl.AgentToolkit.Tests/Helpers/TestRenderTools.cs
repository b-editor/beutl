using Beutl.AgentToolkit.Extensions;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tools;
using Beutl.AgentToolkit.Workspace;
using Beutl.Extensibility;
using Beutl.Media.Decoding;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.AgentToolkit.Tests.Helpers;

internal static class TestRenderTools
{
    public static RenderTools Create(
        AgentSessionManager manager,
        EncoderRegistration? encoders = null,
        RenderJobManager? renderJobs = null,
        IOutputOperationLeaseProvider? outputOperations = null,
        DecoderRegistry? decoders = null,
        IExportObserver? exports = null,
        IInstalledExtensionPackages? extensionPackages = null
    )
    {
        decoders ??= new DecoderRegistry(new());
        var stillRenderer = new StillRenderer(decoders);
        return new RenderTools(
            manager,
            new DestructiveGuard(),
            stillRenderer,
            new StoryboardRenderer(),
            new FrameDifferenceAnalyzer(stillRenderer),
            decoders,
            new VideoExporter(
                encoders ?? new EncoderRegistration(new ServiceCollection().BuildServiceProvider()),
                decoders
            ),
            renderJobs ?? new RenderJobManager(),
            outputOperations ?? StandaloneOutputOperationLeaseProvider.Instance,
            exports ?? UnobservedExports.Instance,
            extensionPackages
        );
    }
}
