using AdbDesk.App;

internal static class DeviceLogLayoutTests
{
    // Catches expanded logs taking the device area's normal minimum or ignoring the visible log minimum.
    internal static Task NormalSpaceAsync()
    {
        Equal(new DeviceLogLayoutBounds(100, 480, 150, 220), DeviceLogLayout.Calculate(700, 60, 150),
            "default height leaves the remainder for devices");
        Equal(new DeviceLogLayoutBounds(100, 480, 100, 220), DeviceLogLayout.Calculate(700, 60, 20),
            "expanded log stays readable at the normal minimum");
        Equal(new DeviceLogLayoutBounds(100, 480, 480, 220), DeviceLogLayout.Calculate(700, 60, 900),
            "large log preference keeps the device minimum");
        Equal(new DeviceLogLayoutBounds(140, 480, 140, 220), DeviceLogLayout.Calculate(700, 140, 100),
            "larger measured titles raise the log minimum");
        Equal(new DeviceLogLayoutBounds(100, 1200, 1200, 800), DeviceLogLayout.Calculate(2000, 60, 5000),
            "large windows share the persisted height limit without snapping after drag");
        return Task.CompletedTask;
    }

    // Catches fixed minima overflowing small windows or clipping a title before surrendering device space.
    internal static Task ConstrainedSpaceAsync()
    {
        Equal(new DeviceLogLayoutBounds(80, 80, 80, 220), DeviceLogLayout.Calculate(300, 60, 650),
            "log shrinks below 100 before reducing device space");
        Equal(new DeviceLogLayoutBounds(60, 60, 60, 220), DeviceLogLayout.Calculate(280, 60, 650),
            "title and device minimum fit exactly");
        Equal(new DeviceLogLayoutBounds(60, 60, 60, 190), DeviceLogLayout.Calculate(250, 60, 650),
            "title remains visible when the device minimum cannot fit");
        Equal(new DeviceLogLayoutBounds(30, 30, 30, 0), DeviceLogLayout.Calculate(30, 60, 650),
            "a title taller than all available space cannot overflow");
        Equal(new DeviceLogLayoutBounds(400, 400, 400, 0), DeviceLogLayout.Calculate(400, 500, 150),
            "large font measurements stay within the actual window");
        return Task.CompletedTask;
    }

