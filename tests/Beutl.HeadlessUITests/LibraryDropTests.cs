using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Editor.Components.LibraryTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Services;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transitions;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using AvaPoint = Avalonia.Point;

namespace Beutl.HeadlessUITests;

// What is dragged from the library onto the timeline: an effect and a transition go on an element, which is marked while they
// are over it, and an object goes on a layer.
[TestFixture]
public sealed class LibraryDropTests
{
    [AvaloniaTest]
    public async Task An_effect_marks_the_element_it_goes_on_and_is_added_there()
    {
        using Scope scope = await Scope.OpenAsync();
        using DataTransfer blur = scope.Drag(LibraryKind.Effects, typeof(Blur));
        ElementViewModel shape = scope.ViewModelOf<RectShape>();
        ElementViewModel sound = scope.ViewModelOf<SourceSound>();

        DragEventArgs over = scope.Raise(DragDrop.DragOverEvent, shape, blur);
        Border border = scope.BorderOf(shape);
        Assert.Multiple(() =>
        {
            Assert.That(over.DragEffects, Is.EqualTo(DragDropEffects.Copy));
            Assert.That(shape.IsDropTarget.Value, Is.True);
            Assert.That(border.BorderBrush, Is.Not.Null.And.SameAs(border.FindResource(border.ActualThemeVariant, "AccentBrush")));
        });

        over = scope.Raise(DragDrop.DragOverEvent, sound, blur);
        Assert.Multiple(() =>
        {
            Assert.That(over.DragEffects, Is.EqualTo(DragDropEffects.None), "A sound has no picture for it.");
            Assert.That(sound.IsDropTarget.Value, Is.False);
            Assert.That(shape.IsDropTarget.Value, Is.False, "The pointer has left it.");
        });

        scope.Raise(DragDrop.DragOverEvent, shape, blur);
        scope.Raise(DragDrop.DragLeaveEvent, shape, blur);
        Assert.That(shape.IsDropTarget.Value, Is.False);

        int steps = scope.Editor.HistoryManager.UndoCount;
        scope.Raise(DragDrop.DragOverEvent, shape, blur);
        scope.Raise(DragDrop.DropEvent, shape, blur);
        Assert.Multiple(() =>
        {
            Assert.That(EffectsOf(shape).Single(), Is.TypeOf<Blur>());
            Assert.That(shape.IsDropTarget.Value, Is.False);
            Assert.That(scope.Selected, Is.SameAs(shape.Model), "Its properties show what was added.");
            Assert.That(scope.Editor.HistoryManager.UndoCount, Is.EqualTo(steps + 1));
        });
    }

    [AvaloniaTest]
    public async Task An_audio_effect_goes_on_a_sound_only()
    {
        using Scope scope = await Scope.OpenAsync();
        using DataTransfer compressor = scope.Drag(LibraryKind.Audio, typeof(CompressorEffect));
        ElementViewModel shape = scope.ViewModelOf<RectShape>();
        ElementViewModel sound = scope.ViewModelOf<SourceSound>();
        IExpressionProperty<AudioEffect?> effect = sound.Model.Objects.OfType<SourceSound>().Single().Effect;

        Assert.That(scope.Raise(DragDrop.DragOverEvent, shape, compressor).DragEffects, Is.EqualTo(DragDropEffects.None));
        effect.Expression = Expression.Create<AudioEffect?>("null");
        Assert.That(scope.Raise(DragDrop.DragOverEvent, sound, compressor).DragEffects, Is.EqualTo(DragDropEffects.None),
            "An expression gives the effects of the sound.");
        effect.Expression = null;
        Assert.That(scope.Raise(DragDrop.DragOverEvent, sound, compressor).DragEffects, Is.EqualTo(DragDropEffects.Copy));
        scope.Raise(DragDrop.DropEvent, sound, compressor);

        var effects = (AudioEffectGroup)effect.Value!;
        Assert.That(effects.Children.Single(), Is.TypeOf<CompressorEffect>());
    }

    [AvaloniaTest]
    public async Task A_locked_element_takes_nothing()
    {
        using Scope scope = await Scope.OpenAsync();
        using DataTransfer blur = scope.Drag(LibraryKind.Effects, typeof(Blur));
        using DataTransfer fade = scope.Drag(LibraryKind.Transitions, typeof(FadeTransition));
        ElementViewModel shape = scope.ViewModelOf<RectShape>();
        shape.Model.IsLocked.Value = true;
        HeadlessTestHelpers.Settle();

        foreach (DataTransfer data in new[] { blur, fade })
        {
            Assert.That(scope.Raise(DragDrop.DragOverEvent, shape, data).DragEffects, Is.EqualTo(DragDropEffects.None));
            scope.Raise(DragDrop.DropEvent, shape, data);
        }

        Assert.Multiple(() =>
        {
            Assert.That(shape.IsDropTarget.Value, Is.False);
            Assert.That(EffectsOf(shape), Is.Empty);
            Assert.That(shape.Model.EnterTransition.Value, Is.Null);
            Assert.That(scope.Selected, Is.Null);
        });
    }

