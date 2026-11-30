using Microsoft.Extensions.Hosting;
using WorkControl.Api.Infrastructure;
using Xunit;

namespace WorkControl.Api.Tests;

public class PilotShutdownTests
{
    [Fact]
    public async Task OnlyExactCommandRequestsGracefulStop()
    {
        var lifetime = new FakeLifetime();
        using var input = new StringReader("invalid\nWORKCONTROL_STOP\n");
        using var service = new PilotShutdownService(lifetime, input);
        await service.StartAsync(CancellationToken.None);
        await service.ExecuteTask!;
        Assert.True(lifetime.Stopped);
    }

    [Fact]
    public async Task EndOfInputDoesNotRequestStop()
    {
        var lifetime = new FakeLifetime();
        using var service = new PilotShutdownService(lifetime, new StringReader("invalid\n"));
        await service.StartAsync(CancellationToken.None);
        await service.ExecuteTask!;
        Assert.False(lifetime.Stopped);
    }

    private sealed class FakeLifetime : IHostApplicationLifetime
    {
        public bool Stopped { get; private set; }
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => Stopped = true;
    }
}
