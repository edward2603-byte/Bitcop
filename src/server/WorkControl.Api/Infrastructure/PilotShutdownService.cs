namespace WorkControl.Api.Infrastructure;

// The private redirected stdin belongs to the launcher; no network shutdown endpoint is exposed.
public sealed class PilotShutdownService : BackgroundService
{
    private readonly IHostApplicationLifetime _lifetime;
    private readonly TextReader _input;
    public PilotShutdownService(IHostApplicationLifetime lifetime) : this(lifetime, Console.In) { }
    public PilotShutdownService(IHostApplicationLifetime lifetime, TextReader input) { _lifetime = lifetime; _input = input; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var line = await _input.ReadLineAsync(stoppingToken);
                if (line is null) return;
                if (line == "WORKCONTROL_STOP") { _lifetime.StopApplication(); return; }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
