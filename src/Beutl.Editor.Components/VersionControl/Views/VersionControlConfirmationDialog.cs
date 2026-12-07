using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Beutl.Editor.VersionControl;
using Beutl.Language;
using FluentAvalonia.UI.Controls;
using FluentIcon = FluentIcons.Avalonia.Fluent.FluentIcon;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Editor.Components.VersionControl.Views;

// Builds the version-control confirmations as app dialogs. A picker flyout is fine for a short
// question anchored to a control, but these decisions rewrite refs and history, so they need room
// for the affected files, the ref count and the recovery rules.
internal static class VersionControlConfirmationDialog
{
    private const double ContentWidth = 420;
    private const int MaxListedPaths = 6;

    internal static FAContentDialog CreateLocalLfsCleanup()
    {
        var content = new StackPanel
        {
            Width = ContentWidth,
            Spacing = 16,
            Children =
            {
                CreateHeader(
                    Icon.Delete,
                    Strings.VersionControl_LocalLfsCleanupSummary,
                    caution: false),
                CreateNote(Strings.VersionControl_LocalLfsCleanupRetention),
            },
        };
        return CreateDialog(
            Strings.VersionControl_LocalLfsCleanupTitle,
            content,
            Strings.VersionControl_LocalLfsCleanupAction,
            Strings.Cancel);
    }

    internal static FAContentDialog CreateHistoryCompaction(LfsPurgePreview preview)
    {
        ArgumentNullException.ThrowIfNull(preview);

        var content = new StackPanel
        {
            Width = ContentWidth,
            Spacing = 16,
            Children =
            {
                CreateHeader(
                    Icon.History,
                    Strings.VersionControl_CompactHistorySummary,
                    caution: true),
                CreateStats(preview),
                CreatePaths(preview),
                CreateWarning(Strings.VersionControl_CompactHistoryWarning),
                CreateNote(Strings.VersionControl_LfsPurgeHostRetentionNotice),
            },
        };
        return CreateDialog(
            Strings.VersionControl_CompactHistoryTitle,
            content,
            Strings.VersionControl_CompactHistoryAction,
            Strings.Cancel);
    }

    internal static FAContentDialog CreateRewrittenUpstream(
        RemoteOpResult.HistoryRewritten rewritten)
    {
        ArgumentNullException.ThrowIfNull(rewritten);
        string branch = FormatUpstreamBranch(rewritten.UpstreamRef);
        var content = new StackPanel
        {
            Width = ContentWidth,
            Spacing = 16,
            Children =
            {
                CreateHeader(
                    Icon.Warning,
                    string.Format(
                        CultureInfo.CurrentCulture,
                        Strings.VersionControl_RewrittenUpstreamSummaryFormat,
                        branch),
                    caution: true),
                CreateNote(Strings.VersionControl_RewrittenUpstreamRecoveryNote),
            },
        };
        return CreateDialog(
            Strings.VersionControl_RewrittenUpstreamTitle,
            content,
            Strings.VersionControl_ResetToRewrittenRemote,
            Strings.VersionControl_KeepThisCopy);
    }

    private static FAContentDialog CreateDialog(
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

    private static Control CreateHeader(Icon icon, string summary, bool caution)
    {
        var iconControl = new FluentIcon
        {
            Icon = icon,
            FontSize = 24,
            VerticalAlignment = VerticalAlignment.Top,
        };
        if (caution)
        {
            iconControl[!FAIconElement.ForegroundProperty] =
                new DynamicResourceExtension("SystemFillColorCautionBrush");
        }

        var text = new TextBlock
        {
            Text = summary,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 14,
        };
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 12,
        };
        grid.Children.Add(iconControl);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        return grid;
    }

