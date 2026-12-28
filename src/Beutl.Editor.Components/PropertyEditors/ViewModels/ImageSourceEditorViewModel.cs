using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

public sealed class ImageSourceEditorViewModel(IPropertyAdapter<ImageSource?> property)
    : LocalFileSourceEditorViewModel<ImageSource>(property)
{
    // Takes the file that a person picked. A picture that had none starts as one that is added with its file.
    internal void Open(string path)
    {
        if (IsDisposed || Mirrors((editor, _) => ((ImageSourceEditorViewModel)editor).Open(path))) return;

        ImageSource source = ImageSource.Open(path);
        if (CanEdit.Value && GetEditingValue() is not { HasUri: true }
            && PropertyAdapter.GetEngineProperty() is { } property
            && property.GetOwnerObject() is SourceImage { FrameFit.Value: FrameFit.None } image && ReferenceEquals(property, image.Source)
            && this.GetService<Scene>() is { } scene)
        {
            image.FrameFit.Value = InitialFrameFit.Of(source, scene.FrameSize.Value);
        }

        SetValue(source);
    }
}
