using System.ComponentModel.DataAnnotations;
using Beutl.Extensibility;
using Beutl.RuntimeComponents;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Extensions.FFmpeg;

// Has Beutl install the libraries that the other extensions of this package need.
[Export]
[Display(Name = "FFmpeg")]
public sealed class FFmpegComponentExtension : Extension
{
    private readonly FFmpegComponent _component = new();
    private FFmpegInstallNotifier? _notifier;

    public override void Load(IExtensionContext context)
    {
        var components = context.Services.GetRequiredService<RuntimeComponentManager>();
        RuntimeComponentInstaller installer = components.Register(_component);
        var notifier = new FFmpegInstallNotifier(
            components,
            installer,
            context.Services.GetRequiredService<INotificationService>()
        );
        _notifier = notifier;
        // The others are looked for when Beutl starts, to be installed then.
        if (_component.AutoInstall == RuntimeComponentAutoInstall.Never)
        {
            _ = Task.Run(async () =>
            {
                if (await _component.FindInstalledAsync(CancellationToken.None) is null)
                    notifier.NotifyMissing();
            });
        }
    }

    public override void Unload(IExtensionContext context)
    {
        _notifier?.Dispose();
        _notifier = null;
        context.Services.GetRequiredService<RuntimeComponentManager>().Unregister(_component);
    }
}
