using System.Globalization;
using Avalonia;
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
            CreateMessage(Strings.VersionControl_LocalLfsCleanupSummary),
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
        var content = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                CreateMessage(message),
                CreateSecondaryNote(Strings.VersionControl_CompactHistoryHostWarning),
                new Expander
                {
                    Header = Strings.VersionControl_CompactHistoryDetails,
                    Content = CreateCompactionDetails(preview),
                },
            },
        };
        return Create(
            Strings.VersionControl_CompactHistoryTitle,
            content,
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
            CreateMessage(message),
            Strings.VersionControl_ResetToRewrittenRemote,
            Strings.VersionControl_KeepThisCopy);
    }

    private static FAContentDialog Create(
        string title,
        Control content,
        string primaryText,
        string closeText)
    {
        return new FAContentDialog
        {
            Title = title,
            Content = content,
            PrimaryButtonText = primaryText,
            CloseButtonText = closeText,
            DefaultButton = FAContentDialogButton.Primary,
        };
    }

    private static TextBlock CreateMessage(string message)
    {
        return new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
        };
    }

    private static TextBlock CreateSecondaryNote(string message)
    {
        var block = new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
        };
        block[!TextBlock.ForegroundProperty] =
            new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension(
                "TextFillColorSecondaryBrush");
        return block;
    }

    private static Control CreateCompactionDetails(LfsPurgePreview preview)
    {
        var details = new StackPanel { Spacing = 6 };
        details.Children.Add(new TextBlock
        {
            Text = Strings.VersionControl_CompactHistoryAffectedFilesHeader,
            FontWeight = FontWeight.SemiBold,
        });
        const int MaxListedPaths = 6;
        foreach (string path in preview.Paths.Take(MaxListedPaths))
        {
            details.Children.Add(new TextBlock
            {
                Text = path,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
                FontFamily = new FontFamily("Consolas, Menlo, monospace"),
                FontSize = 12,
            });
        }

        int remaining = preview.Paths.Count - MaxListedPaths;
        if (remaining > 0)
        {
            details.Children.Add(new TextBlock
            {
                Text = string.Format(
                    CultureInfo.CurrentCulture,
                    Strings.VersionControl_CompactHistoryMorePathsFormat,
                    remaining),
            });
        }

        var notice = new TextBlock
        {
            Text = Strings.VersionControl_LfsPurgeHostRetentionNotice,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Margin = new Thickness(0, 6, 0, 0),
        };
        notice[!TextBlock.ForegroundProperty] =
            new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension(
                "TextFillColorSecondaryBrush");
        details.Children.Add(notice);
        return details;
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
