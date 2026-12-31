using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Audio;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.AudioVisualizers;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transitions;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using NAudio.Wave;
using TextBlock = Beutl.Graphics.Shapes.TextBlock;

namespace Beutl.HeadlessUITests;

// The fields for the inputs of a scene in the panels of the two elements that a scene with sound is placed as.
[TestFixture]
[NonParallelizable]
public sealed class PlacedSceneSoundInputTests
{
    [AvaloniaTest]
    public async Task The_picture_and_the_sound_have_the_inputs_that_each_of_them_uses()
    {
        using Host host = await Host.OpenAsync();
        host.AddInput("Title", [host.Text.Text]);
        Assert.Multiple(() =>
        {
            Assert.That(host.Picture.Names, Is.EqualTo(new[] { "Title" }));
            Assert.That(host.Sound.Names, Is.Empty, "Without inputs for the sound there is no section.");
        });

        SceneInput volume = host.AddInput("Volume", [host.Music.Gain]);
        host.AddInput("Speed", [host.Video.Speed], [host.Music.Speed]);
        Assert.Multiple(() =>
        {
            Assert.That(host.Picture.Names, Is.EqualTo(new[] { "Title", "Speed" }));
            Assert.That(host.Sound.Names, Is.EqualTo(new[] { "Volume", "Speed" }));
            Assert.That(host.Sound.Sections[1].Title, Is.EqualTo(Strings.SceneInputs));
            Assert.That(host.Sound.Sections[^1].Title, Is.EqualTo(GraphicsStrings.Effects));
        });

        // The panels follow the links while they are open.
        host.Music.Gain.Expression = null;
        HeadlessTestHelpers.Render(3);
        Assert.That(host.Sound.Names, Is.EqualTo(new[] { "Speed" }));
        SceneInputOperations.Link(volume, [host.Music.Gain]);
        HeadlessTestHelpers.Render(3);
        Assert.That(host.Sound.Names, Is.EqualTo(new[] { "Volume", "Speed" }));

        // The picture follows the volume of the music, and so the input.
        host.Text.Opacity.Expression = new ReferenceExpression<float>(host.Music.Id.Value, nameof(Sound.Gain));
        HeadlessTestHelpers.Render(3);
        Assert.That(host.Picture.Names, Is.EqualTo(new[] { "Title", "Volume", "Speed" }));
    }

    [AvaloniaTest]
    public async Task A_picture_has_the_inputs_of_a_sound_that_it_shows_and_those_of_its_transitions()
    {
        using Host host = await Host.OpenAsync();
        host.AddInput("Music", [host.Music.Source]);
        SceneInput volume = host.AddInput("Volume", [host.Music.Gain]);
        host.AddInput("Pan", [host.Music.Pan]);
        Assert.That(host.Picture.Names, Is.Empty);

        host.Scene.Children[0].EnterTransition.Value = new GlitchTransition
        {
            Strength = { Expression = new ReferenceExpression<float>(volume.Holder.Value!.Id.Value, nameof(Sound.Gain)) }
        };
        HeadlessTestHelpers.Render(3);
        Assert.That(host.Picture.Names, Is.EqualTo(new[] { "Volume" }));

        host.Scene.Children[1].AddObject(new AudioWaveformDrawable
        {
            Source = { Expression = new ReferenceExpression<Sound?>(host.Music.Id.Value) }
        });
        HeadlessTestHelpers.Render(3);
        Assert.That(host.Picture.Names, Is.EqualTo(new[] { "Music", "Volume", "Pan" }));
    }

    [AvaloniaTest]
    public async Task A_value_of_the_sound_is_its_own_and_can_be_reverted()
    {
        using Host host = await Host.OpenAsync();
        SceneInput volume = host.AddInput("Volume", [host.Music.Gain]);
        host.AddInput("Speed", [host.Video.Speed], [host.Music.Speed]);

        await host.Sound.TypeAsync("Volume", "45");
        await host.Sound.TypeAsync("Speed", "150");
        Assert.Multiple(() =>
        {
            Assert.That(host.PlacedSound.InputValues.Select(value => ((SourceSound)value.Holder.Value!).Gain.Value), Has.Member(45));
            Assert.That(((SourceSound)volume.Holder.Value!).Gain.Value, Is.EqualTo(80), "The scene keeps its value.");
            Assert.That(host.PlacedPicture.InputValues, Is.Empty, "The picture keeps the speed of the scene.");
        });

        host.Sound.Revert("Volume");
        Assert.That(host.PlacedSound.InputValues.Select(value => value.InputId.Value), Has.No.Member(volume.Id.Value));
        host.Editor.HistoryManager.Undo();
        HeadlessTestHelpers.Render(3);
        Assert.That(host.PlacedSound.InputValues.Select(value => value.InputId.Value), Has.Member(volume.Id.Value));
    }

    // Older projects have such values, as a picture had every input before a sound could take any.
    [AvaloniaTest]
    public async Task A_picture_keeps_a_value_it_has_for_a_sound_until_it_is_reverted()
    {
        using Host host = await Host.OpenAsync();
        SceneInput volume = host.AddInput("Volume", [host.Music.Gain]);
        Assert.That(host.Picture.Names, Is.Empty);

        var value = new SceneInputValue { InputId = { Value = volume.Id.Value } };
        value.PropertyNames.Add(nameof(Sound.Gain));
        value.Holder.Value = new SourceSound();
        host.PlacedPicture.InputValues.Add(value);
        HeadlessTestHelpers.Render(3);
        Assert.That(host.Picture.Names, Is.EqualTo(new[] { "Volume" }));

        host.Picture.Revert("Volume");
        Assert.That(host.Picture.Names, Is.Empty);
    }

