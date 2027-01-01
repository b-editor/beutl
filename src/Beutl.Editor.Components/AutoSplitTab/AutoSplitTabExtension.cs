using System.Diagnostics.CodeAnalysis;
using Avalonia.Controls;
using Beutl.Editor.Components.AutoSplitTab.ViewModels;
using Beutl.Editor.Components.AutoSplitTab.Views;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using FluentAvalonia.UI.Controls;
using FluentIconSource = FluentIcons.Avalonia.Fluent.FluentIconSource;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Editor.Components.AutoSplitTab;

// Silences and cuts had a tab each.
[FormerPersistedName("[Beutl.Editor.Components].SilenceSplitTab:SilenceSplitTabExtension")]
[FormerPersistedName("[Beutl.Editor.Components].CutDetectionTab:CutDetectionTabExtension")]
public sealed class AutoSplitTabExtension : ToolTabExtension
{
    public static readonly AutoSplitTabExtension Instance = new();

    public override string Name => "Auto Split";
    public override string DisplayName => Strings.AutoSplit;
    // It opens from the menu of what it is to split.
    public override string? Header => null;
    public override bool CanMultiple => false;
    public override DockAnchor DefaultAnchor => DockAnchor.Right;
    public override FAIconSource? GetIcon() => new FluentIconSource { Icon = Icon.Cut };

    public override bool TryCreateContent(IEditorContext editorContext, [NotNullWhen(true)] out Control? control)
    {
        control = new AutoSplitTabView();
        return true;
    }

    public override bool TryCreateContext(IEditorContext editorContext, [NotNullWhen(true)] out IToolContext? context)
    {
        context = editorContext.GetService(typeof(Scene)) is Scene
            && editorContext.GetService(typeof(HistoryManager)) is HistoryManager
            && editorContext.GetService(typeof(IPreviewPlayer)) is IPreviewPlayer
                ? new AutoSplitTabViewModel(editorContext)
                : null;
        return context is not null;
    }
}
