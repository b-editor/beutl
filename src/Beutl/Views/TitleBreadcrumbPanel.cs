using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;

namespace Beutl.Views;

// Lays out the title-bar breadcrumb from its three children: the project name, the separator and the scene. When
// the row is too narrow, the project name trims first and then leaves with its separator; then the scene trims, and
// below a minimum the whole breadcrumb steps aside, so it never runs under the title-bar buttons beside it.
public sealed class TitleBreadcrumbPanel : Panel
{
    internal const double Spacing = 8;

    // Narrower than this, a trimmed project name says too little, so it leaves with its separator.
    internal const double MinimumProjectWidth = 48;

    // Narrower than this, the scene shows little more than an ellipsis, so the breadcrumb hides.
    internal const double MinimumSceneWidth = 64;

    private bool _showsProject;
    private bool _showsScene;
    private double _projectWidth;
    private double _sceneWidth;

    // The overrides that keep each leaving child out of focus and hit testing, removed when it shows again.
    private readonly Dictionary<Control, IDisposable[]> _leaving = [];

    public TitleBreadcrumbPanel()
    {
        // Leaving children are arranged past the right edge, where this clips them away.
        ClipToBounds = true;
    }

    private Control Project => Children[0];

    private Control Separator => Children[1];

    private Control Scene => Children[2];

    protected override Size MeasureOverride(Size availableSize)
    {
        var unbounded = new Size(double.PositiveInfinity, availableSize.Height);
        foreach (Control child in Children)
            child.Measure(unbounded);

        double project = Project.DesiredSize.Width;
        double separator = Separator.IsVisible ? Separator.DesiredSize.Width : 0;
        double scene = Scene.DesiredSize.Width;
        double available = availableSize.Width;

        _showsProject = project > 0;
        double gap = (separator > 0 ? Spacing + separator : 0) + Spacing;
        if (_showsProject && project + gap + scene > available)
        {
            project = available - gap - scene;
            _showsProject = project >= MinimumProjectWidth;
        }

        if (!_showsProject)
        {
            project = 0;
            gap = 0;
        }

        double sceneRoom = available - project - gap;
        _showsScene = sceneRoom >= Math.Min(scene, MinimumSceneWidth);
        if (!_showsScene)
            return new Size(0, 0);

        scene = Math.Min(scene, sceneRoom);
        Project.Measure(new Size(project, availableSize.Height));
        Scene.Measure(new Size(scene, availableSize.Height));
        // Trimmed text reports the width of the glyphs it kept, so the slots keep the widths given out above.
        _projectWidth = project;
        _sceneWidth = scene;

        double height = Math.Max(
            Scene.DesiredSize.Height,
            _showsProject ? Math.Max(Project.DesiredSize.Height, Separator.DesiredSize.Height) : 0
        );
        return new Size(project + gap + scene, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        // Leaving children keep their size and sit wholly past the right edge, so nothing of them (not even an
        // icon drawn centered on an empty rectangle) shows inside the clip.
        Rect Away(Control child) => new(finalSize.Width, 0, child.DesiredSize.Width, finalSize.Height);

        double x = 0;
        if (_showsProject && _showsScene)
        {
            Project.Arrange(new Rect(x, 0, _projectWidth, finalSize.Height));
            x += _projectWidth + Spacing;
            if (Separator.IsVisible && Separator.DesiredSize.Width > 0)
            {
                Separator.Arrange(new Rect(x, 0, Separator.DesiredSize.Width, finalSize.Height));
                x += Separator.DesiredSize.Width + Spacing;
            }
            else
            {
                Separator.Arrange(Away(Separator));
            }
        }
        else
        {
            Project.Arrange(Away(Project));
            Separator.Arrange(Away(Separator));
        }

        Scene.Arrange(_showsScene ? new Rect(x, 0, _sceneWidth, finalSize.Height) : Away(Scene));

        bool showsProject = _showsProject && _showsScene;
        SetLeaving(Project, !showsProject);
        SetLeaving(Separator, !showsProject);
        SetLeaving(Scene, !_showsScene);
        return finalSize;
    }

    // A child past the clip is out of sight but still a tab stop, so Tab could land on a button nobody sees. Hiding
    // it with IsVisible would measure it to nothing (and the separator's IsVisible is bound), and disabling it would
    // restyle it on the way back, so this overrides only Focusable and IsHitTestVisible, above any local value, and
    // removes the overrides when the child returns.
    private void SetLeaving(Control child, bool leaving)
    {
        if (leaving == _leaving.ContainsKey(child))
            return;

        if (leaving)
        {
            _leaving[child] =
            [
                child.SetValue(FocusableProperty, false, BindingPriority.Animation)!,
                child.SetValue(IsHitTestVisibleProperty, false, BindingPriority.Animation)!,
            ];
        }
        else if (_leaving.Remove(child, out IDisposable[]? overrides))
        {
            foreach (IDisposable item in overrides)
                item.Dispose();
        }
    }
}