    // The property tabs of the two elements, side by side.
    private sealed class Host : IDisposable
    {
        private Host(EditViewModel editor, Scene scene, Element picture, Element sound, SourceVideo video, TextBlock text, SourceSound music)
        {
            Editor = editor;
            Scene = scene;
            Video = video;
            Text = text;
            Music = music;
            PlacedPicture = (SceneDrawable)picture.Objects.Single();
            PlacedSound = (SceneSound)sound.Objects.Single();
            Picture = new Panel(editor, picture);
            Sound = new Panel(editor, sound);
        }

        public EditViewModel Editor { get; }

        public Scene Scene { get; }

        public SourceVideo Video { get; }

        public TextBlock Text { get; }

        public SourceSound Music { get; }

        public SceneDrawable PlacedPicture { get; }

        public SceneSound PlacedSound { get; }

        public Panel Picture { get; }

        public Panel Sound { get; }

        public static async Task<Host> OpenAsync()
        {
            await TestReset.ResetShellAsync();
            (Project project, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("outer", duration: MediaTime.FromSeconds(10));
            string folder = Path.GetDirectoryName(project.Uri!.LocalPath)!;
            string file = Path.Combine(folder, "music.wav");
            using (var writer = new WaveFileWriter(file, WaveFormat.CreateIeeeFloatWaveFormat(8000, 1)))
            {
                float[] samples = [.. Enumerable.Range(0, 8 * 8000).Select(i => MathF.Sin(i * 0.3f) * MathF.Exp(-(i % 4000) / 1500f))];
                writer.WriteSamples(samples, 0, samples.Length);
            }

            var video = new SourceVideo();
            var text = new TextBlock { Text = { Value = "Summer" } };
            var music = new SourceSound { Source = { Value = SoundSource.Open(file) }, Gain = { Value = 80 } };
            var scene = new Scene(640, 360, "Opening")
            {
                Uri = new Uri(Path.Combine(folder, $"{Guid.NewGuid():N}.scene")),
                Duration = { Value = MediaTime.FromSeconds(8) },
            };
            foreach (EngineObject content in new EngineObject[] { video, text, music })
            {
                var element = new Element { Length = { Value = MediaTime.FromSeconds(8) }, ZIndex = { Value = scene.Children.Count } };
                element.AddObject(content);
                scene.Children.Add(element);
            }

            project.Items.Add(scene);
            Element picture = await PlaceAsync(new SceneDrawable { ReferencedScene = { Expression = Expression.CreateReference<Scene?>(scene.Id.Value) } }, 0);
            Element sound = await PlaceAsync(new SceneSound { ReferencedScene = { Expression = Expression.CreateReference<Scene?>(scene.Id.Value) } }, 1);
            editor.GetRequiredService<IEditorSelection>().Select(sound);
            HeadlessTestHelpers.Settle();
            return new Host(editor, scene, picture, sound, video, text, music);

            async Task<Element> PlaceAsync(EngineObject content, int layer)
                => (await TestShell.AddElementAsync(editor, () => content, MediaTime.Zero, MediaTime.FromSeconds(4), layer)).Elements.Single();
        }

        // As the menu of a field makes an input: first the input, and then the links to it.
        public SceneInput AddInput(string name, params IProperty[][] rows)
        {
            SceneInput input = SceneInputOperations.Create(Scene, rows[0], MediaTime.Zero);
            input.Name.Value = name;
            foreach (IProperty[] row in rows)
                SceneInputOperations.Link(input, row);
            Editor.HistoryManager.Commit("test setup");
            HeadlessTestHelpers.Render(3);
            return input;
        }

        public void Dispose()
        {
            Picture.Dispose();
            Sound.Dispose();
        }
    }

    private sealed class Panel : IDisposable
    {
        private readonly ElementPropertyTabViewModel _tab;
        private readonly Window _window;

        public Panel(EditViewModel editor, Element element)
        {
            _tab = new ElementPropertyTabViewModel(editor);
            _tab.Element.Value = element;
            _window = new Window { Content = new ElementPropertyTabView { DataContext = _tab }, Width = 400, Height = 640 };
            _window.Show();
            HeadlessTestHelpers.Render(3);
        }

        public IReadOnlyList<PropertySectionViewModel> Sections => _tab.Items[0].Fields.Sections;

        // Of the inputs, in the order of the panel.
        public string?[] Names => [.. Fields.Select(item => item.RowName)];

        private IEnumerable<PropertyEditorViewModel> Fields
            => Sections.OfType<PlacedSceneInputsSectionViewModel>().SelectMany(section => section.Fields).Cast<PropertyEditorViewModel>();

        public async Task TypeAsync(string name, string text)
        {
            await PropertyLinkTestSupport.TypeNumberAsync(_window, Control(name), text);
            HeadlessTestHelpers.Render(3);
        }

        public void Revert(string name)
        {
            PropertyEditor control = Control(name);
            var menu = (FAMenuFlyout)control.ContextFlyout!;
            menu.ShowAt(control);
            HeadlessTestHelpers.Render(3);
            FAMenuFlyoutItem item = menu.Items.OfType<FAMenuFlyoutItem>().Single(entry => entry.Name == "revertToSceneValueItem");
            menu.Hide();
            Assert.That(item is { IsVisible: true, IsEnabled: true });
            item.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            HeadlessTestHelpers.Render(3);
        }

        public void Dispose()
        {
            _window.Close();
            _tab.Dispose();
        }

        private PropertyEditor Control(string name)
        {
            PropertyEditorViewModel field = Fields.Single(item => item.RowName == name);
            return _window.GetVisualDescendants().OfType<PropertyEditor>()
                .First(editor => ReferenceEquals(editor.DataContext, field) && editor.IsEffectivelyVisible);
        }
    }
}
