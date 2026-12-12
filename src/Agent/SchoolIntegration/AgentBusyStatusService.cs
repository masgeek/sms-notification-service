using FeeSyncer.Shared;
using Microsoft.Extensions.Hosting;

namespace FeeSyncer.Agent.SchoolIntegration;

/// <summary>Publishes whether a sync job, payment or fee-processor deploy is running so the Updater can defer a restart.</summary>
internal sealed class AgentBusyStatusService : IHostedService
{
    private readonly BusyStatusServer _server;

    public AgentBusyStatusService(BusyTracker tracker)
    {
        _server = new BusyStatusServer(StatusPipe.NameFor(Constants.AgentServiceName), () => new BusyStatus(
            Constants.AgentServiceName,
            VersionHelper.GetCurrentVersion(),
            tracker.IsBusy,
            tracker.Reasons,
            DateTimeOffset.UtcNow));
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _server.Start();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => _server.DisposeAsync().AsTask();
}