    private static Control CreateStats(LfsPurgePreview preview)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto"),
            RowSpacing = 6,
        };
        AddStat(
            0,
            Strings.VersionControl_CompactHistoryFilesLabel,
            string.Format(
                CultureInfo.CurrentCulture,
                Strings.VersionControl_CompactHistoryFileCountFormat,
                preview.Paths.Count));
        AddStat(
            1,
            Strings.VersionControl_CompactHistorySizeLabel,
            FormatBytes(preview.ObjectSizeBytes));
        AddStat(
            2,
            Strings.VersionControl_CompactHistoryRefsLabel,
            string.Format(
                CultureInfo.CurrentCulture,
                Strings.VersionControl_CompactHistoryRefCountFormat,
                preview.PushTargets.Count));

        var border = new Border
        {
            Padding = new Thickness(12, 10),
            CornerRadius = new CornerRadius(6),
            Child = grid,
        };
        border[!Border.BackgroundProperty] =
            new DynamicResourceExtension("SubtleFillColorSecondaryBrush");
        return border;

        void AddStat(int row, string label, string value)
        {
            var labelBlock = new TextBlock
            {
                Text = label,
                VerticalAlignment = VerticalAlignment.Center,
            };
            labelBlock[!TextBlock.ForegroundProperty] =
                new DynamicResourceExtension("TextFillColorSecondaryBrush");
            var valueBlock = new TextBlock
            {
                Text = value,
                FontWeight = FontWeight.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetRow(labelBlock, row);
            Grid.SetRow(valueBlock, row);
            Grid.SetColumn(valueBlock, 1);
            grid.Children.Add(labelBlock);
            grid.Children.Add(valueBlock);
        }
    }

    private static Control CreatePaths(LfsPurgePreview preview)
    {
        var paths = new StackPanel { Spacing = 3 };
        paths.Children.Add(new TextBlock
        {
            Text = Strings.VersionControl_CompactHistoryPathsHeader,
            FontWeight = FontWeight.SemiBold,
            Margin = new Thickness(0, 0, 0, 3),
        });
        foreach (string path in preview.Paths.Take(MaxListedPaths))
        {
            paths.Children.Add(new TextBlock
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
            paths.Children.Add(new TextBlock
            {
                Text = string.Format(
                    CultureInfo.CurrentCulture,
                    Strings.VersionControl_CompactHistoryMorePathsFormat,
                    remaining),
                Margin = new Thickness(0, 3, 0, 0),
            });
        }

        var border = new Border
        {
            Padding = new Thickness(12, 10),
            CornerRadius = new CornerRadius(6),
            Child = paths,
        };
        border[!Border.BackgroundProperty] =
            new DynamicResourceExtension("SubtleFillColorSecondaryBrush");
        return border;
    }

    private static Control CreateWarning(string message)
    {
        var icon = new FluentIcon
        {
            Icon = Icon.Warning,
            FontSize = 18,
            VerticalAlignment = VerticalAlignment.Top,
        };
        icon[!FAIconElement.ForegroundProperty] =
            new DynamicResourceExtension("SystemFillColorCautionBrush");
        var text = new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 10,
        };
        grid.Children.Add(icon);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var border = new Border
        {
            Padding = new Thickness(12, 10),
            CornerRadius = new CornerRadius(6),
            Child = grid,
        };
        border[!Border.BackgroundProperty] =
            new DynamicResourceExtension("SystemFillColorCautionBackgroundBrush");
        return border;
    }

    private static Control CreateNote(string message)
    {
        var text = new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
        };
        text[!TextBlock.ForegroundProperty] =
            new DynamicResourceExtension("TextFillColorSecondaryBrush");
        return text;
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

    private static string FormatUpstreamBranch(string upstreamRef)
    {
        const string Origin = "refs/remotes/origin/";
        if (upstreamRef.StartsWith(Origin, StringComparison.Ordinal))
        {
            return upstreamRef[Origin.Length..];
        }

        const string Local = "refs/heads/";
        return upstreamRef.StartsWith(Local, StringComparison.Ordinal)
            ? upstreamRef[Local.Length..]
            : upstreamRef;
    }
}
