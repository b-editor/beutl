using System.Text.Json.Nodes;
using Avalonia.Controls;
using Beutl.Editor.Components.ArrangedProperties.Views;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;

namespace Beutl.Editor.Components.ArrangedProperties.ViewModels;

// A value of a material and the picture that it is multiplied with, in one field. Both belong to the view model that made them.
internal sealed class ImagedSettingViewModel(PropertyEditorViewModel value, TextureSourceEditorViewModel image, bool hasRoom) : IPropertyRowContext
{
    public PropertyEditorExtension Extension => ArrangedPropertiesExtension.Instance;

    public Control CreateRow() => new ImagedSettingRow(value, image, hasRoom);

    public void Accept(IPropertyEditorContextVisitor visitor)
    {
    }

    public void ReadFromJson(JsonObject json)
    {
    }

    public void WriteToJson(JsonObject json)
    {
    }

    public void Dispose()
    {
    }
}
