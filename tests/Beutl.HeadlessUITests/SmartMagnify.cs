using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Beutl.Editor.Components.AutoSplitTab.ViewModels;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

internal static class SmartMagnify
{
    public static void Raise(Control target, Point position = default, bool expectedHandled = true)
    {
        var root = TopLevel.GetTopLevel(target)!;
        using var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
        var args = new PointerEventArgs(MacOSEvents.SmartMagnifyEvent, target, pointer, root,
            target.TranslatePoint(position, root)!.Value, 1, PointerPointProperties.None, KeyModifiers.None);
        int handled = 0;
        void Observe(object? sender, PointerEventArgs e)
        {
            if (e.Handled) handled++;
        }

        target.AddHandler(MacOSEvents.SmartMagnifyEvent, Observe, handledEventsToo: true);
        try
        {
            target.RaiseEvent(args);
        }
        finally
        {
            target.RemoveHandler(MacOSEvents.SmartMagnifyEvent, Observe);
        }
        Assert.That(args.Handled, Is.EqualTo(expectedHandled), target.Name);
        Assert.That(handled, Is.EqualTo(expectedHandled ? 1 : 0));
        HeadlessTestHelpers.Render();
    }

    public static void CheckAnalysisReset(Control view, IAutoSplitAnalysis model)
    {
        var pane = view.FindControl<Grid>("PreviewPane")!;
        var full = model.PreviewRange;
        model.ZoomPreview(2, 0.25);
        Assert.That(model.PreviewRange.Duration, Is.LessThan(full.Duration));
        int changes = 0;
        model.PreviewChanged += (_, _) => changes++;
        for (int i = 1; i <= 2; i++)
        {
            Raise(pane);
            Assert.That(model.PreviewRange, Is.EqualTo(full));
            Assert.That(changes, Is.EqualTo(i));
        }
    }
}
