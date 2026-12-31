using System.Diagnostics.CodeAnalysis;
using Avalonia.Controls;
using Beutl.Editor.Components.TranscriptTab.ViewModels;
using Beutl.Editor.Components.TranscriptTab.Views;
using Beutl.ProjectSystem;
using Beutl.Speech;
using Beutl.Speech.Editing;
using FluentAvalonia.UI.Controls;
using FluentIconSource = FluentIcons.Avalonia.Fluent.FluentIconSource;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Editor.Components.TranscriptTab;

public sealed class TranscriptTabExtension : ToolTabExtension
{
    public static readonly TranscriptTabExtension Instance = new();

    public override string Name => "Transcript";

    public override string DisplayName => Strings.Transcript;

    public override string? Header => Strings.Transcript;

    public override bool CanMultiple => false;

    public override DockAnchor DefaultAnchor => DockAnchor.Right;

    public override FAIconSource? GetIcon() => new FluentIconSource { Icon = Icon.SlideText };

    public override bool TryCreateContent(IEditorContext editorContext, [NotNullWhen(true)] out Control? control)
    {
        control = new TranscriptTabView();
        return true;
    }

    public override bool TryCreateContext(IEditorContext editorContext, [NotNullWhen(true)] out IToolContext? context)
    {
        context = editorContext.GetService(typeof(Scene)) is Scene && editorContext.GetService(typeof(TranscriptionService)) is TranscriptionService
            ? new TranscriptTabViewModel(editorContext)
            : null;
        return context != null;
    }
}
