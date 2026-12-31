using Beutl.Graphics.Rendering.Requests;
using SkiaSharp;

namespace Beutl.Graphics3DTests;

[SetUpFixture]
public sealed class AssemblySetUp
{
    [OneTimeSetUp]
    public void SetUp()
    {
        // As the app does at its start, so that the tests run the same pixel code.
        SKGraphics.Init();
        RenderPlanExecutionCrossCheck.IsEnabled = true;
        SlowThreads.StartIfRequested();
    }
}
