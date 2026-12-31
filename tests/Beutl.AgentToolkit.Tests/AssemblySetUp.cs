using Beutl.Logging;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Beutl.AgentToolkit.Tests;

[SetUpFixture]
public sealed class AssemblySetUp
{
    [OneTimeSetUp]
    public void SetUp()
    {
        // Log.LoggerFactory keeps the first factory it is given. Set it before a test makes a type
        // cache its logger, so a test can add a provider and observe what that type logs.
        Log.LoggerFactory = LoggerFactory.Create(_ => { });
        // As the app does at its start, so that the tests run the same pixel code.
        SKGraphics.Init();
        SlowThreads.StartIfRequested();
    }
}
