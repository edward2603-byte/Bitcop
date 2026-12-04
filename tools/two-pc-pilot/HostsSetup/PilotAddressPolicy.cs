using System.Net;

namespace WorkControl.PilotHostsSetup;

public static class PilotAddressPolicy
{
    public static bool IsAllowed(bool isClient, bool rollback, IEnumerable<IPAddress> localAddresses, IPAddress serverAddress) =>
        rollback || isClient || localAddresses.Any(address => address.Equals(serverAddress));
}
