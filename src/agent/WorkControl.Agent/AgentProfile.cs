namespace WorkControl.Agent;

public static class AgentProfile
{
    public static bool IsSyntheticPilot => string.Equals(
        Environment.GetEnvironmentVariable("WORKCONTROL_SYNTHETIC_PILOT"), "1", StringComparison.Ordinal);

    public static bool IsRealPilot
    {
        get
        {
            var real = string.Equals(Environment.GetEnvironmentVariable("WORKCONTROL_REAL_PILOT"), "1", StringComparison.Ordinal) || Environment.GetCommandLineArgs().Contains("--real-pilot", StringComparer.Ordinal);
            if (real && IsSyntheticPilot) throw new InvalidOperationException("Нельзя одновременно включить оба тестовых режима.");
            return real;
        }
    }

    public static string DataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WorkControl", IsRealPilot ? "Pilot2PC-Real" : IsSyntheticPilot ? "Pilot2PC" : string.Empty);

    public static ActivitySnapshot ReadActivity(ActivityOptions options) => IsSyntheticPilot
        ? new ActivitySnapshot("active", 0, false)
        : UserActivityProbe.GetCurrent(options);
}
