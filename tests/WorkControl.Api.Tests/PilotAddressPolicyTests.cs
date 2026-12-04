using System.Net;
using WorkControl.PilotHostsSetup;
using Xunit;

namespace WorkControl.Api.Tests;

public sealed class PilotAddressPolicyTests
{
    private static readonly IPAddress Server = IPAddress.Parse("192.0.2.10");

    [Theory]
    [InlineData("192.0.2.41")]
    [InlineData("192.0.2.99")]
    [InlineData("2001:db8::1")]
    public void ClientIsNotPinnedToOneAddress(string address) =>
        Assert.True(PilotAddressPolicy.IsAllowed(true, false, [IPAddress.Parse(address)], Server));

    [Fact]
    public void ServerStillRequiresItsOwnAddress() =>
        Assert.False(PilotAddressPolicy.IsAllowed(false, false, [IPAddress.Parse("192.0.2.99")], Server));

    [Fact]
    public void ServerAcceptsConfiguredAddressAndRollbackDoesNotRequireIt()
    {
        Assert.True(PilotAddressPolicy.IsAllowed(false, false, [Server], Server));
        Assert.True(PilotAddressPolicy.IsAllowed(true, true, [], Server));
    }
}
