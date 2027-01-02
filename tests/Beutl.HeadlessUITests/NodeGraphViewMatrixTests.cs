using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Headless.NUnit;
using Beutl.Editor.Components.NodeGraphTab.ViewModels;
using Beutl.NodeGraph;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public class NodeGraphViewMatrixTests
{
    [AvaloniaTest]
    public async Task The_view_matrix_is_saved_the_same_in_every_culture()
    {
        await TestReset.ResetShellAsync();
        var editor = await TestShell.OpenNewSceneEditorAsync("node-view-matrix");
        using var vm = new NodeGraphViewModel(new GraphModel(), editor);
        var matrix = new Matrix(1.5, 0, 0, 1.5, -20.25, 8);
        vm.Matrix.Value = matrix;
        var json = new JsonObject();

        CultureInfo previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        try
        {
            vm.WriteToJson(json);
            Assert.That((string?)json["Matrix"], Is.EqualTo("1.5,0,0,1.5,-20.25,8"));

            vm.Matrix.Value = Matrix.Identity;
            vm.ReadFromJson(json);
            Assert.That(vm.Matrix.Value, Is.EqualTo(matrix));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [AvaloniaTest]
    public async Task An_unreadable_view_matrix_keeps_the_current_view()
    {
        await TestReset.ResetShellAsync();
        var editor = await TestShell.OpenNewSceneEditorAsync("node-view-matrix-bad");
        using var vm = new NodeGraphViewModel(new GraphModel(), editor);
        var matrix = Matrix.CreateTranslation(10, 20);
        vm.Matrix.Value = matrix;
        JsonNode?[] saved =
        [
            "1,5,0,0,1,5,-20,25,8", "1,0,0", "a,b,c,d,e,f", "NaN,0,0,1,0,0", "Infinity,0,0,1,0,0", "", 5, null
        ];

        foreach (JsonNode? value in saved)
        {
            var json = new JsonObject { ["Nodes"] = new JsonObject(), ["Matrix"] = value };
            Assert.DoesNotThrow(() => vm.ReadFromJson(json), json.ToJsonString());
            Assert.That(vm.Matrix.Value, Is.EqualTo(matrix), json.ToJsonString());
        }
    }
}
