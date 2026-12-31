using Beutl.Testing.Headless;
using SkiaSharp;

namespace Beutl.E2ETests;

[SetUpFixture]
public sealed class AssemblySetUp
{
    [OneTimeSetUp]
    public void SetUp()
    {
        BeutlHomeIsolation.Begin("beutl-e2e");
        // As the app does at its start, so that the tests run the same pixel code.
        SKGraphics.Init();
    }

    [OneTimeTearDown]
    public void TearDown() => BeutlHomeIsolation.End();
}
