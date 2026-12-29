using System.Diagnostics.CodeAnalysis;

using Avalonia.Controls;
using Beutl.ProjectSystem;
using Beutl.Services.OtherComputers;
using Beutl.ViewModels.Tools;

namespace Beutl.Services.PrimitiveImpls;

public sealed class SceneOutputExtension : OutputExtension
{
    public static readonly SceneOutputExtension Instance = new();

    public override string Name => "Scene Output";

    public override string DisplayName => "Scene Output";

    public override bool TryCreateContext(
        IEditorContext editorContext,
        [NotNullWhen(true)] out IOutputContext? context)
    {
        if (editorContext is IExportEditor editor)
        {
            context = new OutputViewModel(editor);
            return true;
        }
        else
        {
            context = null;
            return false;
        }
    }

    public override bool IsSupported(Type type) => type.IsAssignableTo(typeof(Scene));

    // The export panel has the settings of a scene itself.
    public override bool TryCreateControl(
        IEditorContext editorContext,
        IOutputContext context,
        IOutputExecutionController execution,
        [NotNullWhen(true)] out Control? control)
    {
        control = null;
        return false;
    }
}
