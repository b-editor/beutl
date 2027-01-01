using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.Editor.Components.LibraryTab.ViewModels;
using Beutl.Editor.Components.LibraryTab.Views;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transitions;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using AvaPoint = Avalonia.Point;
using TextBlock = Beutl.Graphics.Shapes.TextBlock;

namespace Beutl.HeadlessUITests;

// What the button of an entry of the library, a double click and Enter do, and why they cannot.
[TestFixture]
public sealed class LibraryAddingTests
{
    [AvaloniaTest, SetUICulture("en-US")]
    public async Task An_object_goes_to_the_playhead_and_is_selected()
    {
        EditViewModel editor = await OpenAsync();
        Element below = await AddAsync(editor, new RectShape(), 0, 5, 0);
        editor.GetRequiredService<IEditorClock>().Seek(MediaTime.FromSeconds(1));
        using var library = new LibraryTabViewModel(editor);
        LibraryEntryViewModel entry = Find(library, LibraryKind.Elements, typeof(EllipseShape));
        int steps = editor.HistoryManager.UndoCount;

        Assert.That(library.FindAddTarget(entry), Is.EqualTo(new LibraryAddTarget(true, "Add at the playhead")));
        Assert.That(await library.AddAsync(entry), Is.True);
        HeadlessTestHelpers.Settle();

        Element added = editor.Scene.Children.Single(element => element != below);
        Assert.Multiple(() =>
        {
            Assert.That(added.Objects.Single(), Is.TypeOf<EllipseShape>());
            Assert.That(added.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(added.ZIndex.Value, Is.GreaterThan(below.ZIndex.Value));
            Assert.That(Selection(editor).SelectedObject.Value, Is.SameAs(added), "The next effect goes on it.");
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(steps + 1));
        });

        editor.HistoryManager.Undo();
        Assert.That(editor.Scene.Children, Is.EqualTo(new[] { below }));
    }

