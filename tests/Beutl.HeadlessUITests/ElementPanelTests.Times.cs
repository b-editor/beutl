using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Language;
using Beutl.Testing.Headless;
using AvaPoint = Avalonia.Point;

namespace Beutl.HeadlessUITests;

// A length of time is a number of seconds.
public sealed partial class ElementPanelTests
{
    [AvaloniaTest]
    public async Task A_drag_changes_a_fade_by_hundredths_and_Escape_takes_it_back()
    {
        using var pointerLock = PointerLockScope.Off(TestShell.Configuration.EditorConfig);
        var fade = new FadeEffect { FadeIn = { Value = MediaTime.FromSeconds(1) } };
        using Panel_ panel = await Panel_.OpenAsync(
            () => new SourceSound { Effect = { Value = new AudioEffectGroup { Children = { fade } } } });
        Beutl.Controls.ControlConfiguration.SetConfiguration(panel.Window, TestShell.Configuration);
        panel.Window.Height = 1400;
        ((AudioEffectEditorViewModel)panel.EffectRows.Single().DataContext!).IsExpanded.Value = true;
        HeadlessTestHelpers.Render(3);
        NumberEditor<double> field = panel.View.GetVisualDescendants().OfType<NumberEditor<double>>()
            .Single(editor => editor.FieldName == AudioStrings.FadeEffect_FadeIn);
        field.BringIntoView();
        await panel.RestAsync();
        Assert.That(field.UnitSymbol?.Trim(), Is.EqualTo("s"));

        AvaPoint press = HeadlessTestHelpers.Center(field, panel.Window);
        int undos = panel.History.UndoCount;
        Drag(24);
        Assert.That(fade.FadeIn.Value.ToSeconds(), Is.EqualTo(1.2).Within(0.05));
        Assert.That(panel.History.IsEditing, Is.True);
        panel.Window.KeyPress(Key.Escape, RawInputModifiers.LeftMouseButton, PhysicalKey.Escape, null);
        panel.Window.MouseUp(press + new AvaPoint(24, 0), MouseButton.Left);
        HeadlessTestHelpers.Render();
        Assert.That((fade.FadeIn.Value, panel.History.IsEditing, panel.History.UndoCount), Is.EqualTo((MediaTime.FromSeconds(1), false, undos)));

        Drag(-300);
        panel.Window.MouseUp(press + new AvaPoint(-300, 0), MouseButton.Left);
        HeadlessTestHelpers.Render();
        Assert.That(fade.FadeIn.Value, Is.EqualTo(MediaTime.Zero), "It stops at 0.");

        void Drag(double distance)
        {
            panel.Window.MouseDown(press, MouseButton.Left);
            panel.Window.MouseMove(press + new AvaPoint(Math.Sign(distance) * 4, 0), RawInputModifiers.LeftMouseButton);
            panel.Window.MouseMove(press + new AvaPoint(distance, 0), RawInputModifiers.LeftMouseButton);
        }
    }
}
