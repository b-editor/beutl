using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Beutl.Editor.Components.AgentTab.ViewModels;
using FluentIcons.Avalonia.Fluent;
using FluentIcons.Common;

namespace Beutl.Editor.Components.AgentTab.Views;

// Card images follow the Markdown image policy: a local file (absolute, file://, or relative to the project directory)
// that resolves without leaving the machine and is a decodable image within the attachment size limit.
internal static class AgentUiImageSource
{
    public static string? Resolve(string? image, string? projectDirectory, AgentMovedFiles? movedFiles = null)
        => AgentMarkdownLocalPath.Decode(image, allowAbsolutePath: true, allowQueryOrFragment: true) is { } destination
            && AgentMarkdownLocalPath.Resolve(destination, projectDirectory, movedFiles) is { IsDirectory: false, FullPath: var path }
            && AgentMarkdownLocalPath.IsLocalImageFile(path)
                ? path : null;

    // Never throws: a missing, remote, oversized, or undecodable image returns (null, null).
    public static (string? Path, Bitmap? Bitmap) Load(string? image, string? projectDirectory, int maxWidth, int maxHeight, AgentMovedFiles? movedFiles = null)
    {
        try
        {
            return Resolve(image, projectDirectory, movedFiles) is { } path
                && AgentImagePreview.DecodeFile(path, maxWidth, maxHeight) is { } bitmap
                    ? (path, bitmap) : (null, null);
        }
        catch (Exception ex) when (!Beutl.Utilities.ExceptionHelpers.ContainsFatalFailure(ex))
        {
            return (null, null);
        }
    }

    // Decodes the images off the UI thread, then applies them on it, or disposes them if ct was cancelled meanwhile.
    public static async Task LoadAsync(
        IReadOnlyList<string?> images, string? projectDirectory, int maxWidth, int maxHeight, CancellationToken ct,
        Action<(string? Path, Bitmap? Bitmap)[]> apply, AgentMovedFiles? movedFiles = null)
    {
        (string? Path, Bitmap? Bitmap)[] loaded = await Task.Run(() => images
            .Select(image => Load(image, projectDirectory, maxWidth, maxHeight, movedFiles))
            .ToArray());
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (ct.IsCancellationRequested)
            {
                foreach ((_, Bitmap? bitmap) in loaded)
                    bitmap?.Dispose();
                return;
            }
            apply(loaded);
        });
    }

    public static Task OpenLightboxAsync(Control source, string caption, string path)
        => AgentImageLightbox.OpenAsync(source, caption, path,
            () => AgentMarkdownLocalPath.IsLocalImageFile(path) ? AgentImagePreview.LoadFile(path) : null);

    // The neutral tile shown in place of an image that cannot be shown.
    public static Control CreatePlaceholder()
    {
        var panel = new StackPanel
        {
            Spacing = 4,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new FluentIcon
                {
                    Icon = Icon.ImageProhibited,
                    FontSize = 20,
                    HorizontalAlignment = HorizontalAlignment.Center
                },
                new TextBlock
                {
                    Text = AgentStrings.SurfaceNoPreview,
                    Classes = { "agent-caption" },
                    TextAlignment = TextAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                }
            }
        };
        ToolTip.SetTip(panel, AgentStrings.SurfaceImageUnavailable);
        return panel;
    }
}

// Lays its children out in equal columns: as many as fit at MinColumnWidth, up to MaxColumns. Each row is as tall as
// its tallest child.
internal sealed class AgentUiColumnsPanel : Panel
{
    private readonly List<double> _rowHeights = [];

    public double MinColumnWidth { get; init; } = 220;
    public int MaxColumns { get; init; } = 2;
    public double Spacing { get; init; } = 8;
    public int Columns { get; private set; } = 1;

    private int GetColumns(double width)
    {
        int fit = (int)Math.Floor((width + Spacing) / (MinColumnWidth + Spacing));
        return Math.Clamp(fit, 1, Math.Max(1, MaxColumns));
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = double.IsFinite(availableSize.Width)
            ? availableSize.Width
            : MinColumnWidth * MaxColumns + Spacing * (MaxColumns - 1);
        Columns = GetColumns(width);
        double cellWidth = Math.Max(0, (width - Spacing * (Columns - 1)) / Columns);

        _rowHeights.Clear();
        for (int i = 0; i < Children.Count; i++)
        {
            Control child = Children[i];
            child.Measure(new Size(cellWidth, double.PositiveInfinity));
            int row = i / Columns;
            if (row == _rowHeights.Count)
                _rowHeights.Add(0);
            _rowHeights[row] = Math.Max(_rowHeights[row], child.DesiredSize.Height);
        }

        double height = _rowHeights.Sum() + Spacing * Math.Max(0, _rowHeights.Count - 1);
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        int columns = Columns;
        // Measured at another width: lay out the measured rows now and measure again at this width.
        if (GetColumns(finalSize.Width) != columns)
            InvalidateMeasure();

        double cellWidth = Math.Max(0, (finalSize.Width - Spacing * (columns - 1)) / columns);
        double y = 0;
        for (int i = 0; i < Children.Count; i++)
        {
            int row = i / columns;
            int column = i % columns;
            if (column == 0 && row > 0)
                y += _rowHeights[row - 1] + Spacing;
            Children[i].Arrange(new Rect(column * (cellWidth + Spacing), y, cellWidth, _rowHeights[row]));
        }
        return finalSize;
    }
}

// Gives its child the full width and a height of width * Ratio, so image previews keep one shape at any dock width.
internal sealed class AgentUiAspectDecorator : Decorator
{
    public double Ratio { get; init; } = 9.0 / 16.0;

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = double.IsFinite(availableSize.Width) ? availableSize.Width : 320;
        double height = Math.Min(width * Ratio, availableSize.Height);
        Child?.Measure(new Size(width, height));
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Child?.Arrange(new Rect(finalSize));
        return finalSize;
    }
}
