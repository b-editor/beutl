using Avalonia.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.AutoSplitTab.ViewModels;
using Beutl.Editor.Components.AutoSplitTab.Views;

namespace Beutl.HeadlessUITests;

internal static class AutoSplitTestExtensions
{
    // Of the first element.
    public static SilenceSplitViewModel Silence(this AutoSplitTabViewModel tab) => (SilenceSplitViewModel)tab.Current.Value!.Items[0].Analysis;

    public static CutDetectionViewModel Cuts(this AutoSplitTabViewModel tab) => (CutDetectionViewModel)tab.Current.Value!.Items[0].Analysis;

    // Of the preview that one element alone has.
    public static T FindInPreview<T>(this AutoSplitTabView view, string name)
        where T : Control
        => view.FindControl<AutoSplitPreview>("Alone")!.FindControl<T>(name)!;

    // Changes the number as typing it does.
    public static void Type<T>(this NumberSliderEditor<T> field, T value)
        where T : System.Numerics.INumber<T>
        => field.ApplyValue(value);
}
