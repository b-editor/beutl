using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Editor;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using RectShape = Beutl.Graphics.Shapes.RectShape;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class TimelineTrimToPlayheadTests
{
    [AvaloniaTest]
    [TestCase(false, 2, 2)]
    [TestCase(true, 1, 1)]
    public async Task Q_and_W_trim_one_after_another_and_each_is_one_step(bool ripple, double start, double playhead)
    {
        using TimelineTestHost host = await OpenAsync(ripple);
        Element element = host.Scene.Children[0];
        Element after = host.Scene.Children[1];
        HeadlessTestHelpers.Click(BorderOf(host, element), move: true);
        host.Model.Seek(Seconds(2));

        Press(host, Key.Q, PhysicalKey.Q, "q");

        Assert.Multiple(() =>
        {
            Assert.That(element.Range, Is.EqualTo(new TimeRange(Seconds(start), Seconds(3))));
            Assert.That(after.Start.Value, Is.EqualTo(Seconds(start + 3)));
            Assert.That(host.Model.CurrentTime.Value, Is.EqualTo(Seconds(playhead)));
            Assert.That(host.Model.SelectedElements.Single().Model, Is.SameAs(element));
        });

        host.Model.Seek(Seconds(start + 2));
        Press(host, Key.W, PhysicalKey.W, "w");

        Assert.Multiple(() =>
        {
            Assert.That(element.Range, Is.EqualTo(new TimeRange(Seconds(start), Seconds(2))));
            Assert.That(after.Start.Value, Is.EqualTo(Seconds(ripple ? start + 2 : 5)));
            Assert.That(host.Model.CurrentTime.Value, Is.EqualTo(Seconds(start + 2)));
            Assert.That(host.Model.SelectedElements.Single().Model, Is.SameAs(element));
        });

        HistoryManager history = host.Model.EditorContext.GetRequiredService<HistoryManager>();
        Assert.That(history.Undo(), Is.True);
        Assert.That(element.Range, Is.EqualTo(new TimeRange(Seconds(start), Seconds(3))));
        Assert.That(history.Undo(), Is.True);
        Assert.That(element.Range, Is.EqualTo(new TimeRange(Seconds(1), Seconds(4))));
        Assert.That(after.Start.Value, Is.EqualTo(Seconds(5)));
    }

    [AvaloniaTest]
    public async Task The_menu_trims_and_nothing_is_offered_away_from_the_playhead()
    {
        using TimelineTestHost host = await OpenAsync(ripple: false);
        Element element = host.Scene.Children[0];
        Border border = BorderOf(host, element);
        var menu = (FAMenuFlyout)border.ContextFlyout!;
        var command = new ContextCommandExecution("timeline.trimEndToPlayhead");

        host.Model.Seek(Seconds(1));
        HeadlessTestHelpers.Click(border, button: MouseButton.Right, move: true, ticks: 5);
        Assert.That(FindSubmenu(menu), Is.Null);
        Assert.That(TimelineTabExtension.Instance.CanRun(host.Model, command), Is.False);
        menu.Hide();
        HeadlessTestHelpers.Settle();

        host.Model.Seek(Seconds(3));
        HeadlessTestHelpers.Click(border, button: MouseButton.Right, move: true, ticks: 5);
        Assert.That(TimelineTabExtension.Instance.CanRun(host.Model, command), Is.True);
        FAMenuFlyoutItem[] items = [.. FindSubmenu(menu)!.Items.OfType<FAMenuFlyoutItem>()];
        Assert.That(items.Select(item => (item.Text, item.InputGesture?.Key)),
            Is.EqualTo(new (string?, Key?)[] { (Strings.TrimToPlayhead_Start, Key.Q), (Strings.TrimToPlayhead_End, Key.W) }));

        items[1].RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        menu.Hide();
        Assert.That(element.Range, Is.EqualTo(new TimeRange(Seconds(1), Seconds(2))));
    }

    [AvaloniaTest]
    public async Task Q_and_W_type_into_a_name()
    {
        using TimelineTestHost host = await OpenAsync(ripple: false);
        Element element = host.Scene.Children[0];
        HeadlessTestHelpers.Click(BorderOf(host, element), move: true);
        host.Model.Seek(Seconds(3));
        host.Model.GetViewModelFor(element)!.RenameRequested();
        HeadlessTestHelpers.Render(3);
        TextBox name = ViewOf(host, element).FindControl<TextBox>("textBox")!;
        Assert.That(name.IsFocused, Is.True);

        Press(host, Key.Q, PhysicalKey.Q, "q");
        host.Window.KeyTextInput("q");
        Press(host, Key.W, PhysicalKey.W, "w");
        host.Window.KeyTextInput("w");

        Assert.That(name.Text, Does.Contain("qw"));
        Assert.That(element.Range, Is.EqualTo(new TimeRange(Seconds(1), Seconds(4))));
    }

    private static async Task<TimelineTestHost> OpenAsync(bool ripple)
    {
        await TestReset.ResetShellAsync();
        TimelineTestHost host = await TimelineTestHost.CreateAsync("trim-to-playhead", Seconds(10),
        [
            new ElementDescription(Seconds(1), Seconds(4), 0, new ElementSource.EngineObject(() => new RectShape())),
            new ElementDescription(Seconds(5), Seconds(2), 0, new ElementSource.EngineObject(() => new RectShape())),
        ]);
        host.Model.IsRippleEnabled.Value = ripple;
        host.Window.Closed += (_, _) => host.Model.IsRippleEnabled.Value = false;
        // As the tab does in the editor.
        TestShell.MainViewModel.ContextCommandManager!.Attach(host.View, TimelineTabExtension.Instance);
        HeadlessTestHelpers.Render(3);
        return host;
    }

    private static void Press(TimelineTestHost host, Key key, PhysicalKey physical, string symbol)
    {
        host.Window.KeyPress(key, RawInputModifiers.None, physical, symbol);
        host.Window.KeyRelease(key, RawInputModifiers.None, physical, symbol);
        HeadlessTestHelpers.Settle();
    }

    private static FAMenuFlyoutSubItem? FindSubmenu(FAMenuFlyout menu)
        => menu.Items.OfType<FAMenuFlyoutSubItem>().SingleOrDefault(item => item.Text == Strings.TrimToPlayhead);

    private static ElementView ViewOf(TimelineTestHost host, Element element)
        => host.View.GetVisualDescendants().OfType<ElementView>().Single(view => (view.DataContext as ElementViewModel)?.Model == element);

    private static Border BorderOf(TimelineTestHost host, Element element) => ViewOf(host, element).FindControl<Border>("border")!;

    private static MediaTime Seconds(double value) => MediaTime.FromSeconds(value);
}
