using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Schema;

// A scene that is made once and placed several times with values of its own each time.
public sealed partial class SchemaGenerator
{
    private const string NameHolderId = "<new GUID for the name>";
    private const string ColorHolderId = "<new GUID for the color>";

    private static DeclarativeExample CreateSceneInputsExample()
    {
        JsonObject band = CreateInsertPatch("Band", lengthSeconds: 3, zIndex: 0, new JsonObject
        {
            ["$type"] = IdentityHelper.WriteDiscriminator(typeof(RectShape)),
            [nameof(RectShape.Width)] = 640,
            [nameof(RectShape.Height)] = 160,
            [nameof(RectShape.Fill)] = new JsonObject
            {
                ["$type"] = IdentityHelper.WriteDiscriminator(typeof(SolidColorBrush)),
                ["Expressions"] = CreateLinks(nameof(SolidColorBrush.Color), ColorHolderId, nameof(SolidColorBrush.Color))
            }
        });
        JsonObject name = CreateInsertPatch("Name", lengthSeconds: 3, zIndex: 1, new JsonObject
        {
            ["$type"] = IdentityHelper.WriteDiscriminator(typeof(TextBlock)),
            [nameof(TextBlock.Size)] = 64,
            ["Expressions"] = CreateLinks(nameof(TextBlock.Text), NameHolderId, nameof(TextBlock.Text))
        });
        return new DeclarativeExample(
            "insert-scene-inputs",
            "Gives a scene inputs: named values that a person changes in the Scene Settings tab, and that each placement of the scene can replace with its own (place-scene-with-input-values). The patch inserts a small name card, a band and a name, with the inputs Name and Band color. The value of an input is on its Holder, an object of the type that has the property, in the properties that PropertyNames lists; a property of the card links to it with the Holder's Id and the property's name under Expressions. Replace each <new GUID ...> with a GUID you make up, the same one in the Holder and in its links. createdIds gives the Id of each input, which a placement needs. New Elements, Objects and inputs omit Id.",
            new JsonObject
            {
                ["Elements"] = new JsonArray(band["Elements"]![0]!.DeepClone(), name["Elements"]![0]!.DeepClone()),
                [nameof(Scene.Inputs)] = new JsonArray(
                    CreateInputContent(nameof(CoreObject.Name), "Name", CreateNameHolder("Hanako Yamada", NameHolderId), nameof(TextBlock.Text)),
                    CreateInputContent(nameof(CoreObject.Name), "Band color", CreateColorHolder("#ff2563eb", ColorHolderId), nameof(SolidColorBrush.Color)))
            });
    }

    private static DeclarativeExample CreatePlacedSceneExample()
    {
        JsonObject Place(string elementName, double start, JsonArray? values)
        {
            var drawable = new JsonObject
            {
                ["$type"] = IdentityHelper.WriteDiscriminator(typeof(SceneDrawable)),
                [nameof(CoreObject.Name)] = "Name card",
                ["Expressions"] = CreateLinks(nameof(SceneDrawable.ReferencedScene), "<Id of the card's scene>", propertyPath: null)
            };
            if (values is not null) drawable[nameof(SceneDrawable.InputValues)] = values;
            var element = (JsonObject)CreateInsertPatch(elementName, lengthSeconds: 3, zIndex: 10, drawable)["Elements"]![0]!.DeepClone();
            element[nameof(Element.Start)] = TimeSpan.FromSeconds(start).ToString("c");
            return element;
        }

        return new DeclarativeExample(
            "place-scene-with-input-values",
            "Shows one scene twice on the timeline of another, the second time with a name and a band color of its own. Apply it to the outer scene, not to the card's. ReferencedScene takes the Id of the card's scene, which add_scene returned, under Expressions. An entry of InputValues replaces one input for this placement: InputId is the Id of the input, and Holder and PropertyNames are written as the input has them (insert-scene-inputs). An input without an entry shows the value of the scene and follows its changes. To change an entry later, patch its Holder under the entry's Id; {\"Id\": \"<entry>\", \"$delete\": true} shows the value of the scene again. The SceneDrawable is only the picture: a scene with sound also needs an Element with a SceneSound at the same time, which refers to the scene in the same way and has InputValues of its own for what is heard.",
            new JsonObject
            {
                ["Elements"] = new JsonArray(
                    Place("Hanako Yamada", 0, null),
                    Place("Ken Sato", 3, new JsonArray(
                        CreateInputContent(nameof(SceneInputValue.InputId), "<Id of the input Name>", CreateNameHolder("Ken Sato"), nameof(TextBlock.Text)),
                        CreateInputContent(nameof(SceneInputValue.InputId), "<Id of the input Band color>", CreateColorHolder("#ffe0683a"), nameof(SolidColorBrush.Color)))))
            });
    }

    private static JsonObject CreateLinks(string property, string objectId, string? propertyPath)
    {
        var link = new JsonObject { ["ObjectId"] = objectId };
        if (propertyPath is not null) link["PropertyPath"] = propertyPath;
        return new JsonObject { [property] = link };
    }

    // An input, or a placement's value for one: key says which.
    private static JsonObject CreateInputContent(string key, string value, JsonObject holder, string propertyName)
        => new()
        {
            [key] = value,
            [nameof(SceneInputContent.Holder)] = holder,
            [nameof(SceneInputContent.PropertyNames)] = new JsonArray(propertyName)
        };

    private static JsonObject CreateNameHolder(string text, string? id = null)
        => CreateHolder(typeof(TextBlock), id, nameof(TextBlock.Text), text);

    private static JsonObject CreateColorHolder(string color, string? id = null)
        => CreateHolder(typeof(SolidColorBrush), id, nameof(SolidColorBrush.Color), color);

    private static JsonObject CreateHolder(Type type, string? id, string property, string value)
    {
        var holder = new JsonObject { ["$type"] = IdentityHelper.WriteDiscriminator(type) };
        if (id is not null) holder[nameof(CoreObject.Id)] = id;
        holder[property] = value;
        return holder;
    }
}
