using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Beutl.Configuration;
using Beutl.Language;
using Beutl.ViewModels;

namespace Beutl.Views;

// The two elements whose colors are matched, beside each other, in the place of the preview's frame.
public partial class ColorMatchView : UserControl
{
    private ColorMatchSession? _session;

    public ColorMatchView()
    {
        InitializeComponent();
        ReferenceSide.Clicked += place => _session?.Click(_session.Reference, place);
        TargetSide.Clicked += place => _session?.Click(_session.Target, place);
        ReferenceSide.Sought += time => _session?.Seek(_session.Reference, time);
        TargetSide.Sought += time => _session?.Seek(_session.Target, time);
        // Nothing of the preview below is zoomed or opens its menu.
        PointerWheelChanged += static (_, e) => e.Handled = true;
        ContextRequested += static (_, e) => e.Handled = true;
        PointerPressed += static (_, e) => e.Handled = true;
    }

    internal ColorMatchSession? Session
    {
        get => _session;
        set
        {
            if (_session == value) return;

            _session?.Changed -= Show;
            _session = value;
            _session?.Changed += Show;
            Show();
        }
    }

    // The room for the bar below the pictures.
    internal double BarHeight
    {
        set => Sides.Margin = new Thickness(8, 0, 8, Math.Max(56, value));
    }

    internal void SetToneMapping(UIToneMappingOperator mode, float exposure)
    {
        ReferenceSide.SetToneMapping(mode, exposure);
        TargetSide.SetToneMapping(mode, exposure);
    }

    private void Show()
    {
        if (_session is not { } session)
        {
            ReferenceSide.Clear();
            TargetSide.Clear();
            return;
        }

        string name = ColorMatchSideView.NameOf(session.Reference.Element);
        ReferenceSide.Show(session, session.Reference, string.Format(CultureInfo.CurrentCulture, Strings.ColorMatch_Reference, name));
        TargetSide.Show(session, session.Target, ColorMatchSideView.NameOf(session.Target.Element));
    }
}
