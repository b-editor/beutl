using System.Reactive.Disposables;
using Avalonia;
using Beutl.Media;
using FluentAvalonia.UI.Media;
using UnboundedHsv = (float H, float S, float V);

namespace Beutl.Controls.PropertyEditors;

public class GradingColorComponentsEditor : Vector3Editor<float>
{
    public static readonly DirectProperty<GradingColorComponentsEditor, GradingColor> ColorProperty =
        AvaloniaProperty.RegisterDirect<GradingColorComponentsEditor, GradingColor>(
            nameof(Color),
            x => x.Color,
            (x, v) => x.Color = v
        );

    public static readonly DirectProperty<GradingColorComponentsEditor, bool> RgbProperty =
        AvaloniaProperty.RegisterDirect<GradingColorComponentsEditor, bool>(
            nameof(Rgb),
            x => x.Rgb,
            (x, v) => x.Rgb = v,
            unsetValue: true
        );

    private GradingColor _color = new GradingColor(1, 1, 1);
    private bool _rgb = true;

    static GradingColorComponentsEditor()
    {
        ValueChangedEvent.AddClassHandler<GradingColorComponentsEditor>(
            (t, args) =>
            {
                if (args is PropertyEditorValueChangedEventArgs<(float, float, float)> e)
                {
                    t.Color = t.ToGradingColorFromTuple(e.NewValue);
                    t.UpdateProperties();
                }
            }
        );
    }

    public GradingColorComponentsEditor()
    {
        UpdateHeaders();
        UpdateProperties();
    }

    public GradingColor Color
    {
        get => _color;
        set
        {
            if (SetAndRaise(ColorProperty, ref _color, value))
            {
                UpdateProperties();
            }
        }
    }

    public bool Rgb
    {
        get => _rgb;
        set
        {
            if (SetAndRaise(RgbProperty, ref _rgb, value))
            {
                UpdateHeaders();
                UpdateProperties();
            }
        }
    }

    internal IDisposable ConnectUnderlyingComponents(Func<GradingColor?> read, Action<int, float, bool> edit)
    {
        var values = (NumberVectorValues<float>)Values!;
        values.ReadFocusedValues = () =>
            Rgb && !IsUniform && read() is { } color ? [color.R * 100f, color.G * 100f, color.B * 100f] : null;
        values.EditUnderlyingComponent = (index, percent, scrub) => edit(index, percent / 100f, scrub);
        return Disposable.Create(() =>
        {
            values.ReadFocusedValues = null;
            values.EditUnderlyingComponent = null;
        });
    }

    private void UpdateHeaders()
    {
        ColorComponentHeaders.Apply(this, Rgb);
    }

    private void UpdateProperties()
    {
        if (Rgb)
        {
            FirstValue = Color.R * 100f;
            SecondValue = Color.G * 100f;
            ThirdValue = Color.B * 100f;
        }
        else
        {
            var color2 = GradingColorHelper.GetUnboundedHsv(Color);
            FirstValue = color2.H;
            SecondValue = color2.S * 100f;
            ThirdValue = color2.V * 100f;
        }
    }

    public GradingColor ToGradingColorFromTuple((float, float, float) t)
    {
        (GradingColor? color, UnboundedHsv? hsv) = GetGradingColorOrUnboundedHsv(t);
        return color ?? GradingColorHelper.GetColor(hsv!.Value);
    }

    public (GradingColor?, UnboundedHsv?) GetGradingColorOrUnboundedHsv((float, float, float) t)
    {
        if (Rgb)
        {
            return (new GradingColor(t.Item1 / 100f, t.Item2 / 100f, t.Item3 / 100f), null);
        }
        else
        {
            (float h, float s, float v) = t;
            h %= 360;
            if (h < 0)
            {
                h += 360;
            }

            return (null, (h, s / 100f, v / 100f));
        }
    }
}