    // An extension can offer an object and an effect as one item. The tab that it is dragged from says which one is meant.
    [AvaloniaTest]
    public async Task An_item_that_is_an_object_and_an_effect_is_what_its_tab_shows()
    {
        using var items = new LibraryService();
        items.AddMultiple("Both", item => item
            .Bind<EllipseShape>(KnownLibraryItemFormats.EngineObject)
            .Bind<Blur>(KnownLibraryItemFormats.FilterEffect));
        using Scope scope = await Scope.OpenAsync(items);
        ElementViewModel shape = scope.ViewModelOf<RectShape>();
        using DataTransfer effect = scope.Drag(LibraryKind.Effects, typeof(Blur));
        using DataTransfer element = scope.Drag(LibraryKind.Elements, typeof(EllipseShape));
        int count = scope.Editor.Scene.Children.Count;

        scope.Raise(DragDrop.DropEvent, shape, effect);
        Assert.Multiple(() =>
        {
            Assert.That(EffectsOf(shape).Single(), Is.TypeOf<Blur>());
            Assert.That(scope.Editor.Scene.Children, Has.Count.EqualTo(count));
        });

        scope.Raise(DragDrop.DropEvent, shape, element);
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.Editor.Scene.Children.Count == count + 1);
        Element added = scope.Editor.Scene.Children.Single(child => child.Objects.OfType<EllipseShape>().Any());
        await HeadlessTestHelpers.WaitUntilAsync(() => ReferenceEquals(scope.Selected, added), message: "The new element was not selected.");
    }

    private static IEnumerable<FilterEffect> EffectsOf(ElementViewModel element)
        => ((FilterEffectGroup)element.Model.Objects.OfType<RectShape>().Single().FilterEffect.Value!).Children;

    // A scene with a shape on layer 0 and a sound on layer 1, and its timeline.
    private sealed class Scope : IDisposable
    {
        private readonly TimelineTabView _view;
        private readonly Window _window;
        private readonly LibraryTabViewModel _library;

        private Scope(EditViewModel editor, TimelineTabViewModel timeline, LibraryService library)
        {
            Editor = editor;
            Timeline = timeline;
            _library = new LibraryTabViewModel(TestShell.FontManager, library, TestShell.Configuration.EditorConfig, editor);
            _view = new TimelineTabView { DataContext = timeline };
            _window = new Window { Content = _view, Width = 1200, Height = 420 };
            _window.Show();
            HeadlessTestHelpers.Render(5);
        }

        public EditViewModel Editor { get; }

        public TimelineTabViewModel Timeline { get; }

        public object? Selected => Editor.GetRequiredService<IEditorSelection>().SelectedObject.Value;

        public static async Task<Scope> OpenAsync(LibraryService? library = null)
        {
            (EditViewModel editor, TimelineTabViewModel timeline) = await TimelineTestHost.OpenTimelineAsync(
                $"library-drop-{Guid.NewGuid():N}",
                [
                    new(MediaTime.Zero, MediaTime.FromSeconds(4), 0, new ElementSource.EngineObject(() => new RectShape())),
                    new(MediaTime.Zero, MediaTime.FromSeconds(4), 1, new ElementSource.EngineObject(() => new SourceSound())),
                ]);
            editor.HistoryManager.Commit();
            return new Scope(editor, timeline, library ?? TestShell.Library);
        }

        public ElementViewModel ViewModelOf<T>()
            => Timeline.GetViewModelFor(Editor.Scene.Children.Single(element => element.Objects.OfType<T>().Any()))!;

        public DataTransfer Drag(LibraryKind kind, Type type)
            => _library.Kinds[(int)kind].Entries.First(entry => entry.Type == type).CreateDragData()!;

        public Border BorderOf(ElementViewModel element)
            => _view.GetVisualDescendants().OfType<ElementView>().Single(view => ReferenceEquals(view.DataContext, element)).FindControl<Border>("border")!;

        public DragEventArgs Raise(RoutedEvent<DragEventArgs> routedEvent, ElementViewModel element, DataTransfer data)
        {
            Border border = BorderOf(element);
            var args = new DragEventArgs(routedEvent, data, border, new AvaPoint(30, border.Bounds.Height / 2), KeyModifiers.None);
            border.RaiseEvent(args);
            HeadlessTestHelpers.Settle(3);
            return args;
        }

        public void Dispose()
        {
            _library.Dispose();
            TimelineTestHost.Close(_view, _window);
        }
    }
}