    // Catches NaN, infinity, negative measurements, or an unmeasured first frame reaching WPF row constraints.
    internal static Task InvalidMeasurementsAsync()
    {
        foreach (var available in new[] { 0, -1, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
            Equal(new DeviceLogLayoutBounds(0, 0, 0, 0), DeviceLogLayout.Calculate(available, 60, 150),
                "invalid or empty available height produces an empty finite layout");
        foreach (var header in new[] { 0, -1, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
            Equal(new DeviceLogLayoutBounds(30, 30, 30, 220), DeviceLogLayout.Calculate(250, header, 150),
                "invalid header measurement contributes no minimum height");
        foreach (var preferred in new[] { 0, -1, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
            Equal(150d, DeviceLogLayout.Calculate(700, 60, preferred).LogHeight,
                "invalid preferences recover the default height");
        var extreme = DeviceLogLayout.Calculate(double.MaxValue, double.MaxValue, double.MaxValue);
        foreach (var value in new[] { extreme.MinimumLogHeight, extreme.MaximumLogHeight, extreme.LogHeight, extreme.MinimumDeviceHeight })
            True(double.IsFinite(value) && value >= 0, "finite extreme measurements remain finite and nonnegative");
        True(extreme.LogHeight <= double.MaxValue, "extreme title remains inside available space");
        return Task.CompletedTask;
    }

    // Catches temporary window constraints replacing the user's saved expanded size.
    internal static Task PreferredHeightAsync()
    {
        var preferences = new DeviceLogLayoutPreferences(650, true);
        Equal(180d, DeviceLogLayout.Calculate(400, 60, preferences.ExpandedHeight).LogHeight,
            "small window temporarily clamps a tall preference");
        Equal(650d, DeviceLogLayout.Calculate(1000, 60, preferences.ExpandedHeight).LogHeight,
            "large window restores the same preference");
        Equal(new DeviceLogLayoutPreferences(650, true), preferences,
            "calculating constraints cannot change expanded height or collapsed state");
        return Task.CompletedTask;
    }

    // Catches invalid values being persisted as JSON numbers or normalization losing the collapsed state.
    internal static Task PreferencesNormalizationAsync()
    {
        foreach (var height in new[] { 0, -1, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
            Equal(new DeviceLogLayoutPreferences(150, true), new DeviceLogLayoutPreferences(height, true).Normalize(),
                "invalid height recovers the default and keeps collapsed state");
        Equal(new DeviceLogLayoutPreferences(100, false), new DeviceLogLayoutPreferences(1).Normalize(),
            "positive undersized preference clamps to the readable minimum");
        Equal(new DeviceLogLayoutPreferences(1200, true), new DeviceLogLayoutPreferences(9000, true).Normalize(),
            "oversized finite preference clamps without losing collapsed state");
        Equal(new DeviceLogLayoutPreferences(325.5, false), new DeviceLogLayoutPreferences(325.5).Normalize(),
            "valid fractional DIP height remains unchanged");
        return Task.CompletedTask;
    }

    // Catches startup failing on missing, corrupt, incompatible, or oversized preference files.
    internal static Task PreferencesRecoveryAsync()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "layout-preferences.json");
        Equal(new DeviceLogLayoutPreferences(), DeviceLogLayoutPreferences.Load(path), "missing file uses defaults");
        foreach (var json in new[] { "{", "null", "[]", "{\"ExpandedHeight\":\"NaN\"}", "{\"IsCollapsed\":\"yes\"}" })
        {
            File.WriteAllText(path, json);
            Equal(new DeviceLogLayoutPreferences(), DeviceLogLayoutPreferences.Load(path), "invalid document uses defaults");
        }
        File.WriteAllText(path, "{}");
        Equal(new DeviceLogLayoutPreferences(), DeviceLogLayoutPreferences.Load(path), "missing properties use defaults");
        File.WriteAllText(path, "{\"IsCollapsed\":true}");
        Equal(new DeviceLogLayoutPreferences(150, true), DeviceLogLayoutPreferences.Load(path), "missing height preserves collapsed state");
        File.WriteAllText(path, "{\"ExpandedHeight\":-12,\"IsCollapsed\":true}");
        Equal(new DeviceLogLayoutPreferences(150, true), DeviceLogLayoutPreferences.Load(path), "invalid numeric height normalizes on read");
        File.WriteAllText(path, "{\"ExpandedHeight\":5000,\"IsCollapsed\":true}");
        Equal(new DeviceLogLayoutPreferences(1200, true), DeviceLogLayoutPreferences.Load(path), "excessive height clamps on read");
        const string valid = "{\"ExpandedHeight\":325.5,\"IsCollapsed\":true}";
        File.WriteAllText(path, valid.PadRight(16384));
        Equal(new DeviceLogLayoutPreferences(325.5, true), DeviceLogLayoutPreferences.Load(path), "16 KiB document remains readable");
        File.AppendAllText(path, " ");
        Equal(new DeviceLogLayoutPreferences(), DeviceLogLayoutPreferences.Load(path), "document over 16 KiB uses defaults");
        return Task.CompletedTask;
    }

    // Catches lost collapsed state, unnormalized JSON, partial replacements, swallowed save errors, and orphaned temporary files.
    internal static Task PreferencesSaveAsync()
    {
        using var directory = new TempDirectory();
        var settingsDirectory = Path.Combine(directory.Path, "settings");
        var path = Path.Combine(settingsDirectory, "layout-preferences.json");
        new DeviceLogLayoutPreferences(640, true).Save(path);
        Equal(new DeviceLogLayoutPreferences(640, true), DeviceLogLayoutPreferences.Load(path), "save creates parent directory and restores both fields");
        new DeviceLogLayoutPreferences(285.5, false).Save(path);
        Equal(new DeviceLogLayoutPreferences(285.5, false), DeviceLogLayoutPreferences.Load(path), "subsequent save replaces the prior preferences");
        foreach (var height in new[] { 0, -1, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            new DeviceLogLayoutPreferences(height, true).Save(path);
            Equal(new DeviceLogLayoutPreferences(150, true), DeviceLogLayoutPreferences.Load(path), "invalid number is normalized before serialization");
        }
        Equal(1, Directory.GetFiles(settingsDirectory).Length, "successful saves leave only the final preference file");
        var blockedPath = Path.Combine(settingsDirectory, "occupied.json");
        Directory.CreateDirectory(blockedPath);
        var markerPath = Path.Combine(blockedPath, "marker.txt");
        File.WriteAllText(markerPath, "preserve");
        var failed = false;
        try { new DeviceLogLayoutPreferences(400).Save(blockedPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed = true; }
        True(failed, "a destination that cannot be replaced reports the save failure");
        Equal("preserve", File.ReadAllText(markerPath), "failed replacement preserves the existing destination");
        Equal(0, Directory.GetFiles(settingsDirectory, "*.tmp").Length, "failed replacement cleans its temporary file");
        return Task.CompletedTask;
    }

    private static void True(bool condition, string message)
    { if (!condition) throw new Exception(message); }

    private static void Equal<T>(T expected, T actual, string message)
    { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"{message}: expected {expected}, got {actual}"); }
}
