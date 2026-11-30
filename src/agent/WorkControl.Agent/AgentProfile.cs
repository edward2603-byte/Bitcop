namespace WorkControl.Agent;

public static class AgentProfile
{
    public static bool IsSyntheticPilot => string.Equals(
        Environment.GetEnvironmentVariable("WORKCONTROL_SYNTHETIC_PILOT"), "1", StringComparison.Ordinal);

    public static string DataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WorkControl", IsSyntheticPilot ? "Pilot2PC" : string.Empty);

    public static ActivitySnapshot ReadActivity(ActivityOptions options) => IsSyntheticPilot
        ? new ActivitySnapshot("active", 0, false)
        : UserActivityProbe.GetCurrent(options);
}
