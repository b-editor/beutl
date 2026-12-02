using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Beutl.Controls;

namespace Beutl.Editor.Components.AgentTab.Views;

/// <summary>
/// Shows content that gives way to other content now and then, as a status does: the new one rolls in from below as the one
/// before rolls out above.
/// </summary>
internal sealed class RollingContent : Panel
{
    public static readonly StyledProperty<object?> ContentProperty = ContentControl.ContentProperty.AddOwner<RollingContent>();

    public static readonly StyledProperty<IDataTemplate?> ContentTemplateProperty =
        ContentControl.ContentTemplateProperty.AddOwner<RollingContent>();

    private const double Distance = 7;

    private Control? _current;

    public object? Content { get => GetValue(ContentProperty); set => SetValue(ContentProperty, value); }

    public IDataTemplate? ContentTemplate { get => GetValue(ContentTemplateProperty); set => SetValue(ContentTemplateProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ContentProperty || change.Property == ContentTemplateProperty)
            Roll();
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

        if (previous is null)
            return;

        if (_current is null || !IsEffectivelyVisible || TopLevel.GetTopLevel(this) is null)
        {
            Children.Remove(previous);
            return;
        }

        UiMotion.Leave(previous, new Vector(0, -Distance), UiMotion.Fast, () => Children.Remove(previous));
        UiMotion.Reveal(_current, new Vector(0, Distance), UiMotion.Normal);
    }
}
