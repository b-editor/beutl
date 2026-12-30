using Beutl.Configuration;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Media.Proxy;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.FileBrowserTab.ViewModels;

public sealed partial class FileBrowserTabViewModel
{
    // Whether a proxy can be made of the video, which has none and is not being made.
    internal bool CanGenerateProxy(FileSystemItemViewModel item)
        => item.IsFile && item.Kind == FileKind.Video
            && _editorContext.GetService<IProxyJobQueue>() is { } queue
            && _editorContext.GetService<IProxyStore>() is { } store
            && ProxyFingerprint.TryFromFile(item.FullPath, out ProxyFingerprint fingerprint)
            && ElementViewModel.AggregateProxyState(store, queue, [(fingerprint, default)]) is not (ProxyState.Ready or ProxyState.Generating);

    internal async Task GenerateProxiesAsync(IReadOnlyList<FileSystemItemViewModel> items)
    {
        if (_disposed || _editorContext.GetService<IProxyJobQueue>() is not { } queue) return;

        ProxyPreset preset = ProxyPresetDefinitions.FromConfigValue(
            _editorContext.GetService<GlobalConfiguration>()?.ProxyStoreConfig.DefaultPreset.Value ?? (int)ProxyPreset.Quarter);
        try
        {
            foreach (FileSystemItemViewModel item in items.Where(CanGenerateProxy).ToArray())
            {
                if (ProxyFingerprint.TryFromFile(item.FullPath, out ProxyFingerprint fingerprint))
                    await queue.EnqueueAsync(fingerprint, preset, priority: 1);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start making a proxy.");
            _editorContext.GetRequiredService<INotificationService>().ShowError(Strings.Proxies, MessageStrings.OperationFailed);
        }
    }
}
