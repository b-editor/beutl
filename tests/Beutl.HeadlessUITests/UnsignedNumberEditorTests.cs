using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Testing.Headless;
using Vector = Avalonia.Vector;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public class UnsignedNumberEditorTests
{
    [AvaloniaTest]
    public void Scrubbing_left_lowers_an_unsigned_value_down_to_zero()
    {
        AssertScrub<byte>();
        AssertScrub<ushort>();
        AssertScrub<uint>();
        AssertScrub<ulong>();
    }

    [AvaloniaTest]
    public void Scrubbing_right_stops_at_the_largest_unsigned_value()
    {
        var number = new NumberEditor<byte> { Header = "Value", Value = 250, SmallChange = 1 };
        using var host = new Host(number);
        Point start = host.Header(number);
        host.Window.MouseDown(start, MouseButton.Left);
        host.Window.MouseMove(start + new Vector(10, 0), RawInputModifiers.LeftMouseButton);
        host.Window.MouseUp(start + new Vector(10, 0), MouseButton.Left);

        Assert.That(number.Value, Is.EqualTo(byte.MaxValue));
    }

    [AvaloniaTest]
    public void Wheel_down_lowers_an_unsigned_value_down_to_zero()
    {
        AssertWheel<byte>();
        AssertWheel<ushort>();
        AssertWheel<uint>();
        AssertWheel<ulong>();
    }

    private static void AssertScrub<T>() where T : INumber<T>
    {
        var number = new NumberEditor<T> { Header = "Value", Value = T.CreateTruncating(20), SmallChange = T.CreateTruncating(2) };
        using var host = new Host(number);
        Point start = host.Header(number);
        host.Window.MouseDown(start, MouseButton.Left);
        Move(-3, 14);
        Move(-1, 18);
        Move(-20, 0);
        Move(-17, 6);
        host.Window.MouseUp(start - new Vector(17, 0), MouseButton.Left);

        void Move(double x, int expected)
        {
            host.Window.MouseMove(start + new Vector(x, 0), RawInputModifiers.LeftMouseButton);
            Assert.That(number.Value, Is.EqualTo(T.CreateTruncating(expected)), typeof(T).Name);
        }
    }

    private static void AssertWheel<T>() where T : INumber<T>
    {
        var number = new NumberEditor<T> { Header = "Value", Value = T.CreateTruncating(15), LargeChange = T.CreateTruncating(10) };
        using var host = new Host(number);
        TextBox box = number.GetVisualDescendants().OfType<TextBox>().Single();
        box.Focus();
        Point point = HeadlessTestHelpers.Center(box, host.Window);
        Wheel(-1, 5);
        Wheel(-1, 0);
        Wheel(1, 10);

        void Wheel(double y, int expected)
        {
            host.Window.MouseWheel(point, new Vector(0, y));
            HeadlessTestHelpers.Render();
            Assert.That(number.Value, Is.EqualTo(T.CreateTruncating(expected)), typeof(T).Name);
        }
    }

    private sealed class Host : IDisposable
    {
        private readonly PointerLockScope _pointerLock = PointerLockScope.Off(TestShell.Configuration.EditorConfig);

        public Host(Control control)
        {
            Window = new Window { Content = new StackPanel { Margin = new Thickness(24), Children = { control } }, Width = 420, Height = 180 };
            Beutl.Controls.ControlConfiguration.SetConfiguration(Window, TestShell.Configuration);
            Beutl.Controls.ControlFonts.SetFonts(Window, TestShell.FontManager);
            Beutl.Controls.ControlNotifications.SetNotifications(Window, TestShell.Notifications);
            Window.Show();
            HeadlessTestHelpers.Render(3);
        }

        public Window Window { get; }

        public Point Header(Control control)
        {
            TextBlock header = control.GetVisualDescendants().OfType<TextBlock>().Single(x => x.Name == "PART_HeaderTextBlock");
            return header.TranslatePoint(new Point(header.Bounds.Width / 2, header.Bounds.Height / 2), Window)!.Value;
        }

        public void Dispose()
        {
            Window.Close();
            _pointerLock.Dispose();
        }
    }
}
