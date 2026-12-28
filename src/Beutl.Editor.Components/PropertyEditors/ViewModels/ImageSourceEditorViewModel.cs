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
    // How long the size of a picked file may hold up the window. One on a slow disk, or one that a cloud still has to deliver, takes
    // longer, and its picture keeps the size it has.
    private static readonly TimeSpan s_sizeTimeout = TimeSpan.FromSeconds(1);

    // Takes the file that a person picked. A picture that had none starts as one that is added with its file.
    internal void Open(string path) => Open(path, new Lazy<FrameFit>(() => FindFit(path)));

    // The fit is found once for all the elements that are edited.
    private void Open(string path, Lazy<FrameFit> fit)
    {
        if (IsDisposed || Mirrors((editor, _) => ((ImageSourceEditorViewModel)editor).Open(path, fit))) return;

        if (CanEdit.Value && GetEditingValue() is not { HasUri: true }
            && PropertyAdapter.GetEngineProperty() is { } property
            && property.GetOwnerObject() is SourceImage { FrameFit.Value: FrameFit.None } image && ReferenceEquals(property, image.Source))
        {
            image.FrameFit.Value = fit.Value;
        }

        SetValue(ImageSource.Open(path));
    }

    private FrameFit FindFit(string path)
    {
        if (this.GetService<Scene>() is not { } scene) return FrameFit.None;

        PixelSize frame = scene.FrameSize.Value;
        Task<FrameFit> fit = Task.Run(() => InitialFrameFit.Of(ImageSource.Open(path), frame));
        return fit.Wait(s_sizeTimeout) ? fit.Result : FrameFit.None;
    }
}
