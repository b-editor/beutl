using Beutl.Api.Services.KeyProtection;
using Beutl.Configuration;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Logging;
using Beutl.Testing.Headless;
using Beutl.UnitTests.Engine.Graphics.Backend;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Beutl.UnitTests;

[SetUpFixture]
public sealed class AssemblySetUp
{
    [OneTimeSetUp]
    public void SetUp()
    {
        // Log.LoggerFactory keeps the first factory it is given, so the run sets it once here
        // instead of whichever fixture happens to run first.
        Log.LoggerFactory = LoggerFactory.Create(b => b.AddSimpleConsole());
        // As the app does at its start, so that the tests run the same pixel code.
        SKGraphics.Init();
        RenderPlanExecutionCrossCheck.IsEnabled = true;

        string home = BeutlHomeIsolation.Begin("beutl-unit");
        DeviceKeyProtector.Default = new DeviceKeyProtector(cipher: null);
        ChipKeys.Default = null;

        Assert.That(
            GlobalConfiguration.DefaultFilePath,
            Is.EqualTo(Path.Combine(home, "config", "settings.json")));
        SlowThreads.StartIfRequested();
    }

    [OneTimeTearDown]
    public void TearDown()
    {
        try
        {
            BeutlHomeIsolation.End();
        }
        finally
        {
            VulkanTestEnvironment.AssertNoUnattributedValidationErrors();
        }
    }
}
