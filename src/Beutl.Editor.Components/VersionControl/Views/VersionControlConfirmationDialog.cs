using System.Globalization;
using Avalonia.Controls;
using Avalonia.Media;
using Beutl.Editor.VersionControl;
using Beutl.Language;
using FluentAvalonia.UI.Controls;

namespace Beutl.Editor.Components.VersionControl.Views;

// Confirmation text stays short: the dialog states what changes and what the user loses, while the
// completion notification keeps the host-specific retention caveat.
internal static class VersionControlConfirmationDialog
{
    internal static FAContentDialog CreateLocalLfsCleanup()
    {
        return Create(
            Strings.VersionControl_LocalLfsCleanupTitle,
            Strings.VersionControl_LocalLfsCleanupSummary,
            Strings.VersionControl_LocalLfsCleanupAction,
            Strings.Cancel);
    }

    internal static FAContentDialog CreateHistoryCompaction(LfsPurgePreview preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        string message = string.Format(
            CultureInfo.CurrentCulture,
            Strings.VersionControl_CompactHistoryConfirmationFormat,
            preview.Paths.Count,
            FormatBytes(preview.ObjectSizeBytes),
            preview.PushTargets.Count);
        return Create(
            Strings.VersionControl_CompactHistoryTitle,
            message,
            Strings.VersionControl_CompactHistoryAction,
            Strings.Cancel);
    }

    internal static FAContentDialog CreateRewrittenUpstream(
        RemoteOpResult.HistoryRewritten rewritten)
    {
        ArgumentNullException.ThrowIfNull(rewritten);
        string message = string.Format(
            CultureInfo.CurrentCulture,
            Strings.VersionControl_RewrittenUpstreamSummaryFormat,
            GitRefName.GetShortName(rewritten.UpstreamRef));
        return Create(
            Strings.VersionControl_RewrittenUpstreamTitle,
            message,
            Strings.VersionControl_ResetToRewrittenRemote,
            Strings.VersionControl_KeepThisCopy);
    }

    private static FAContentDialog Create(
        string title,
        string message,
        string primaryText,
        string closeText)
    {
        return new FAContentDialog
        {
            Title = title,
            Content = new TextBlock
            {
                Text = message,
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = primaryText,
            CloseButtonText = closeText,
            DefaultButton = FAContentDialogButton.Primary,
        };
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0
            ? string.Format(CultureInfo.CurrentCulture, "{0} {1}", bytes, units[unit])
            : string.Format(CultureInfo.CurrentCulture, "{0:0.#} {1}", value, units[unit]);
    }
}
