using System.IO;
using System.Text.Json;

namespace AdbDesk.App;

internal sealed record DeviceLogLayoutPreferences(double ExpandedHeight = 150, bool IsCollapsed = false)
{
    internal const double MaximumExpandedHeight = 1200;

    internal static DeviceLogLayoutPreferences Load(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > 16384) return new();
            return (JsonSerializer.Deserialize<DeviceLogLayoutPreferences>(stream) ?? new()).Normalize();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    internal void Save(string path)
    {
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var temporary = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(Normalize()));
            File.Move(temporary, fullPath, true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    internal DeviceLogLayoutPreferences Normalize() => this with
    {
        ExpandedHeight = double.IsFinite(ExpandedHeight) && ExpandedHeight > 0
            ? Math.Clamp(ExpandedHeight, 100, MaximumExpandedHeight)
            : 150
    };
}

internal static class DeviceLogLayout
{
    internal static DeviceLogLayoutBounds Calculate(double availableHeight, double headerHeight, double preferredHeight)
    {
        var available = FiniteNonnegative(availableHeight);
        var header = Math.Min(available, FiniteNonnegative(headerHeight));
        var maximumLog = Math.Min(available, Math.Max(header, Math.Min(DeviceLogLayoutPreferences.MaximumExpandedHeight, available - 220)));
        var minimumLog = Math.Min(maximumLog, Math.Max(header, 100));
        var preferred = new DeviceLogLayoutPreferences(preferredHeight).Normalize().ExpandedHeight;
        return new(minimumLog, maximumLog, Math.Clamp(preferred, minimumLog, maximumLog), available - maximumLog);
    }

    private static double FiniteNonnegative(double value) => double.IsFinite(value) && value > 0 ? value : 0;
}

internal sealed record DeviceLogLayoutBounds(
    double MinimumLogHeight, double MaximumLogHeight, double LogHeight, double MinimumDeviceHeight);
