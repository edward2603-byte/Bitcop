using Xunit;

public class ManagedUninstallTests
{
    private const string Exe = @"C:\Program Files\WorkControl\Pilot\agent\WorkControl.Agent.exe";
    private const string Sid = "S-1-5-21-1-2-3-1001";
    private static string Task(string exe = Exe, string sid = Sid, string args = "--real-pilot", string extra = "") =>
        $"<Task xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\"><Principals><Principal><UserId>{sid}</UserId></Principal></Principals><Actions><Exec><Command>{exe}</Command><Arguments>{args}</Arguments></Exec>{extra}</Actions></Task>";

    [Fact] public void AcceptsOnlyExpectedTask() => Assert.True(ManagedUninstall.MatchesTask(Task(), Exe, Sid));
    [Fact] public void RejectsDifferentExecutable() => Assert.False(ManagedUninstall.MatchesTask(Task(exe: @"C:\other.exe"), Exe, Sid));
    [Fact] public void RejectsDifferentUser() => Assert.False(ManagedUninstall.MatchesTask(Task(sid: "S-1-5-18"), Exe, Sid));
    [Fact] public void RejectsAdditionalAction() => Assert.False(ManagedUninstall.MatchesTask(Task(extra: "<Exec><Command>other.exe</Command></Exec>"), Exe, Sid));
    [Fact] public void RejectsMalformedXml() => Assert.False(ManagedUninstall.MatchesTask("bad", Exe, Sid));
    [Fact]
    public void CleanupRemovesOnlyAnEmptyTemporaryProbe()
    {
        var probe = Path.Combine(Path.GetTempPath(), "WorkControl-Uninstall-Probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(probe);
        using var process = System.Diagnostics.Process.Start(ManagedUninstall.CreateCleanupStartInfo(probe))!;
        Assert.True(process.WaitForExit(15000));
        Assert.Equal(0, process.ExitCode);
        Assert.False(Directory.Exists(probe));
    }
}
