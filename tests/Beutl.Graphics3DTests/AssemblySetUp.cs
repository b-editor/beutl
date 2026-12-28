using Beutl.Graphics.Rendering.Requests;

namespace Beutl.Graphics3DTests;

[SetUpFixture]
public sealed class AssemblySetUp
{
    [OneTimeSetUp]
    public void SetUp()
    {
        RenderPlanExecutionCrossCheck.IsEnabled = true;
        SlowThreads.StartIfRequested();
    }
}
