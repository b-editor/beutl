using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.SceneSettingsTab;
using Beutl.Editor.Components.SceneSettingsTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Dock;
using Beutl.Views;
using Dock.Model.Core;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.HeadlessUITests;

// A tool tab that locates a place keeps itself in front unless it asks for the place's details.
[TestFixture]
public sealed class SceneLocatorTests
{
    private static readonly MediaTime s_duration = MediaTime.FromSeconds(30);

    [AvaloniaTest]
    public async Task LocateWithoutRevealKeepsTheRightDockFrontTabAndStillSelectsAndSeeks()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            "locator-keeps-front",
            duration: s_duration
        );
        Element clip = AddClip(scene, new RectShape());
        editor.DockHost.OpenToolTabFromExtension(SceneSettingsTabExtension.Instance, target: null);
        var window = ShowEditor(editor);
        try
        {
            IEditorClock clock = editor.GetRequiredService<IEditorClock>();
            clock.Seek(MediaTime.Zero);
            BeutlToolDockable settings = Tool<SceneSettingsTabViewModel>(editor);
            Assert.That(FrontTool(settings), Is.SameAs(settings.ToolContext), "Scene Settings must start in front.");

            ((ISceneLocator)editor).Locate(
                new SceneLocation { Scene = scene, Element = clip },
                SceneLocateOptions.None
            );
            HeadlessTestHelpers.Settle();

            BeutlToolDockable? properties = ElementProperty(editor, clip);
            Assert.Multiple(() =>
            {
                Assert.That(editor.GetRequiredService<IEditorSelection>().SelectedObject.Value, Is.SameAs(clip));
                Assert.That(clock.CurrentTime.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
                Assert.That(properties, Is.Not.Null, "Element Property must show the clip.");
                Assert.That(properties?.Owner, Is.SameAs(settings.Owner), "Element Property must share the dock.");
                Assert.That(FrontTool(settings), Is.SameAs(settings.ToolContext));
            });
        }
        finally
        {
            window.Close();
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task LocateWithoutRevealBringsTheTimelineInFrontOfTheGraphEditor()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            "locator-graph-editor",
            duration: s_duration
        );
        var shape = new RectShape();
        var animation = new KeyFrameAnimation<float>();
        var keyFrame = new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(1.5) }, Value = { Value = 60 } };
        animation.KeyFrames.Add(keyFrame);
        shape.Width.SetKeyFrameAnimation(animation);
        Element clip = AddClip(scene, shape);
        var graphEditor = new GraphEditorTabViewModel(editor);
        Assert.That(
            editor.DockHost.OpenToolTab(graphEditor, editor.DockHost.Factory.GetAnchoredDock(DockAnchor.Bottom)),
            Is.True
        );
        var window = ShowEditor(editor);
        try
        {
            BeutlToolDockable timeline = Tool<TimelineTabViewModel>(editor);
            BeutlToolDockable graphEditorTool = editor
                .DockHost.Factory.EnumerateTools()
                .Single(tool => tool.ToolContext == graphEditor);
            Assert.That(
                graphEditorTool.Owner,
                Is.SameAs(timeline.Owner),
                "The Graph Editor must share the timeline's dock."
            );
            Assert.That(FrontTool(timeline), Is.SameAs(graphEditor), "The Graph Editor must start in front.");

            ((ISceneLocator)editor).Locate(
                new SceneLocation
                {
                    Scene = scene,
                    Element = clip,
                    Animation = animation,
                    KeyFrame = keyFrame,
                },
                SceneLocateOptions.None
            );
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(FrontTool(timeline), Is.SameAs(timeline.ToolContext));
                Assert.That(editor.GetRequiredService<IEditorSelection>().SelectedObject.Value, Is.SameAs(clip));
                Assert.That(
                    editor.GetRequiredService<IEditorClock>().CurrentTime.Value,
                    Is.EqualTo(clip.Start.Value + keyFrame.KeyTime.Value)
                );
            });
        }
        finally
        {
            window.Close();
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task LocateWithRevealPropertiesBringsElementPropertyToTheFront()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            "locator-reveal-properties",
            duration: s_duration
        );
        Element clip = AddClip(scene, new RectShape());
        editor.DockHost.OpenToolTabFromExtension(SceneSettingsTabExtension.Instance, target: null);
        var window = ShowEditor(editor);
        try
        {
            BeutlToolDockable settings = Tool<SceneSettingsTabViewModel>(editor);
            Assert.That(FrontTool(settings), Is.SameAs(settings.ToolContext), "Scene Settings must start in front.");

            ((ISceneLocator)editor).Locate(
                new SceneLocation { Scene = scene, Element = clip },
                SceneLocateOptions.RevealProperties
            );
            HeadlessTestHelpers.Settle();

            BeutlToolDockable? properties = ElementProperty(editor, clip);
            Assert.That(properties, Is.Not.Null, "Element Property must show the clip.");
            Assert.Multiple(() =>
            {
                Assert.That(properties!.Owner, Is.SameAs(settings.Owner), "Element Property must share the dock.");
                Assert.That(FrontTool(settings), Is.SameAs(properties.ToolContext));
            });
        }
        finally
        {
            window.Close();
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task RevealingVisiblePropertiesLeavesTheTabInFrontAlsoForAKeyFrame()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            "locator-visible-properties",
            duration: s_duration
        );
        var shape = new RectShape();
        var animation = new KeyFrameAnimation<float>();
        var keyFrame = new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(1.5) }, Value = { Value = 60 } };
        animation.KeyFrames.Add(keyFrame);
        shape.Width.SetKeyFrameAnimation(animation);
        Element clip = AddClip(scene, shape);
        editor.DockHost.OpenToolTabFromExtension(SceneSettingsTabExtension.Instance, target: null);
        var window = ShowEditor(editor);
        try
        {
            BeutlToolDockable settings = Tool<SceneSettingsTabViewModel>(editor);
            var place = new SceneLocation
            {
                Scene = scene,
                Element = clip,
                TargetObject = shape,
                PropertyName = nameof(RectShape.Width),
            };
            ((ISceneLocator)editor).Locate(place, SceneLocateOptions.None);
            HeadlessTestHelpers.Settle();
            var properties = (ElementPropertyTabViewModel)ElementProperty(editor, clip)!.ToolContext;
            int revealed = 0;
            using var reveal = properties.RevealRequested.Subscribe(target =>
                revealed += target.Property is null ? 0 : 1
            );

            ((ISceneLocator)editor).Locate(place, SceneLocateOptions.RevealVisibleProperties);
            HeadlessTestHelpers.Settle();
            Assert.That(revealed, Is.EqualTo(1));
            ((ISceneLocator)editor).Locate(
                place with
                {
                    Animation = animation,
                    KeyFrame = keyFrame,
                },
                SceneLocateOptions.RevealVisibleProperties
            );
            HeadlessTestHelpers.Settle();
            Assert.That(revealed, Is.EqualTo(2));
            Assert.That(FrontTool(settings), Is.SameAs(settings.ToolContext));
        }
        finally
        {
            window.Close();
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task LocatingASpanSeeksAndFlashesItWithoutSelecting()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            "locator-span",
            duration: s_duration
        );
        var window = ShowEditor(editor);
        try
        {
            TimelineTabViewModel timeline = editor.FindToolTab<TimelineTabViewModel>()!;
            var flashed = new List<Control>();
            using var flashing = AdornerLayer.AdornedElementProperty.Changed.Subscribe(e =>
            {
                if (
                    e.NewValue.GetValueOrDefault() is Control target
                    && target.FindAncestorOfType<TimelineTabView>() is not null
                )
                    flashed.Add(target);
            });
            var span = new TimeRange(MediaTime.FromSeconds(5), MediaTime.FromSeconds(2));

            ((ISceneLocator)editor).Locate(
                new SceneLocation
                {
                    Scene = scene,
                    Range = span,
                    LayerNumber = 3,
                },
                SceneLocateOptions.None
            );

            Assert.That(
                editor.GetRequiredService<IEditorClock>().CurrentTime.Value,
                Is.EqualTo(MediaTime.FromSeconds(5))
            );
            await HeadlessTestHelpers.WaitUntilAsync(() => flashed.Count > 0, message: "The span was not flashed.");
            Control outline = flashed.Single();
            float scale = timeline.Options.Value.Scale;
            Assert.Multiple(() =>
            {
                Assert.That(editor.GetRequiredService<IEditorSelection>().SelectedObject.Value, Is.Null);
                Assert.That(outline.Margin.Left, Is.EqualTo(span.Start.TimeToPixel(scale)).Within(0.01));
                Assert.That(outline.Margin.Top, Is.EqualTo(timeline.CalculateLayerTop(3)).Within(0.01));
                Assert.That(outline.Width, Is.EqualTo(span.Duration.TimeToPixel(scale)).Within(0.01));
                Assert.That(outline.Height, Is.EqualTo(timeline.LayerRowHeight.Value).Within(0.01));
                Assert.That(outline.IsHitTestVisible, Is.False);
            });
            if (HeadlessCapture.IsRequested)
            {
                // The outline is fully shown from 0.2 s to 1 s into its pulse.
                await Task.Delay(400);
                HeadlessTestHelpers.Render();
                HeadlessCapture.SaveIfRequested(window, nameof(SceneLocatorTests), "flashed-span");
            }
        }
        finally
        {
            window.Close();
            await TestReset.ResetShellAsync();
        }
    }

    private static BeutlToolDockable Tool<T>(EditViewModel editor)
        where T : IToolContext => editor.DockHost.Factory.EnumerateTools().Single(tool => tool.ToolContext is T);

    private static BeutlToolDockable? ElementProperty(EditViewModel editor, Element element) =>
        editor
            .DockHost.Factory.EnumerateTools()
            .SingleOrDefault(tool =>
                tool.ToolContext is ElementPropertyTabViewModel properties && properties.Element.Value == element
            );

    // The tool in front of the dock that holds tool.
    private static IToolContext? FrontTool(BeutlToolDockable tool) =>
        ((tool.Owner as IDock)?.ActiveDockable as BeutlToolDockable)?.ToolContext;

    private static Element AddClip(Scene scene, Beutl.Engine.EngineObject obj)
    {
        var clip = new Element
        {
            Name = { Value = "Located clip" },
            Uri = new Uri(Path.Combine(Path.GetDirectoryName(scene.Uri!.LocalPath)!, $"{Guid.NewGuid():N}.belm")),
            Start = { Value = MediaTime.FromSeconds(2) },
            Length = { Value = MediaTime.FromSeconds(4) },
        };
        clip.AddObject(obj);
        scene.Children.Add(clip);
        return clip;
    }

    private static Window ShowEditor(EditViewModel editor)
    {
        var window = new Window
        {
            Content = new EditView { DataContext = editor },
            Width = 1280,
            Height = 900,
            RequestedThemeVariant = ThemeVariant.Light,
        };
        window.Show();
        HeadlessTestHelpers.Render(5);
        return window;
    }
}
