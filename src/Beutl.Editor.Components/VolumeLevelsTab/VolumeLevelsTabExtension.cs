using System.Diagnostics.CodeAnalysis;
using Avalonia.Controls;
using Beutl.Editor.Components.VolumeLevelsTab.ViewModels;
using Beutl.Editor.Components.VolumeLevelsTab.Views;
using Beutl.ProjectSystem;
using FluentAvalonia.UI.Controls;
using FluentIconSource = FluentIcons.Avalonia.Fluent.FluentIconSource;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Editor.Components.VolumeLevelsTab;

public sealed class VolumeLevelsTabExtension : ToolTabExtension
{
    public static readonly VolumeLevelsTabExtension Instance = new();

    public override string Name => "Level Volume";
    public override string DisplayName => Strings.LevelVolume;
    public override bool CanMultiple => false;
    public override DockAnchor DefaultAnchor => DockAnchor.Right;

    public override FAIconSource? GetIcon() => new FluentIconSource { Icon = Icon.Speaker2 };

    public override bool TryCreateContent(IEditorContext editorContext, [NotNullWhen(true)] out Control? control)
    {
        control = new VolumeLevelsTabView();
        return true;
    }

    public override bool TryCreateContext(IEditorContext editorContext, [NotNullWhen(true)] out IToolContext? context)
    {
        context = editorContext.GetService(typeof(Scene)) is Scene && editorContext.GetService(typeof(HistoryManager)) is HistoryManager
            ? new VolumeLevelsTabViewModel(editorContext)
            : null;
        return context is not null;
    }
}
