using System.Runtime.CompilerServices;
using Beutl.RuntimeComponents;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Extensibility;

/// <summary>
/// Has Beutl install software that the package needs and does not contain, such as a command-line tool. The settings list it with the
/// software of Beutl itself, where users install, update and remove it, and the title bar shows its installation.
/// </summary>
/// <remarks>
/// What needs the software asks its <see cref="RuntimeComponentInstaller"/> for it, which <see cref="RuntimeComponentManager.Find"/>
/// gives. The manager is one of the services of the host.
/// </remarks>
public abstract class RuntimeComponentExtension : Extension
{
    private readonly ConditionalWeakTable<IExtensionContext, RuntimeComponent> _components = new();

    /// <summary>Creates the software for a host that loads the extension.</summary>
    public abstract RuntimeComponent GetComponent();

    public override void Load(IExtensionContext context)
    {
        RuntimeComponent component = GetComponent();
        context.Services.GetRequiredService<RuntimeComponentManager>().Register(component, owner: this);
        _components.AddOrUpdate(context, component);
    }

    public override void Unload(IExtensionContext context)
    {
        if (_components.Remove(context, out RuntimeComponent? component))
            context.Services.GetRequiredService<RuntimeComponentManager>().Unregister(component);
    }
}
