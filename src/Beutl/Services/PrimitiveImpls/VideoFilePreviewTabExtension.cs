using System.Diagnostics.CodeAnalysis;
using Avalonia.Controls;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.UI.Controls;
using FluentIconSource = FluentIcons.Avalonia.Fluent.FluentIconSource;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Services.PrimitiveImpls;

// The tab of a video file from the file tab. It is not registered, so no list offers it, and no layout keeps it.
internal sealed class VideoFilePreviewTabExtension : ToolTabExtension
{
    public static readonly VideoFilePreviewTabExtension Instance = new();

    public override string Name => "Video file preview";
    public override string DisplayName => Strings.Preview;
    public override string? Header => null;
    public override bool CanMultiple => false;
    public override bool ReuseContentAcrossActivation => true;
    public override DockAnchor DefaultAnchor => DockAnchor.Player;

    public override FAIconSource? GetIcon() => new FluentIconSource { Icon = Icon.Video };

    public override bool TryCreateContent(IEditorContext editorContext, [NotNullWhen(true)] out Control? control)
    {
        control = editorContext is EditViewModel ? new VideoFilePreviewTabView() : null;
        return control is not null;
    }

    // Only with a file.
    public override bool TryCreateContext(IEditorContext editorContext, [NotNullWhen(true)] out IToolContext? context)
    {
        context = null;
        return false;
    }
}
