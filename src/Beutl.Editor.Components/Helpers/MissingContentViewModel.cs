using Beutl.Editor.Services;
using Beutl.Logging;
using Beutl.Utilities;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Editor.Components.Helpers;

// Says why something cannot be shown, and offers the next step. The name of an extension that is not on this computer comes from
// the store a moment later.
internal sealed class MissingContentViewModel : IDisposable
{
    private static readonly ILogger s_logger = Log.CreateLogger<MissingContentViewModel>();

    private readonly IExtensionFinder? _finder;
    private readonly CancellationTokenSource _lookup = new();
    private Action? _action;

    public MissingContentViewModel(MissingContent content, IExtensionFinder? finder)
    {
        Content = content;
        _finder = finder;
        switch (content)
        {
            case { Cause: MissingContentCause.Extension, PackageId: { } id }:
                if (finder?.FindInstalledName(id) is { } installed)
                {
                    Say(string.Format(UndisplayableDataStrings.Group_ExtensionCannotShow, installed),
                        string.Format(UndisplayableDataStrings.ExtensionCannotShow, installed),
                        UndisplayableDataStrings.ShowExtension, () => finder.Show(id));
                }
                else
                {
                    Say(string.Format(UndisplayableDataStrings.Group_NeedsExtension, id),
                        finder is null ? content.Describe() : UndisplayableDataStrings.NeedsUnknownExtension);
                    if (finder is not null) _ = LookUpAsync(finder, id);
                }

                break;
            case { Cause: MissingContentCause.NewerBeutl }:
                Say(UndisplayableDataStrings.Group_NewerBeutl, UndisplayableDataStrings.NeedsNewerBeutl,
                    UndisplayableDataStrings.CheckForUpdates, () => finder?.CheckForUpdates());
                break;
            case { Cause: MissingContentCause.Broken }:
                Say(UndisplayableDataStrings.Group_Broken, UndisplayableDataStrings.Broken);
                break;
            case { Cause: MissingContentCause.Beutl1 }:
                Say(UndisplayableDataStrings.LegacyContent, UndisplayableDataStrings.LegacyContent);
                break;
            default:
                Say(UndisplayableDataStrings.Group_ExtensionNotFound, UndisplayableDataStrings.NeedsUnknownExtension);
                break;
        }
    }

    public MissingContent Content { get; }

    // What a group of such things is called.
    public ReactivePropertySlim<string> Title { get; } = new(string.Empty);

    public ReactivePropertySlim<string> Message { get; } = new(string.Empty);

    // The name of the next step, or null while there is none.
    public ReactivePropertySlim<string?> ActionText { get; } = new();

    public void Act() => _action?.Invoke();

    private async Task LookUpAsync(IExtensionFinder finder, string id)
    {
        string? name = id;
        try
        {
            name = await finder.FindNameAsync(id, _lookup.Token);
        }
        // A store that does not answer in time cancels the request by itself.
        catch (Exception ex) when (ExceptionHelpers.Find<OperationCanceledException>(ex) is not null || !ExceptionHelpers.ContainsFatalFailure(ex))
        {
            // Without the store the extension goes by its ID, and its page asks again.
            s_logger.LogInformation(ex, "Could not ask the store for an extension.");
        }

        if (_lookup.IsCancellationRequested) return;

        if (name is null)
        {
            Say(UndisplayableDataStrings.Group_ExtensionNotFound, UndisplayableDataStrings.ExtensionNotFound);
        }
        else
        {
            Say(string.Format(UndisplayableDataStrings.Group_NeedsExtension, name),
                string.Format(UndisplayableDataStrings.NeedsExtension, name),
                UndisplayableDataStrings.ShowExtension, () => finder.Show(id));
        }
    }

    private void Say(string title, string message, string? actionText = null, Action? action = null)
    {
        _action = _finder is null ? null : action;
        Title.Value = title;
        Message.Value = message;
        ActionText.Value = _finder is null ? null : actionText;
    }

    public void Dispose()
    {
        _lookup.Cancel();
        _action = null;
    }
}
