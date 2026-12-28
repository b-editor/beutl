using System.Diagnostics.CodeAnalysis;
using Avalonia.Controls;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using FluentAvalonia.UI.Controls;
using FluentIconSource = FluentIcons.Avalonia.Fluent.FluentIconSource;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Editor.Components.ElementPropertyTab;

public sealed partial class ElementPropertyTabExtension : ToolTabExtension
{
    public static readonly ElementPropertyTabExtension Instance = new();

    public override bool CanMultiple => true;

    public override string Name => "Element Property";

    public override string DisplayName => Strings.Properties;

    // Left out of the tool pickers: selecting an element opens this tool, and so does the menu for the settings of the scene.
    public override string? Header => null;

    public override DockAnchor DefaultAnchor => DockAnchor.Right;

    public override bool OpenByDefault => true;

    public override int DefaultOrder => 0;

    public override FAIconSource? GetIcon()
    {
        return new FluentIconSource { Icon = Icon.Wrench };
    }

    public override bool TryCreateContent(IEditorContext editorContext, [NotNullWhen(true)] out Control? control)
    {
        control = new ElementPropertyTabView();
        return true;
    }

    public override bool TryCreateContext(IEditorContext editorContext, [NotNullWhen(true)] out IToolContext? context)
    {
        context = new ElementPropertyTabViewModel(editorContext);
        return true;
    }
}
