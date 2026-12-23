namespace AdbDesk.App;

internal static class WirelessWindowPlacement
{
    internal static double Clamp(double position, double workStart, double workEnd, double windowSize)
    {
        // Fractional DPI can put the upper bound a few ULPs below the lower
        // bound when the window takes the whole work area minus its margins.
        var minimum = workStart + 8;
        var maximum = Math.Max(minimum, workEnd - windowSize - 8);
        return Math.Clamp(position, minimum, maximum);
    }
}
