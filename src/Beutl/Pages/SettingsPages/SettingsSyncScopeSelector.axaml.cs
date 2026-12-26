using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Beutl.ViewModels.SettingsPages;

namespace Beutl.Pages.SettingsPages;

// "Apply changes to [All environments]" at the right end of a settings page's title row (#5089): where an edit made on
// the page goes. Every page with rows of synced settings has one, and they all show the dialog's one choice.
internal sealed partial class SettingsSyncScopeSelector : UserControl
{
    // Whether the selector sits at the bottom of its row and not in its middle. The dialog sets it where its window draws
    // the caption buttons over the top right corner of its content, into the right end of the title row: at the row's
    // bottom the selector is clear of them and still ends where the rows end. The selectors inherit it.
    public static readonly AttachedProperty<bool> SitsBelowCaptionButtonsProperty = AvaloniaProperty.RegisterAttached<
        SettingsSyncScopeSelector,
        Visual,
        bool
    >("SitsBelowCaptionButtons", inherits: true);

    static SettingsSyncScopeSelector()
    {
        // The dialog's view model, not the page's, which is what a page's content inherits.
        SettingsSyncRow.SourceProperty.Changed.AddClassHandler<SettingsSyncScopeSelector>(
            (selector, _) => selector.DataContext = SettingsSyncRow.GetSource(selector)
        );
        SitsBelowCaptionButtonsProperty.Changed.AddClassHandler<SettingsSyncScopeSelector>(
            (selector, _) =>
                selector.VerticalAlignment = GetSitsBelowCaptionButtons(selector)
                    ? VerticalAlignment.Bottom
                    : VerticalAlignment.Center
        );
    }

    public SettingsSyncScopeSelector()
    {
        DataContext = null;
        InitializeComponent();
    }

    public static bool GetSitsBelowCaptionButtons(Visual element) => element.GetValue(SitsBelowCaptionButtonsProperty);

    public static void SetSitsBelowCaptionButtons(Visual element, bool value) =>
        element.SetValue(SitsBelowCaptionButtonsProperty, value);
}

// Lays "Apply changes to [choice]" out on one line: the words before, the choice, the words after. In a narrow place the
// choice trims first; when not even a short choice fits beside the words, the words go and the choice stays.
internal sealed class SettingsSyncScopeSentencePanel : Panel
{
    private const double Spacing = 8;

    // The least the choice shows beside the words: a few characters and the arrow.
    private const double MinimumChoiceWidth = 96;

    private bool _showsWords = true;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children is not [{ } before, { } choice, { } after])
            return base.MeasureOverride(availableSize);

        var unlimited = new Size(double.PositiveInfinity, availableSize.Height);
        before.Measure(unlimited);
        after.Measure(unlimited);
        double words = WidthOf(before) + WidthOf(after);
        _showsWords =
            double.IsPositiveInfinity(availableSize.Width) || availableSize.Width >= words + MinimumChoiceWidth;
        double forChoice = _showsWords ? availableSize.Width - words : availableSize.Width;
        choice.Measure(new Size(Math.Max(0, forChoice), availableSize.Height));

        double height = choice.DesiredSize.Height;
        if (_showsWords)
            height = Math.Max(height, Math.Max(before.DesiredSize.Height, after.DesiredSize.Height));

        return new Size((_showsWords ? words : 0) + choice.DesiredSize.Width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children is not [{ } before, { } choice, { } after])
            return base.ArrangeOverride(finalSize);

        double x = 0;
        Place(before);
        choice.Arrange(
            new Rect(x, 0, Math.Max(0, Math.Min(choice.DesiredSize.Width, finalSize.Width - x)), finalSize.Height)
        );
        x += choice.DesiredSize.Width;
        if (_showsWords && after.IsVisible)
            x += Spacing;
        Place(after, trailing: true);
        return finalSize;

        void Place(Control label, bool trailing = false)
        {
            // Words that gave way are clipped to nothing where they stand.
            if (!_showsWords || !label.IsVisible)
            {
                label.Arrange(default);
                return;
            }

            label.Arrange(new Rect(x, 0, label.DesiredSize.Width, finalSize.Height));
            if (!trailing)
                x += label.DesiredSize.Width + Spacing;
        }
    }

    private static double WidthOf(Control label) => label.IsVisible ? label.DesiredSize.Width + Spacing : 0;
}
