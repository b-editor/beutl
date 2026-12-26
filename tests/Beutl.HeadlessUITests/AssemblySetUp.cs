using Avalonia.Headless;
using Beutl.Api.Services.KeyProtection;
using Beutl.Testing.Headless;
using Beutl.Views;

namespace Beutl.HeadlessUITests;

[SetUpFixture]
public sealed class AssemblySetUp
{
    [OneTimeSetUp]
    public async Task SetUp()
    {
        BeutlHomeIsolation.Begin("beutl-shell-e2e");
        DeviceKeyProtector.Default = new DeviceKeyProtector(cipher: null);
        ChipKeys.Default = null;
        // Plain NUnit tests can construct services that access Dispatcher.UIThread.
        // Initialize the shared headless application before any such test can pin
        // that singleton to NullDispatcherImpl (which cannot run PushFrame).
        await HeadlessUnitTestSession
            .GetOrStartForAssembly(typeof(AssemblySetUp).Assembly)
            // A frame of a 3D scene takes SwiftShader seconds, more than the app waits for when other tests use the cores too.
            .Dispatch(
                () =>
                {
                    PlayerView.RenderThreadWait = TimeSpan.FromMinutes(1);
                },
                CancellationToken.None
            );
        OffUiThreadWriteCheckAttribute.Start();
        BoundMainViewCheckAttribute.Start();
    }

    [OneTimeTearDown]
    public void TearDown() => BeutlHomeIsolation.End();
}