    [AvaloniaTest, SetUICulture("en-US")]
    public async Task An_effect_goes_on_the_selected_elements_that_take_it()
    {
        EditViewModel editor = await OpenAsync();
        var shape = new RectShape();
        var text = new TextBlock();
        Element seen = await AddAsync(editor, shape, 0, 5, 0, "Box");
        Element other = await AddAsync(editor, text, 0, 5, 1, "Title");
        Element heard = await AddAsync(editor, new SourceSound(), 0, 5, 2, "Music");
        using var library = new LibraryTabViewModel(editor);
        LibraryEntryViewModel blur = Find(library, LibraryKind.Effects, typeof(Blur));
        LibraryEntryViewModel compressor = Find(library, LibraryKind.Audio, typeof(CompressorEffect));

        Assert.That(Targets(), Is.EqualTo((
            new LibraryAddTarget(false, "Select an element to apply it"), new LibraryAddTarget(false, "Select an element to apply it"))));
        Assert.That(await library.AddAsync(blur), Is.False);

        Select(editor, heard);
        Assert.That(Targets(), Is.EqualTo((
            new LibraryAddTarget(false, "\"Music\" has no picture"), new LibraryAddTarget(true, "Apply to \"Music\""))));

        Select(editor, seen);
        Assert.That(Targets(), Is.EqualTo((
            new LibraryAddTarget(true, "Apply to \"Box\""), new LibraryAddTarget(false, "\"Box\" has no sound"))));

        seen.IsLocked.Value = true;
        Assert.That(library.FindAddTarget(blur), Is.EqualTo(new LibraryAddTarget(false, "\"Box\" is locked")));
        seen.IsLocked.Value = false;
        // As a link to the effects of another element is.
        shape.FilterEffect.Expression = Expression.Create<FilterEffect?>("null");
        Assert.That(library.FindAddTarget(blur), Is.EqualTo(new LibraryAddTarget(false, "Expression is set")));
        shape.FilterEffect.Expression = null;

        Select(editor, seen, other, heard);
        editor.HistoryManager.Commit();
        int steps = editor.HistoryManager.UndoCount;
        Assert.That(library.FindAddTarget(blur), Is.EqualTo(new LibraryAddTarget(true, "Apply to the 2 selected elements")));
        Assert.That(await library.AddAsync(blur), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(((FilterEffectGroup)shape.FilterEffect.Value!).Children.Single(), Is.TypeOf<Blur>());
            Assert.That(((FilterEffectGroup)text.FilterEffect.Value!).Children.Single(), Is.TypeOf<Blur>());
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(steps + 1));
        });

        (LibraryAddTarget Blur, LibraryAddTarget Compressor) Targets() => (library.FindAddTarget(blur), library.FindAddTarget(compressor));
    }

    [AvaloniaTest, SetUICulture("en-US")]
    [TestCase(1, true)]
    [TestCase(4, false)]
    public async Task A_transition_goes_to_the_end_nearer_the_playhead(double seconds, bool start)
    {
        EditViewModel editor = await OpenAsync();
        Element element = await AddAsync(editor, new RectShape(), 0, 5, 0, "Box");
        Element other = await AddAsync(editor, new RectShape(), 0, 5, 1);
        editor.GetRequiredService<IEditorClock>().Seek(MediaTime.FromSeconds(seconds));
        using var library = new LibraryTabViewModel(editor);
        LibraryEntryViewModel fade = Find(library, LibraryKind.Transitions, typeof(FadeTransition));

        Select(editor, element, other);
        Assert.That(library.FindAddTarget(fade), Is.EqualTo(new LibraryAddTarget(false, "Select a single element to apply it")));

        Select(editor, element);
        Assert.That(library.FindAddTarget(fade),
            Is.EqualTo(new LibraryAddTarget(true, start ? "Apply to the start of \"Box\"" : "Apply to the end of \"Box\"")));
        Assert.That(await library.AddAsync(fade), Is.True);

        Assert.Multiple(() =>
        {
            Assert.That(element.EnterTransition.Value, start ? Is.TypeOf<FadeTransition>() : Is.Null);
            Assert.That(element.ExitTransition.Value, start ? Is.Null : Is.TypeOf<FadeTransition>());
        });
    }

    // A locked element after it can decide how the two blend, so a transition on this side would change nothing.
    [AvaloniaTest, SetUICulture("en-US")]
    public async Task A_transition_is_not_offered_where_a_locked_element_decides()
    {
        EditViewModel editor = await OpenAsync();
        Element element = await AddAsync(editor, new RectShape(), 0, 5, 0, "Box");
        Element next = await AddAsync(editor, new RectShape(), 5, 5, 0, "Next");
        next.EnterTransition.Value = new FadeTransition();
        next.IsLocked.Value = true;
        using var library = new LibraryTabViewModel(editor);
        LibraryEntryViewModel fade = Find(library, LibraryKind.Transitions, typeof(FadeTransition));
        Select(editor, element);

        editor.GetRequiredService<IEditorClock>().Seek(MediaTime.FromSeconds(4));
        Assert.That(library.FindAddTarget(fade), Is.EqualTo(new LibraryAddTarget(false, "\"Next\" is locked")));
        editor.GetRequiredService<IEditorClock>().Seek(MediaTime.FromSeconds(1));
        Assert.That(library.FindAddTarget(fade), Is.EqualTo(new LibraryAddTarget(true, "Apply to the start of \"Box\"")));
    }

    [AvaloniaTest, SetUICulture("en-US")]
    public async Task An_easing_goes_on_the_selected_keyframes_of_the_graph_editor()
    {
        EditViewModel editor = await OpenAsync();
        var shape = new RectShape();
        KeyFrame<float>[] keys =
        [
            .. new[] { 0d, 1, 2 }.Select(time => new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(time) }, Value = { Value = (float)time * 50 } }),
        ];
        var animation = new KeyFrameAnimation<float>();
        foreach (KeyFrame<float> key in keys)
            animation.KeyFrames.Add(key, out _);
        shape.Opacity.SetKeyFrameAnimation(animation);
        Element element = await AddAsync(editor, shape, 0, 5, 0);
        using var library = new LibraryTabViewModel(editor);
        LibraryEntryViewModel easing = Find(library, LibraryKind.Easings, typeof(CubicEaseOut));
        Assert.That(library.FindAddTarget(easing), Is.EqualTo(new LibraryAddTarget(false, "Select a keyframe to apply it")));

        GraphEditorTabViewModel graph = editor.FindToolTab<GraphEditorTabViewModel>() ?? new GraphEditorTabViewModel(editor);
        graph.Element.Value = element;
        graph.Select(animation);
        editor.OpenToolTab(graph);
        HeadlessTestHelpers.Settle();
        Assert.That(library.FindAddTarget(easing).CanAdd, Is.False, "No keyframe is selected.");

        GraphEditorViewViewModel view = graph.SelectedAnimation.Value!.SelectedView.Value!;
        view.SetSelection(keys);
        editor.HistoryManager.Commit();
        int steps = editor.HistoryManager.UndoCount;
        Assert.That(library.FindAddTarget(easing), Is.EqualTo(new LibraryAddTarget(true, "Apply to the selected keyframes")));

        // The graph shows where it goes once the pointer is on it.
        library.SelectedKind.Value = LibraryKind.Easings;
        using var host = new ControlHost(new LibraryTabView { DataContext = library }, 380, 480);
        HeadlessTestHelpers.Render(3);
        // Nothing shows the graph here, whose view marks the lines.
        GraphEditorViewModel shown = graph.SelectedAnimation.Value;
        LibraryEntryControl[] tiles = [.. Tiles(host).Take(2)];
        host.Window.MouseMove(HeadlessTestHelpers.Center(tiles[0], host.Window));
        HeadlessTestHelpers.Render();
        Assert.That(shown.IsEasingOffered.Value, Is.True);
        host.Window.MouseMove(HeadlessTestHelpers.Center(tiles[1], host.Window));
        HeadlessTestHelpers.Render();
        Assert.That(shown.IsEasingOffered.Value, Is.True);
        host.Window.MouseMove(new Avalonia.Point(2, 2));
        HeadlessTestHelpers.Render();
        Assert.That(shown.IsEasingOffered.Value, Is.False);

        Assert.That(await library.AddAsync(easing), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(keys[1].Easing.Value, Is.TypeOf<CubicEaseOut>());
            Assert.That(keys[2].Easing.Value, Is.TypeOf<CubicEaseOut>());
            Assert.That(keys[2].Easing.Value, Is.Not.SameAs(keys[1].Easing.Value), "Each has an easing of its own to change.");
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(steps + 1));
        });

        // One keyframe stands for the line to the next.
        editor.HistoryManager.Undo();
        view.SetSelection([keys[0]]);
        Assert.That(await library.AddAsync(easing), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(keys[0].Easing.Value, Is.Not.TypeOf<CubicEaseOut>());
            Assert.That(keys[1].Easing.Value, Is.TypeOf<CubicEaseOut>());
            Assert.That(keys[2].Easing.Value, Is.Not.TypeOf<CubicEaseOut>());
        });
    }

    // The button is there under the pointer; a double click and Enter do the same.
    [AvaloniaTest]
    [TestCase("button")]
    [TestCase("double click")]
    [TestCase("enter")]
    public async Task An_entry_is_added_from_its_tile(string way)
    {
        EditViewModel editor = await OpenAsync();
        using var library = new LibraryTabViewModel(editor);
        using var host = new ControlHost(new LibraryTabView { DataContext = library }, 380, 480);
        HeadlessTestHelpers.Render(3);
        LibraryEntryControl tile = Tiles(host).First(tile => TypeOf(tile) == typeof(RectShape));
        Button add = Part(tile, "PART_AddButton");
        Assert.That(add.IsVisible, Is.False);

        switch (way)
        {
            case "button":
                host.Window.MouseMove(HeadlessTestHelpers.Center(tile, host.Window));
                HeadlessTestHelpers.Render();
                Assert.That(add.IsVisible, Is.True);
                HeadlessTestHelpers.Click(add);
                break;
            case "double click":
                DoubleClick(host.Window, tile);
                break;
            case "enter":
                tile.Focus(NavigationMethod.Tab);
                HeadlessTestHelpers.Render();
                Assert.That(add.IsVisible, Is.True);
                host.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                break;
        }

        await HeadlessTestHelpers.WaitUntilAsync(() => editor.Scene.Children.Count == 1);
        Assert.That(editor.Scene.Children.Single().Objects.Single(), Is.TypeOf<RectShape>());
    }

    [AvaloniaTest, SetUICulture("en-US")]
    public async Task A_double_click_that_cannot_add_says_why()
    {
        EditViewModel editor = await OpenAsync();
        using var library = new LibraryTabViewModel(editor);
        library.SelectedKind.Value = LibraryKind.Audio;
        using var host = new ControlHost(new LibraryTabView { DataContext = library }, 380, 480);
        HeadlessTestHelpers.Render(3);
        LibraryEntryControl tile = Tiles(host).First();
        Button add = Part(tile, "PART_AddButton");

        host.Window.MouseMove(HeadlessTestHelpers.Center(tile, host.Window));
        HeadlessTestHelpers.Render();
        Assert.Multiple(() =>
        {
            Assert.That(add.IsVisible, Is.True);
            Assert.That(add.IsEnabled, Is.False);
            Assert.That(ToolTip.GetTip(add), Is.EqualTo("Select an element to apply it"));
        });

        DoubleClick(host.Window, tile);
        await HeadlessTestHelpers.WaitUntilAsync(() => ToolTip.GetIsOpen(add));
    }

    private static async Task<EditViewModel> OpenAsync()
        => (await TestShell.OpenNewSceneAsync($"library-adding-{Guid.NewGuid():N}", duration: MediaTime.FromSeconds(10))).Editor;

    private static async Task<Element> AddAsync(EditViewModel editor, EngineObject obj, double start, double length, int layer, string? name = null)
    {
        Element element = (await TestShell.AddElementAsync(
            editor, () => obj, MediaTime.FromSeconds(start), MediaTime.FromSeconds(length), layer)).Items.Single().PrimaryElement;
        if (name != null)
            element.Name.Value = name;
        editor.HistoryManager.Commit();
        return element;
    }

    private static IEditorSelection Selection(EditViewModel editor) => editor.GetRequiredService<IEditorSelection>();

    private static void Select(EditViewModel editor, params Element[] elements)
    {
        // Selecting one of several that are selected would keep the others.
        Selection(editor).Select(null);
        Selection(editor).Select(elements[0]);
        foreach (Element element in elements.Skip(1))
            Selection(editor).SelectedElements.Add(element);
        HeadlessTestHelpers.Settle();
    }

    private static LibraryEntryViewModel Find(LibraryTabViewModel library, LibraryKind kind, Type type)
        => library.Kinds[(int)kind].Entries.First(entry => entry.Type == type);

    private static IEnumerable<LibraryEntryControl> Tiles(ControlHost host)
        => host.Window.GetVisualDescendants().OfType<LibraryEntryControl>().Where(tile => tile.IsEffectivelyVisible);

    private static Type TypeOf(LibraryEntryControl tile) => ((LibraryEntryViewModel)tile.DataContext!).Type;

    private static Button Part(LibraryEntryControl tile, string name)
        => tile.GetVisualDescendants().OfType<Button>().Single(button => button.Name == name);

    private static void DoubleClick(Window window, LibraryEntryControl tile)
    {
        // Away from the buttons in the corners.
        HeadlessTestHelpers.DoubleClick(window, tile.TranslatePoint(new AvaPoint(20, 30), window)!.Value);
    }
}
