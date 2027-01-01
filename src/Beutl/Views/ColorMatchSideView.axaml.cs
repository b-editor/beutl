using System.Globalization;
using System.Numerics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Beutl.Configuration;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.ViewModels;
using Brushes = Avalonia.Media.Brushes;
using Color = Avalonia.Media.Color;
using CornerRadius = Avalonia.CornerRadius;
using SolidColorBrush = Avalonia.Media.SolidColorBrush;

namespace Beutl.Views;

// One of the two elements whose colors are matched: its name, its picture with the places that were clicked, and where it is in time.
public partial class ColorMatchSideView : UserControl
{
    private const double DotSize = 20;

    private MediaTime _start;
    private bool _isShowing;

    public ColorMatchSideView()
    {
        InitializeComponent();
        Seek.GetObservable(RangeBase.ValueProperty).Subscribe(value =>
        {
            if (!_isShowing) Sought?.Invoke(_start + MediaTime.FromSeconds(value));
        });
        Picture.SizeChanged += (_, _) => PlaceDots();
    }

    // Fractions of the picture.
    internal event Action<Vector2>? Clicked;

    // A time in the scene.
    internal event Action<MediaTime>? Sought;

    internal static string NameOf(Element element) => ElementKind.GetLabel(element);

    internal void SetToneMapping(UIToneMappingOperator mode, float exposure)
    {
        Picture.ToneMapping = mode;
        Picture.ToneMappingExposure = exposure;
    }

    internal void Clear()
    {
        Picture.Source = null;
        Dots.Children.Clear();
    }

    internal void Show(ColorMatchSession session, ColorMatchSide side, string name)
    {
        NameText.Text = name;
        AutomationProperties.SetName(Picture, name);
        Picture.Source = side.Picture;
        ShowTime(session, side);

        Dots.Children.Clear();
        foreach ((int number, Vector2 place) in session.FindDots(side))
            Dots.Children.Add(CreateDot(number, place));
        PlaceDots();
    }

    private void ShowTime(ColorMatchSession session, ColorMatchSide side)
    {
        Rational rate = session.Scene.GetFrameRate();
        _isShowing = true;
        try
        {
            _start = side.Element.Start.Value;
            Seek.FrameRate = rate;
            Seek.Minimum = 0;
            Seek.Maximum = Math.Max(0, side.Element.Length.Value.ToSeconds() - ((double)rate.Denominator / rate.Numerator));
            Seek.Value = (side.Time - _start).ToSeconds();
        }
        finally
        {
            _isShowing = false;
        }
    }

    // It lies on a picture, so its colors do not follow the theme.
    private static Border CreateDot(int number, Vector2 place) => new()
    {
        Tag = place,
        Width = DotSize,
        Height = DotSize,
        Background = Brushes.White,
        BorderBrush = new SolidColorBrush(Color.FromRgb(0x11, 0x11, 0x11)),
        BorderThickness = new Thickness(1.5),
        // A circle.
        CornerRadius = new CornerRadius(DotSize / 2),
        Child = new TextBlock
        {
            Text = number.ToString(CultureInfo.CurrentCulture),
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(0x11, 0x11, 0x11)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        },
    };

    private void PlaceDots()
    {
        foreach (Control dot in Dots.Children)
        {
            if (dot.Tag is not Vector2 place) continue;

            Canvas.SetLeft(dot, (place.X * Picture.Bounds.Width) - (DotSize / 2));
            Canvas.SetTop(dot, (place.Y * Picture.Bounds.Height) - (DotSize / 2));
        }
    }

    private void OnPicturePressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        PointerPoint point = e.GetCurrentPoint(Picture);
        Size size = Picture.Bounds.Size;
        if (!point.Properties.IsLeftButtonPressed || size.Width < 1 || size.Height < 1) return;

        Clicked?.Invoke(new Vector2(
            (float)Math.Clamp(point.Position.X / size.Width, 0, 1), (float)Math.Clamp(point.Position.Y / size.Height, 0, 1)));
    }
}
