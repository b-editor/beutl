using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Beutl.Controls;

namespace Beutl.Editor.Components.AgentTab.Views;

/// <summary>
/// Shows content that gives way to other content now and then, as a status does: the new one rolls in from below as the one
/// before rolls out above. Content about another <see cref="Subject"/> is there at once.
/// </summary>
internal sealed class RollingContent : Panel
{
    public static readonly StyledProperty<object?> ContentProperty =
        ContentControl.ContentProperty.AddOwner<RollingContent>();

    public static readonly StyledProperty<IDataTemplate?> ContentTemplateProperty =
        ContentControl.ContentTemplateProperty.AddOwner<RollingContent>();

    public static readonly StyledProperty<object?> SubjectProperty = AvaloniaProperty.Register<RollingContent, object?>(
        nameof(Subject)
    );

    public static readonly StyledProperty<bool> EasesWidthProperty = AvaloniaProperty.Register<RollingContent, bool>(
        nameof(EasesWidth)
    );

    private const double Distance = 7;

    private Control? _current;
    private object? _currentSubject;
    private double _widthBefore;
    private double _widthProgress = 1;

    public object? Content
    {
        get => GetValue(ContentProperty);
        set => SetValue(ContentProperty, value);
    }

    public IDataTemplate? ContentTemplate
    {
        get => GetValue(ContentTemplateProperty);
        set => SetValue(ContentTemplateProperty, value);
    }

    public object? Subject
    {
        get => GetValue(SubjectProperty);
        set => SetValue(SubjectProperty, value);
    }

    /// <summary>Whether the width goes along from one content to the next, for what stands beside it.</summary>
    public bool EasesWidth
    {
        get => GetValue(EasesWidthProperty);
        set => SetValue(EasesWidthProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ContentProperty || change.Property == ContentTemplateProperty)
            Roll();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        Size natural = base.MeasureOverride(availableSize);
        return _widthProgress < 1 && _current is not null
            ? natural.WithWidth(double.Lerp(_widthBefore, _current.DesiredSize.Width, _widthProgress))
            : natural;
    }

    // Neither content is cut while the width is on its way.
    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (Control child in Children)
            child.Arrange(new Rect(finalSize.WithWidth(Math.Max(finalSize.Width, child.DesiredSize.Width))));
        return finalSize;
    }

    private void Roll()
    {
        Control? previous = _current;
        _current = Content is { } content ? ContentTemplate?.Build(content) : null;
        if (_current is not null)
        {
            _current.DataContext = Content;
            Children.Add(_current);
        }

        bool isSameSubject = Equals(_currentSubject, Subject);
        _currentSubject = Subject;
        if (previous is null)
            return;

        if (_current is null || !isSameSubject || !IsEffectivelyVisible || TopLevel.GetTopLevel(this) is null)
        {
            Children.Remove(previous);
            UiMotion.Cancel(this);
            _widthProgress = 1;
            return;
        }

        UiMotion.Leave(previous, new Vector(0, -Distance), UiMotion.Fast, () => Children.Remove(previous));
        UiMotion.Reveal(_current, new Vector(0, Distance), UiMotion.Normal);
        if (!EasesWidth || UiMotion.IsReduced(this))
            return;
        _widthBefore = DesiredSize.Width;
        _widthProgress = 0;
        UiMotion.Run(this, UiMotion.Normal, progress =>
        {
            _widthProgress = progress;
            InvalidateMeasure();
        });
    }
}
