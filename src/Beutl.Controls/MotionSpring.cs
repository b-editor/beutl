using Avalonia;

namespace Beutl.Controls;

// A value that a spring pulls to a target: it sets off softly, comes to rest there without swinging past, and has 2% of the
// way left after 200 ms. When the target moves, it goes on from its speed.
//
// Values that set off in the same frame have gone the same share of their ways in every frame after it. What closes as
// something next to it opens by as much therefore leaves the rest where it is, all the way.
public struct MotionSpring
{
    // How hard the spring pulls, per second.
    private const double Rate = 30;

    // A frame that comes late does not send the value ahead.
    private const double LongestStep = 0.05;

    public double Value { get; private set; }

    public double Velocity { get; private set; }

    // Puts the value there, at rest unless it is given a speed.
    public void Set(double value, double velocity = 0)
    {
        Value = value;
        Velocity = velocity;
    }

    // Moves the value on by the time since the last frame. Returns whether it has arrived.
    public bool Step(double target, TimeSpan elapsed)
    {
        double time = Math.Clamp(elapsed.TotalSeconds, 0, LongestStep);
        double distance = Value - target;
        double pull = (Velocity + (Rate * distance)) * time;
        double left = Math.Exp(-Rate * time);
        Value = target + ((distance + pull) * left);
        Velocity = (Velocity - (Rate * pull)) * left;
        if (Math.Abs(Value - target) >= 0.3 || Math.Abs(Velocity) >= 10)
            return false;

        Set(target);
        return true;
    }

    // The value as a height for layout, in whole device pixels. One on its way rounds away from its target, so that of two
    // that open and close by as much neither takes a pixel that the other still has.
    public readonly double ToPixels(double target, double scale)
    {
        double pixels = Value * scale;
        // What layout has rounded already comes back with a rounding error.
        double nearest = Math.Round(pixels);
        if (Math.Abs(pixels - nearest) > 0.001)
            nearest = Value < target ? Math.Floor(pixels) : Math.Ceiling(pixels);
        // A target that moves closer at speed is passed, and layout takes no height below 0.
        return Math.Max(nearest, 0) / scale;
    }
}
