using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.RuntimeComponents;
using Beutl.UnitTests.Core.RuntimeComponents;

namespace Beutl.UnitTests.Extensibility;

[TestFixture]
public sealed class RuntimeComponentExtensionTests
{
    [Test]
    public void The_software_is_registered_for_as_long_as_the_extension_is_loaded()
    {
        string home = Path.Combine(Path.GetTempPath(), "beutl-component-extension");
        using var components = new RuntimeComponentManager(home, () =>
            throw new AssertionException("Nothing is to be downloaded.")
        );
        using var services = new EditorServiceRegistry().Add(() => components);
        var context = new ExtensionContext(services);
        var extension = new ToolExtension(home);

        extension.Load(context);
        RuntimeComponentInstaller? installer = components.Find("tool");
        extension.Unload(context);
        // Beutl also unloads an extension that has failed to load.
        extension.Unload(context);

        Assert.That(installer?.Owner, Is.SameAs(extension));
        Assert.That(components.Installers, Is.Empty);
    }

    private sealed class ToolExtension(string home) : RuntimeComponentExtension
    {
        public override RuntimeComponent GetComponent() => new FakeComponent(home, "tool");
    }
}
