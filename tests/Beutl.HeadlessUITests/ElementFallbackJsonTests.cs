using System.Reactive.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.Views;
using Beutl.Graphics;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Testing.Headless;
using Beutl.ViewModels;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class ElementFallbackJsonTests
{
    // Any fallback in an element's objects, not only FallbackEngineObject, shows the JSON it kept.
    [AvaloniaTest]
    public async Task A_fallback_drawable_shows_its_json()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync($"fallback-json-{Guid.NewGuid():N}");
        var fallback = new FallbackDrawable
        {
            Json = new JsonObject { ["$type"] = "Missing.Extension.Drawable", ["Size"] = 12 },
            Reason = FallbackReason.TypeNotFound,
        };
        var element = new Element
        {
            Length = { Value = MediaTime.FromSeconds(2) },
            Uri = new Uri(Path.Combine(BeutlHomeIsolation.CurrentHome!, $"fallback-json-{Guid.NewGuid():N}.belm")),
        };
        element.AddObject(fallback);
        editor.Scene.Children.Add(element);
        using var model = new ElementPropertyTabViewModel(editor) { ShowsAllProperties = { Value = true } };
        model.Element.Value = element;

        string? json = await model.Items.Single(item => item.Model == fallback).GetJsonString().FirstAsync();

        Assert.That(json, Is.EqualTo(fallback.Json.ToJsonString(JsonHelper.SerializerOptions)));
    }

    // The message, type name and JSON come before the rows of the fallback's base type instead of over them.
    [AvaloniaTest]
    public async Task A_fallback_drawable_shows_its_message_above_its_property_rows()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync($"fallback-layout-{Guid.NewGuid():N}");
        var fallback = new FallbackDrawable
        {
            Json = new JsonObject { ["$type"] = "Missing.Extension.Drawable" },
            Reason = FallbackReason.TypeNotFound,
        };
        var element = new Element
        {
            Length = { Value = MediaTime.FromSeconds(2) },
            Uri = new Uri(Path.Combine(BeutlHomeIsolation.CurrentHome!, $"fallback-layout-{Guid.NewGuid():N}.belm")),
        };
        element.AddObject(fallback);
        editor.Scene.Children.Add(element);
        using var model = new ElementPropertyTabViewModel(editor) { ShowsAllProperties = { Value = true } };
        model.Element.Value = element;
        var window = new Window
        {
            Content = new ElementPropertyTabView { DataContext = model },
            Width = 400,
            Height = 800,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            EngineObjectPropertyView entry = window.GetVisualDescendants().OfType<EngineObjectPropertyView>().Single();
            FallbackObjectView message = entry.GetVisualDescendants().OfType<FallbackObjectView>().Single();
            ItemsControl rows = entry.FindControl<ItemsControl>("propertiesList")!;

            Assert.Multiple(() =>
            {
                Assert.That(rows.Bounds.Height, Is.GreaterThan(0));
                Assert.That(
                    message.TranslatePoint(new Avalonia.Point(0, message.Bounds.Height), entry)!.Value.Y,
                    Is.LessThanOrEqualTo(rows.TranslatePoint(default, entry)!.Value.Y)
                );
            });
        }
        finally
        {
            window.Close();
        }
    }

    // The JSON editor is closed when the fallback is first shown, without being drawn on its way out, and opens and
    // closes like the editors in the property tab.
    [AvaloniaTest]
    public async Task The_json_editor_starts_closed_and_opens_like_the_property_editors()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync($"fallback-editor-{Guid.NewGuid():N}");
        var fallback = new FallbackDrawable
        {
            Json = new JsonObject { ["$type"] = "Missing.Extension.Drawable" },
            Reason = FallbackReason.TypeNotFound,
        };
        var element = new Element
        {
            Length = { Value = MediaTime.FromSeconds(2) },
            Uri = new Uri(Path.Combine(BeutlHomeIsolation.CurrentHome!, $"fallback-editor-{Guid.NewGuid():N}.belm")),
        };
        element.AddObject(fallback);
        editor.Scene.Children.Add(element);
        using var model = new ElementPropertyTabViewModel(editor) { ShowsAllProperties = { Value = true } };
        model.Element.Value = element;
        var window = new Window
        {
            Content = new ElementPropertyTabView { DataContext = model },
            Width = 400,
            Height = 800,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            FallbackObjectView view = window.GetVisualDescendants().OfType<FallbackObjectView>().Single();
            ToggleButton toggle = view.FindControl<ToggleButton>("editJsonToggle")!;
            TextBox box = view.FindControl<TextBox>("jsonTextBox")!;
            Control save = view.FindControl<Control>("jsonSaveButton")!;
            Assert.Multiple(() =>
            {
                Assert.That(box.IsVisible, Is.False, "The closed JSON editor was drawn.");
                Assert.That(save.IsVisible, Is.False, "The closed JSON editor's save button was drawn.");
                Assert.That(box.Opacity, Is.EqualTo(1), "The JSON editor was left part way through a fade.");
            });

            toggle.IsChecked = true;
            Assert.Multiple(() =>
            {
                Assert.That(box.IsVisible, Is.True);
                Assert.That(save.IsVisible, Is.True);
                Assert.That(
                    box.RenderTransform,
                    Is.TypeOf<Avalonia.Media.TranslateTransform>(),
                    "The JSON editor did not move into place."
                );
            });
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return box.Opacity == 1
                        && box.RenderTransform is null
                        && box.Text?.Contains("Missing.Extension.Drawable") == true;
                },
                message: "The JSON editor did not settle open with the JSON."
            );

            toggle.IsChecked = false;
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return !box.IsVisible && !save.IsVisible;
                },
                message: "The JSON editor did not close."
            );
            Assert.That(box.Opacity, Is.EqualTo(1), "The JSON editor was left part way through a fade.");
        }
        finally
        {
            window.Close();
        }
    }
}
