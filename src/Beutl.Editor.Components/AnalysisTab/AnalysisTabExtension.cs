using System.Diagnostics.CodeAnalysis;
using Avalonia.Controls;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using FluentAvalonia.UI.Controls;
using FluentIconSource = FluentIcons.Avalonia.Fluent.FluentIconSource;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Editor.Components.AnalysisTab;

public abstract class AnalysisTabExtension : ToolTabExtension
{
    public override string? Header => null;
    public override bool CanMultiple => false;
    public override DockAnchor DefaultAnchor => DockAnchor.Right;

    public override FAIconSource? GetIcon() => new FluentIconSource { Icon = Icon.Cut };

    public override bool TryCreateContent(IEditorContext editorContext, [NotNullWhen(true)] out Control? control)
    {
        control = CreateView();
        return true;
    }

    protected abstract Control CreateView();

    public override bool TryCreateContext(IEditorContext editorContext, [NotNullWhen(true)] out IToolContext? context)
    {
        if (
            editorContext.GetService(typeof(Scene)) is Scene
            && editorContext.GetService(typeof(HistoryManager)) is HistoryManager
            && HasRequiredServices(editorContext)
        )
        {
            context = CreateContext(editorContext);
            return true;
        }

        context = null;
        return false;
    }

    protected virtual bool HasRequiredServices(IEditorContext editorContext) => true;

    protected abstract IToolContext CreateContext(IEditorContext editorContext);
}
