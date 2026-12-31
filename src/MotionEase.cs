using System.Text.Json.Serialization;

namespace TimeCraft;

internal sealed record MotionEase(
    [property: JsonRequired] double X1, [property: JsonRequired] double Y1,
    [property: JsonRequired] double X2, [property: JsonRequired] double Y2)
{
    internal static MotionEase Linear { get; } = new(1d / 3, 1d / 3, 2d / 3, 2d / 3);
    internal static MotionEase Smooth { get; } = new(1d / 3, 0, 2d / 3, 1);
    internal static MotionEase SlowStart { get; } = new(.42, 0, 1, 1);
    internal static MotionEase SlowEnd { get; } = new(0, 0, .58, 1);

    // For endpoints 0 and 1, the cubic derivative is nonnegative for all
    // control coordinates in the unit interval, including crossed handles.
    internal bool Valid => X1 is >= 0 and <= 1 && Y1 is >= 0 and <= 1
        && X2 is >= 0 and <= 1 && Y2 is >= 0 and <= 1;

    internal (double X, double Y) PointAt(double t) =>
        (Coordinate(t, X1, X2), Coordinate(t, Y1, Y2));

    internal double Map(double progress)
    {
        progress = Math.Clamp(progress, 0, 1);
        if (progress is 0 or 1 || (X1 == Y1 && X2 == Y2))
            return progress;

        // Invert the time coordinate by bisection even where its slope vanishes.
        double low = 0, high = 1;
        for (int i = 0; i < 42; i++)
        {
            double t = (low + high) * .5;
            double x = Coordinate(t, X1, X2);
            if (x == progress)
                return Math.Clamp(Coordinate(t, Y1, Y2), 0, 1);
            if (x < progress)
                low = t;
            else
                high = t;
        }

        return Math.Clamp(Coordinate((low + high) * .5, Y1, Y2), 0, 1);
    }

    static double Coordinate(double t, double first, double second)
    {
        double u = 1 - t;
        return t * (3 * u * (u * first + t * second) + t * t);
    }
}
