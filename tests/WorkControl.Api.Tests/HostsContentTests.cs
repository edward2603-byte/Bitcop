using System.Text;
using WorkControl.PilotHostsSetup;
using Xunit;

namespace WorkControl.Api.Tests;

public sealed class HostsContentTests
{
    [Fact]
    public void Removes_only_exact_owned_bytes_and_preserves_other_entries()
    {
        const string prefix = "127.0.0.1 localhost\r\n";
        const string suffix = "192.0.2.2 another.example\r\n";
        const string owned = "\r\n192.168.1.215 workcontrol-pilot.test # WorkControl-Pilot2PC\r\n";
        var result = HostsContent.RemoveOwnedEntry(Encoding.UTF8.GetBytes(prefix + owned + suffix));
        Assert.Equal(prefix + suffix, Encoding.UTF8.GetString(result!));
        Assert.Null(HostsContent.RemoveOwnedEntry(Encoding.UTF8.GetBytes(prefix + suffix)));
        Assert.Throws<InvalidOperationException>(() => HostsContent.RemoveOwnedEntry(Encoding.UTF8.GetBytes(prefix + owned + owned)));
        Assert.Throws<InvalidOperationException>(() => HostsContent.RemoveOwnedEntry(Encoding.UTF8.GetBytes(prefix + "# WorkControl-Pilot2PC изменено")));
    }
}
