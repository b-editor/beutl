using System.Diagnostics.CodeAnalysis;
using Avalonia.Controls;
using Beutl.Editor.Components.Scene3DTab.ViewModels;
using Beutl.Editor.Components.Scene3DTab.Views;
using Beutl.Language;
using Beutl.ProjectSystem;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using FluentIconSource = FluentIcons.Avalonia.Fluent.FluentIconSource;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Editor.Components.Scene3DTab;

public sealed class Scene3DTabExtension : ToolTabExtension
{
    public static readonly Scene3DTabExtension Instance = new();

    public override string Name => "3D Scene";
    public override string DisplayName => GraphicsStrings.Scene3D;
    public override string Header => DisplayName;
    public override bool CanMultiple => false;
    public override DockAnchor DefaultAnchor => DockAnchor.Left;
    public override bool OpenByDefault => false;
    public override int DefaultOrder => 2;

    public override FAIconSource? GetIcon() => new FluentIconSource { Icon = Icon.CubeTree };

    public override bool TryCreateContent(IEditorContext editorContext, [NotNullWhen(true)] out Control? control)
    {
        control = editorContext.Object is Scene ? new Scene3DTabView() : null;
        return control is not null;
    }

    public override bool TryCreateContext(IEditorContext editorContext, [NotNullWhen(true)] out IToolContext? context)
    {
        context =
            editorContext.Object is Scene scene && editorContext.GetService<IScene3DTabHost>() is { } host
                ? new Scene3DTabViewModel(editorContext, scene, host)
                : null;
        return context is not null;
    }
}
